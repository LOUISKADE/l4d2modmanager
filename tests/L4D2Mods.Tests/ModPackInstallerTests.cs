using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// T07 落地：文件复制 + 配置写入。全部在临时库，不碰真实安装。
/// </summary>
public sealed class ModPackInstallerTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _workDir;

    public ModPackInstallerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-inst-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        _workDir = Path.Combine(_root, "work");

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n}\n", new UTF8Encoding(false));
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

    private string MakePack(string fileName, byte[] payload)
    {
        var packPath = Path.Combine(_root, $"pack-{Guid.NewGuid():N}.l4d2pack");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var payloadPath = $"payload/{sha}.vpk";

        var manifest = new ModPackManifest
        {
            Name = "落地测试",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:800000001",
                    WorkshopId = "800000001",
                    Source = "workshop",
                    Title = "导入的包",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = fileName,
                            Role = "vpk",
                            Sha256 = sha,
                            Bytes = payload.Length,
                            Payload = payloadPath,
                        },
                    },
                },
            },
        };

        using var zip = ZipFile.Open(packPath, ZipArchiveMode.Create);
        var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
        using (var stream = manifestEntry.Open())
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(ModPackExporter.SerializeManifest(manifest));
        }

        var payloadEntry = zip.CreateEntry(payloadPath, CompressionLevel.NoCompression);
        using (var target = payloadEntry.Open())
        {
            target.Write(payload, 0, payload.Length);
        }

        return packPath;
    }

    [Fact]
    public void Preview_does_not_write_anything()
    {
        var pack = MakePack("800000001.vpk", Encoding.UTF8.GetBytes("payload"));
        var before = File.ReadAllBytes(_installation.AddonListPath);

        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: false, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("preview", result.Stage);
        Assert.Equal(0, result.FilesCopied);
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "800000001.vpk")));
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Contains(result.Log, l => l.Contains("没有写任何文件"));
    }

    [Fact]
    public void Commit_copies_file_and_updates_config()
    {
        var payload = Encoding.UTF8.GetBytes("real-payload-bytes");
        var pack = MakePack("800000002.vpk", payload);

        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal("verified", result.Stage);
        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(payload.Length, result.BytesCopied);

        var target = Path.Combine(_installation.WorkshopAddonsRoot, "800000002.vpk");
        Assert.True(File.Exists(target));
        Assert.Equal(payload, File.ReadAllBytes(target));

        var parsed = new L4D2Mods.Infrastructure.Configuration.AddonListReader().Read(_installation.AddonListPath);
        var entry = parsed.Find(@"workshop\800000002.vpk");
        Assert.NotNull(entry);
        Assert.True(entry!.Enabled);
    }

    [Fact]
    public void Existing_identical_file_is_reused_without_rewrite()
    {
        var payload = Encoding.UTF8.GetBytes("identical");
        var existing = Path.Combine(_installation.WorkshopAddonsRoot, "800000003.vpk");
        File.WriteAllBytes(existing, payload);
        var originalTime = File.GetLastWriteTimeUtc(existing);

        var pack = MakePack("800000003.vpk", payload);
        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(0, result.FilesCopied);
        Assert.Equal(originalTime, File.GetLastWriteTimeUtc(existing));
        Assert.Contains(result.Steps, s => s.Kind == "skip" && s.Note!.Contains("复用"));
    }

    [Fact]
    public void Existing_different_file_is_never_overwritten()
    {
        var existing = Path.Combine(_installation.WorkshopAddonsRoot, "800000004.vpk");
        File.WriteAllBytes(existing, Encoding.UTF8.GetBytes("local-version-different"));

        var pack = MakePack("800000004.vpk", Encoding.UTF8.GetBytes("remote-version"));
        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        // 文件没被覆盖
        Assert.Equal(Encoding.UTF8.GetBytes("local-version-different"), File.ReadAllBytes(existing));
        Assert.Contains(result.Steps, s => s.Kind == "skip" && !s.Success && s.Note!.Contains("VersionDiffers"));
    }

    [Fact]
    public void Corrupted_payload_is_discarded_and_not_installed()
    {
        var payload = Encoding.UTF8.GetBytes("good-bytes");
        var pack = MakePack("800000005.vpk", payload);

        // 篡改 ZIP 里的载荷
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
        {
            var entry = zip.Entries.First(e => e.FullName.StartsWith("payload/", StringComparison.Ordinal));
            using var stream = entry.Open();
            stream.SetLength(0);
            var junk = Encoding.UTF8.GetBytes("bad");
            stream.Write(junk, 0, junk.Length);
        }

        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "800000005.vpk")));
        Assert.Contains(result.Steps, s => s.Kind == "copy" && !s.Success);
    }

    [Fact]
    public void Empty_pack_reports_no_work()
    {
        var pack = Path.Combine(_root, "empty.l4d2pack");
        var manifest = new ModPackManifest { Name = "空包", Items = Array.Empty<ModPackItem>() };

        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(ModPackExporter.SerializeManifest(manifest));
        }

        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(0, result.FilesCopied);
        Assert.Contains(result.Log, l => l.Contains("没有需要复制文件"));
    }

    [Fact]
    public void Mixed_pack_imports_available_items_and_leaves_unresolved_items_untouched()
    {
        var payload = Encoding.UTF8.GetBytes("importable");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var payloadPath = $"payload/{sha}.vpk";
        var pack = Path.Combine(_root, "mixed.l4d2pack");
        var manifest = new ModPackManifest
        {
            Name = "混合包",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:800000010",
                    WorkshopId = "800000010",
                    Source = "workshop",
                    Title = "可导入项",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember { Name = "800000010.vpk", Bytes = payload.Length, Sha256 = sha, Payload = payloadPath },
                    },
                },
                new ModPackItem
                {
                    Key = "workshop:800000011",
                    WorkshopId = "800000011",
                    Source = "workshop",
                    Title = "只缺工坊项",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember { Name = "800000011.vpk", Bytes = 1234 },
                    },
                },
            },
        };

        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            var manifestEntry = zip.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
            {
                writer.Write(ModPackExporter.SerializeManifest(manifest));
            }

            var payloadEntry = zip.CreateEntry(payloadPath, CompressionLevel.NoCompression);
            using var target = payloadEntry.Open();
            target.Write(payload, 0, payload.Length);
        }

        var before = File.ReadAllBytes(_installation.AddonListPath);
        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(1, result.UnresolvedCount);
        Assert.True(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "800000010.vpk")));
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "800000011.vpk")));
        var parsed = new L4D2Mods.Infrastructure.Configuration.AddonListReader().Read(_installation.AddonListPath);
        Assert.True(parsed.Find(@"workshop\800000010.vpk")!.Enabled);
        Assert.NotEqual(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Contains(result.Steps, s => s.Kind == "skip" && s.Note is not null && s.Note.Contains("NeedDownload"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_bytes_changed_config_meaning_requires_fresh_plan_even_during_extraction(bool duringExtraction)
    {
        var ct = TestContext.Current.CancellationToken;
        const string name = "800000011.vpk";
        var pack = MakePack(name, "packed"u8.ToArray());
        var target = Path.Combine(_installation.WorkshopAddonsRoot, name);
        var original = Path.Combine(_installation.AddonsRoot, "小.vpk");
        var replacement = Path.Combine(_installation.AddonsRoot, "С.vpk"); // D0 A1 in UTF-8
        var bytes = "\"AddonList\"\n{\n\"С.vpk\" \"0\"\n}\n"u8.ToArray();
        File.WriteAllBytes(_installation.AddonListPath, bytes);
        File.WriteAllText(original, "installed");
        var importer = new ModPackImporter();
        var preview = importer.BuildPlan(pack, _installation);
        Assert.Equal("小.vpk", Assert.Single(preview.ConfigSnapshot!.Entries).Key);

        void Flip() => File.Move(original, replacement);
        if (!duringExtraction) Flip();
        var installer = new ModPackInstaller(_workDir) { AfterPayloadWrite = duringExtraction ? _ => Flip() : null };
        var result = installer.Install(pack, _installation, true, requireGameStopped: false,
            cancellationToken: ct, expectedPlan: preview);
        Assert.False(result.Success);
        Assert.Equal(duringExtraction ? "install" : "plan", result.Stage);
        Assert.Contains("重新加载", result.Error);
        Assert.Equal(bytes, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_installation.WorkshopAddonsRoot));

        var updated = importer.BuildPlan(pack, _installation);
        Assert.Equal(preview.ConfigSha256, updated.ConfigSha256);
        Assert.Equal(preview.Items, updated.Items);
        Assert.Equal("С.vpk", Assert.Single(updated.ConfigSnapshot!.Entries).Key);
        var retry = new ModPackInstaller(_workDir).Install(pack, _installation, true, requireGameStopped: false,
            cancellationToken: ct, expectedPlan: updated);
        Assert.True(retry.Success, retry.Error);
        Assert.True(File.Exists(target));
        var final = new AddonListReader().Read(_installation.AddonListPath);
        Assert.False(final.Find("С.vpk")!.Enabled);
        Assert.True(final.Find("workshop/" + name)!.Enabled);
    }

    private sealed class ChangeDuringPreflight(Action change) : IDiskSpaceProbe
    {
        private bool _changed;
        public DiskSpaceQueryResult QueryAvailableSpace(string path)
        {
            if (!_changed)
            {
                _changed = true;
                change();
            }
            return new DiskSpaceQueryResult
            {
                Available = true, AvailableFreeBytes = long.MaxValue,
                VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            };
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("replace")]
    [InlineData("config")]
    public void Preflight_race_preserves_config_and_rejects_a_stale_reuse_decision(string action)
    {
        var payload = "matching contents"u8.ToArray();
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "800000010.vpk");
        File.WriteAllBytes(target, payload);
        var pack = MakePack("800000010.vpk", payload);
        var config = _installation.AddonListPath;
        var expected = File.ReadAllText(config) + (action == "config" ? "// player edit\n" : "");
        var probe = new ChangeDuringPreflight(() =>
        {
            if (action == "delete") File.Delete(target);
            else if (action == "replace") File.WriteAllText(target, "different content");
            else File.WriteAllText(config, expected);
        });
        var result = new ModPackInstaller(_workDir, probe).Install(pack, _installation, commit: true,
            requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(expected, File.ReadAllText(config));
        Assert.Equal(action != "delete", File.Exists(target));
        if (action == "replace") Assert.Equal("different content", File.ReadAllText(target));
        Assert.Empty(result.AppliedAddonKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Desktop_preview_cannot_be_used_if_the_library_or_configuration_changed(bool config)
    {
        var bytes = "packed"u8.ToArray();
        const string name = "800000011.vpk";
        var pack = MakePack(name, bytes);
        var target = Path.Combine(_installation.WorkshopAddonsRoot, name);
        var preview = new ModPackImporter().BuildPlan(pack, _installation);
        Assert.Equal(1, preview.ImportCount);
        if (config) File.AppendAllText(_installation.AddonListPath, "// player edit\n");
        else File.WriteAllBytes(target, bytes);
        var before = File.ReadAllBytes(_installation.AddonListPath);
        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true,
            requireGameStopped: false, expectedPlan: preview, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("plan", result.Stage);
        Assert.Contains("重新加载", result.Error);
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Equal(!config, File.Exists(target));
    }

    [Theory]
    [InlineData("_00_l4d2mods_override.vpk")]
    [InlineData("_01_L4D2MODS_VMT_FIX.VPK")]
    [InlineData("_lm_101.vpk")]
    public void Manifest_only_reuse_cannot_disable_a_managed_file(string name)
    {
        var file = Path.Combine(_installation.AddonsRoot, name);
        File.WriteAllText(file, "managed");
        var config = _installation.AddonListPath;
        File.WriteAllText(config, $"\"AddonList\"\n{{\n\"{name}\" \"1\"\n}}\n");
        var original = File.ReadAllBytes(config);
        var manifest = new ModPackManifest
        {
            Name = "fixture",
            Items = [new ModPackItem
            {
                Key = "local:fixture", Source = "local", Enabled = false, Title = "fixture",
                Members = [new ModPackMember { Name = name, Payload = null, Bytes = new FileInfo(file).Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant() }],
            }],
        };
        var pack = Path.Combine(_root, "fixture.l4d2mods.json");
        File.WriteAllText(pack, ModPackExporter.SerializeManifest(manifest));
        var inspection = new ModPackInspector().Inspect(pack);
        Assert.Contains(inspection.Issues, i => i.Code == "managed-member");
        Assert.Null(new ModPackImporter().BuildPlan(pack, _installation, manifest).Manifest);
        var result = new ModPackInstaller(_workDir).Install(pack, _installation, commit: true,
            requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(original, File.ReadAllBytes(config));
        Assert.Equal("managed", File.ReadAllText(file));
    }
}
