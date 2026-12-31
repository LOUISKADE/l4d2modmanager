using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Scanning;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ModPackTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public ModPackTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-pack-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string AddonsRoot => _installation.AddonsRoot;

    private static void WriteVpk(string path, string entryPath, string content)
    {
        using var package = new Package();
        package.AddFile(entryPath, Encoding.UTF8.GetBytes(content), multiChunk: false);
        package.Write(path, repack: false);
    }

    private void SeedTwoMods()
    {
        WriteVpk(Path.Combine(AddonsRoot, "alpha.vpk"), "addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"Alpha\"}");
        WriteVpk(Path.Combine(_installation.WorkshopAddonsRoot, "555000001.vpk"), "addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"Beta\"}");

        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"alpha.vpk\"\t\t\"1\"\n\t\"workshop\\555000001.vpk\"\t\t\"1\"\n\t\"off.vpk\"\t\t\"0\"\n}\n",
            new UTF8Encoding(false));
    }

    [Fact]
    public void Manifest_export_lists_only_enabled_items()
    {
        SeedTwoMods();

        var (manifest, payloads, log) = new ModPackExporter().BuildManifest(_installation, "测试包");

        Assert.Equal(ModPackManifest.FormatId, manifest.Format);
        Assert.Equal(550, manifest.AppId);
        Assert.Equal(2, manifest.Items.Count);
        Assert.Equal(2, payloads.Count);
        Assert.All(manifest.Items, i => Assert.True(i.Enabled));
        Assert.All(manifest.Items, i => Assert.Equal("review", i.Scope));
        Assert.Contains(log, l => l.Contains("scope 一律先标 review"));
    }

    [Fact]
    public void Plain_manifest_roundtrips_through_inspector()
    {
        SeedTwoMods();
        var outPath = Path.Combine(_root, "pack.l4d2mods.json");

        var export = new ModPackExporter().Export(_installation, outPath, "纯清单");
        Assert.True(export.Success, export.Error);

        var inspection = new ModPackInspector().Inspect(outPath);

        Assert.True(inspection.Ok);
        Assert.False(inspection.IsZip);
        Assert.Equal(0, inspection.ErrorCount);
        Assert.Equal(2, inspection.Manifest!.Items.Count);
        Assert.Equal(2, inspection.ItemsWithoutPayload);
    }

    [Fact]
    public void Pack_with_files_contains_payload_and_verifies()
    {
        SeedTwoMods();
        var outPath = Path.Combine(_root, "pack.l4d2pack");

        var export = new ModPackExporter().Export(_installation, outPath, "带文件", withFiles: true);
        Assert.True(export.Success, export.Error);

        using (var zip = ZipFile.OpenRead(outPath))
        {
            Assert.NotNull(zip.GetEntry("manifest.json"));
            Assert.Contains(zip.Entries, e => e.FullName.StartsWith("payload/", StringComparison.Ordinal));
        }

        var inspection = new ModPackInspector().Inspect(outPath);

        Assert.True(inspection.Ok, string.Join("; ", inspection.Issues.Select(i => i.Message)));
        Assert.True(inspection.IsZip);
        Assert.Equal(2, inspection.ItemsWithPayload);
        Assert.True(inspection.ActualPayloadBytes > 0);
    }

    [Fact]
    public void Zip_preflight_budget_does_not_wrap_around_or_charge_a_rejected_entry()
    {
        var total = 1L;
        Assert.False(ModPackInspector.TryAddBytes(ref total, long.MaxValue, long.MaxValue));
        Assert.False(ModPackInspector.TryAddBytes(ref total, -1, long.MaxValue));
        Assert.Equal(1, total);
        Assert.True(ModPackInspector.TryAddBytes(ref total, long.MaxValue - 1, long.MaxValue));
        Assert.Equal(long.MaxValue, total);

        SeedTwoMods();
        var path = Path.Combine(_root, "preflight.l4d2pack");
        Assert.True(new ModPackExporter().Export(_installation, path, "计量", withFiles: true).Success);
        var inspector = new ModPackInspector();
        var limit = inspector.Inspect(path, verifyPayloadStreams: false).ActualPayloadBytes;
        Assert.True(limit > 0);
        Assert.True(inspector.Inspect(path, limit, verifyPayloadStreams: false).Ok);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var payload = zip.Entries.Last(e => e.FullName.StartsWith("payload/", StringComparison.Ordinal));
            using var stream = payload.Open();
            stream.SetLength(stream.Length + 1);
        }
        var rejected = inspector.Inspect(path, limit, verifyPayloadStreams: false);
        Assert.False(rejected.Ok);
        Assert.Contains(rejected.Issues, issue => issue.Code == "total-too-large");
        Assert.InRange(rejected.ActualPayloadBytes, 0, limit);
    }

    [Fact]
    public void Tampered_payload_is_rejected()
    {
        SeedTwoMods();
        var outPath = Path.Combine(_root, "pack.l4d2pack");
        Assert.True(new ModPackExporter().Export(_installation, outPath, "篡改测试", withFiles: true).Success);

        // 打开 ZIP，改掉一个载荷的内容但保留清单里的摘要
        using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Update))
        {
            var payload = zip.Entries.First(e => e.FullName.StartsWith("payload/", StringComparison.Ordinal));
            using var stream = payload.Open();
            stream.SetLength(0);
            var junk = Encoding.UTF8.GetBytes("tampered");
            stream.Write(junk, 0, junk.Length);
        }

        var inspection = new ModPackInspector().Inspect(outPath);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code is "payload-size" or "payload-hash");
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux.vpk")]
    [InlineData("..\\evil.vpk")]
    [InlineData("../evil.vpk")]
    [InlineData("C:\\abs.vpk")]
    public void Unsafe_member_names_are_rejected(string memberName)
    {
        var manifest = new ModPackManifest
        {
            Name = "危险包",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:1",
                    Source = "workshop",
                    Title = "x",
                    Members = new[]
                    {
                        new ModPackMember { Name = memberName, Bytes = 10, Sha256 = new string('a', 64) },
                    },
                },
            },
        };

        var path = Path.Combine(_root, "bad.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code is "member-name" or "member-absolute");
    }

    [Fact]
    public void Duplicate_keys_and_missing_requirements_are_reported()
    {
        var manifest = new ModPackManifest
        {
            Name = "重复键",
            Items = new[]
            {
                new ModPackItem { Key = "workshop:1", Source = "workshop", Title = "a", Requires = new[] { "workshop:missing" } },
                new ModPackItem { Key = "workshop:1", Source = "workshop", Title = "b" },
            },
        };

        var path = Path.Combine(_root, "dup.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "item-duplicate");
        Assert.Contains(inspection.Issues, i => i.Code == "require-missing");
    }

    [Fact]
    public void Dependency_cycle_is_detected()
    {
        var manifest = new ModPackManifest
        {
            Name = "成环",
            Items = new[]
            {
                new ModPackItem { Key = "a", Source = "local", Title = "A", Requires = new[] { "b" } },
                new ModPackItem { Key = "b", Source = "local", Title = "B", Requires = new[] { "a" } },
            },
        };

        var path = Path.Combine(_root, "cycle.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "require-cycle");
    }

    [Fact]
    public void Wrong_app_id_is_rejected()
    {
        var manifest = new ModPackManifest { Name = "别的游戏", AppId = 730, Items = Array.Empty<ModPackItem>() };
        var path = Path.Combine(_root, "wrong.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "app-id");
    }

    [Fact]
    public void Export_respects_max_bytes_guard()
    {
        SeedTwoMods();
        var outPath = Path.Combine(_root, "too-big.l4d2pack");

        var export = new ModPackExporter().Export(_installation, outPath, "超限", withFiles: true, maxBytes: 1);

        Assert.False(export.Success);
        Assert.Contains("超过上限", export.Error);
    }

    [Fact]
    public void Same_named_members_with_equal_size_keep_their_own_payload_hash()
    {
        // 同一个文件名、同样字节数，但本地与工坊两份内容不同。旧实现按 record 值相等
        // 查找载荷，会把先出现的本地文件误算成工坊条目的摘要与载荷。
        var localBytes = Encoding.ASCII.GetBytes("local-content-000");
        var workshopBytes = Encoding.ASCII.GetBytes("workshop-content-");
        Assert.Equal(localBytes.Length, workshopBytes.Length);
        File.WriteAllBytes(Path.Combine(AddonsRoot, "777000001.vpk"), localBytes);
        File.WriteAllBytes(Path.Combine(_installation.WorkshopAddonsRoot, "777000001.vpk"), workshopBytes);
        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"777000001.vpk\"\t\t\"1\"\n\t\"workshop\\777000001.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false));

        var outPath = Path.Combine(_root, "same-meta.l4d2pack");
        var export = new ModPackExporter().Export(_installation, outPath, "同名同大小", withFiles: true);
        Assert.True(export.Success, export.Error);
        Assert.Equal(2, export.MemberCount);

        var inspection = new ModPackInspector().Inspect(outPath);
        Assert.True(inspection.Ok, string.Join("; ", inspection.Issues.Select(i => i.Message)));
        var localItem = inspection.Manifest!.Items.Single(i => i.Source == "local");
        var workshopItem = inspection.Manifest!.Items.Single(i => i.Source == "workshop");
        var localSha = Convert.ToHexString(SHA256.HashData(localBytes)).ToLowerInvariant();
        var workshopSha = Convert.ToHexString(SHA256.HashData(workshopBytes)).ToLowerInvariant();
        Assert.Equal(localSha, localItem.Members.Single().Sha256);
        Assert.Equal(workshopSha, workshopItem.Members.Single().Sha256);
        Assert.NotEqual(localSha, workshopSha);

        using var zip = ZipFile.OpenRead(outPath);
        using (var s = zip.GetEntry(localItem.Members.Single().Payload!)!.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            Assert.Equal(localBytes, ms.ToArray());
        }

        using (var s = zip.GetEntry(workshopItem.Members.Single().Payload!)!.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            Assert.Equal(workshopBytes, ms.ToArray());
        }
    }

    [Fact]
    public void Explicitly_selected_disabled_mod_is_exported_enabled()
    {
        WriteVpk(Path.Combine(AddonsRoot, "off.vpk"), "addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"Off\"}");
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"off.vpk\"\t\t\"0\"\n}\n", new UTF8Encoding(false));
        var group = new ModScanner().Discover(_installation).Single(g => g.Primary.Name == "off.vpk");

        var (manifest, _, _) = new ModPackExporter().BuildManifest(
            _installation, "单选项", selectedStableKeys: new HashSet<string>(StringComparer.Ordinal) { group.Key });

        Assert.True(manifest.Items.Single().Enabled);
    }

    [Fact]
    public void Manifest_with_bad_workshop_id_is_rejected()
    {
        var manifest = new ModPackManifest
        {
            Name = "越界工坊 ID",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:1",
                    WorkshopId = @"..\victim",
                    Source = "workshop",
                    Members = new[] { new ModPackMember { Name = "safe.vpk", Bytes = 4, Sha256 = new string('a', 64) } },
                },
            },
        };
        var path = Path.Combine(_root, "bad-wid.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "workshop-id");
    }

    [Fact]
    public void Importer_never_resolves_bad_workshop_id_outside_workshop_root()
    {
        var victim = Path.Combine(AddonsRoot, "victim.vpk");
        File.WriteAllBytes(victim, Encoding.ASCII.GetBytes("victim"));
        var manifest = new ModPackManifest
        {
            Name = "越界工坊 ID",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:1",
                    WorkshopId = @"..\victim",
                    Source = "workshop",
                    Members = new[] { new ModPackMember { Name = "safe.vpk", Bytes = 6 } },
                },
            },
        };

        var plan = new ModPackImporter().BuildPlan(Path.Combine(_root, "direct.json"), _installation, manifest);

        Assert.DoesNotContain(plan.Items, i => i.Action == ImportAction.Reuse && i.LocalPath == victim);
        Assert.Equal(ImportAction.NeedDownload, plan.Items.Single().Action);
    }

    [Fact]
    public void Unreadable_existing_file_with_declared_sha_is_not_reused()
    {
        var existing = Path.Combine(AddonsRoot, "locked.vpk");
        var localBytes = Encoding.ASCII.GetBytes("LOCAL-BYTES");
        var remoteBytes = Encoding.ASCII.GetBytes("REMOTE-BYTES");
        File.WriteAllBytes(existing, localBytes);
        var manifest = new ModPackManifest
        {
            Name = "占用文件",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "local:locked",
                    Source = "local",
                    Title = "Locked",
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = "locked.vpk",
                            Bytes = remoteBytes.Length,
                            Sha256 = Convert.ToHexString(SHA256.HashData(remoteBytes)).ToLowerInvariant(),
                        },
                    },
                },
            },
        };

        ImportItemPlan item;
        using (new FileStream(existing, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var plan = new ModPackImporter().BuildPlan(Path.Combine(_root, "locked.json"), _installation, manifest);
            item = plan.Items.Single();
        }

        Assert.NotEqual(ImportAction.Reuse, item.Action);
        Assert.Equal(ImportAction.Blocked, item.Action);
        Assert.Contains("无法读取", item.Reason);
    }

    [Fact]
    public void Null_items_manifest_is_reported_as_error_instead_of_throwing()
    {
        var path = Path.Combine(_root, "null-items.l4d2mods.json");
        File.WriteAllText(path, "{\"format\":\"l4d2-modpack\",\"schemaVersion\":1,\"appId\":550,\"items\":null}", new UTF8Encoding(false));

        var inspection = new ModPackInspector().Inspect(path);

        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "items-null");
    }

    [Theory]
    [InlineData("{\"key\":null}")]
    [InlineData("{\"key\":\"A\",\"requires\":[null]}")]
    [InlineData("{\"key\":\"A\",\"members\":[{\"name\":null}]}")]
    [InlineData("{\"key\":\"A\",\"source\":null}")]
    [InlineData("{\"key\":\"A\",\"members\":[{\"name\":\"other.txt\"}]}")]
    [InlineData("{\"key\":\"A\",\"members\":[{\"name\":\"a.vpk\",\"bytes\":9223372036854775807},{\"name\":\"b.vpk\",\"bytes\":1}]}")]
    public void Invalid_manifest_is_rejected_without_throwing_or_approving(string item)
    {
        var path = Path.Combine(_root, "bad.l4d2mods.json");
        File.WriteAllText(path, "{\"items\":[" + item + "]}");
        var report = new ModPackInspector().Inspect(path);
        Assert.False(report.Ok);
        Assert.True(report.ErrorCount > 0);
        Assert.Null(new ModPackImporter().BuildPlan(path, _installation).Manifest);
    }

    [Fact]
    public void Export_cannot_replace_source_mod_with_the_package()
    {
        SeedTwoMods();
        var path = Path.Combine(AddonsRoot, "alpha.vpk");
        var before = File.ReadAllBytes(path);
        var result = new ModPackExporter().Export(_installation, path, "test", withFiles: true);
        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(path));
    }
}
