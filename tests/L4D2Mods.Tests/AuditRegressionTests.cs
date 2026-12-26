using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Diagnostics;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 针对交接审查发现的真实缺陷（CRLF 破坏、ZIP 安全校验绕过、篡改包误报成功、
/// 保留名绕过、未声明 payload 文件、方案持久化）的回归测试。
/// </summary>
public sealed class AuditRegressionTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public AuditRegressionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-audit-{Guid.NewGuid():N}");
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

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"a.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Undo_preserves_config_edited_after_apply()
    {
        var reader = new AddonListReader();
        var applier = new L4D2Mods.Infrastructure.Operations.AddonListApplier(_root);
        var edit = new AddonListEditor().Compute(reader.Read(_installation.AddonListPath),
            new Dictionary<string, bool> { ["a.vpk"] = false });
        var result = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        File.AppendAllText(_installation.AddonListPath, "// external change\r\n");
        var expected = File.ReadAllBytes(_installation.AddonListPath);
        Assert.False(applier.Revert(result.JournalPath!, cancellationToken: TestContext.Current.CancellationToken).Success);
        Assert.Equal(expected, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Fact]
    public void Old_fatal_line_is_excluded_when_game_appends_to_log()
    {
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(log, "Engine Error: ED_Alloc: no free edicts\n");
        var checkpoint = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
        var start = DateTimeOffset.UtcNow.AddSeconds(-1);
        File.AppendAllText(log, "Disconnected normally\n");
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 100, 200, start,
            TimeSpan.FromSeconds(1), consoleCheckpoint: checkpoint);
        Assert.Empty(report.KeyErrorLines);
        Assert.Contains("Disconnected normally", report.ConsoleLogTail);
    }

    [Fact]
    public void Split_install_repairs_missing_volume_and_preserves_manifest_state()
    {
        var pack = Path.Combine(_root, "split.l4d2pack");
        var members = new List<ModPackMember>();
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            foreach (var (name, role) in new[] { ("demo_000.vpk", "archive"), ("demo_dir.vpk", "directory") })
            {
                var bytes = Encoding.UTF8.GetBytes(name);
                var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var payload = $"payload/{sha}.vpk";
                members.Add(new() { Name = name, Role = role, Bytes = bytes.Length, Sha256 = sha, Payload = payload });
                using var stream = zip.CreateEntry(payload).Open();
                stream.Write(bytes);
            }
            var manifest = new ModPackManifest { Items = new[]
            {
                new ModPackItem { Key = "local:demo", Enabled = false, Members = members },
            }};
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write(ModPackExporter.SerializeManifest(manifest));
        }
        File.WriteAllText(Path.Combine(_installation.AddonsRoot, "demo_dir.vpk"), "demo_dir.vpk");
        var result = new ModPackInstaller(_root).Install(pack, _installation, true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.FilesCopied);
        Assert.Equal("demo_000.vpk", File.ReadAllText(Path.Combine(_installation.AddonsRoot, "demo_000.vpk")));
        var config = new AddonListReader().Read(_installation.AddonListPath);
        Assert.False(config.Find("demo_dir.vpk")!.Enabled);
        Assert.Null(config.Find("demo_000.vpk"));
    }

    [Fact]
    public void Adding_entry_to_crlf_addonlist_preserves_pure_crlf()
    {
        var doc = new AddonListReader().Read(_installation.AddonListPath);
        Assert.Equal("CRLF", doc.NewlineStyle);

        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\999.vpk"] = true,
        });

        Assert.True(edit.Changed);
        // 去掉所有 \r\n 后不应残存任何孤立 \n
        Assert.DoesNotContain('\n', edit.Text.Replace("\r\n", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Inspector_rejects_reserved_name_with_extra_dot_and_undeclared_payload_file()
    {
        var packPath = Path.Combine(_root, "evil.l4d2pack");
        var manifest = new ModPackManifest
        {
            Name = "恶意包",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "local:1",
                    Source = "local",
                    Title = "坏文件名",
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = "CON.evil.vpk",
                            Role = "vpk",
                            Bytes = 0,
                        },
                    },
                },
            },
        };

        using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
        {
            var m = zip.CreateEntry("manifest.json");
            using (var w = new StreamWriter(m.Open(), new UTF8Encoding(false)))
                w.Write(ModPackExporter.SerializeManifest(manifest));

            var hidden = zip.CreateEntry("payload/hidden_backdoor.exe");
            using (var w = new StreamWriter(hidden.Open(), new UTF8Encoding(false)))
                w.Write("not-declared");
        }

        var inspection = new ModPackInspector().Inspect(packPath);
        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "member-name" && i.Severity == "error");
        Assert.Contains(inspection.Issues, i => i.Code == "extra-entry" && i.Severity == "error");
    }

    [Fact]
    public void Installer_reports_failure_when_all_payloads_are_corrupted()
    {
        var payload = Encoding.UTF8.GetBytes("good-content");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var packPath = Path.Combine(_root, "tampered.l4d2pack");

        var manifest = new ModPackManifest
        {
            Name = "篡改包",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:777",
                    WorkshopId = "777",
                    Source = "workshop",
                    Title = "被改过",
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = "777.vpk",
                            Role = "vpk",
                            Sha256 = sha,
                            Bytes = payload.Length,
                            Payload = $"payload/{sha}.vpk",
                        },
                    },
                },
            },
        };

        using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
        {
            var m = zip.CreateEntry("manifest.json");
            using (var w = new StreamWriter(m.Open(), new UTF8Encoding(false)))
                w.Write(ModPackExporter.SerializeManifest(manifest));

            var p = zip.CreateEntry($"payload/{sha}.vpk");
            using (var s = p.Open())
            {
                var bad = Encoding.UTF8.GetBytes("evil-content"); // 同长度但摘要不同
                s.Write(bad, 0, bad.Length);
            }
        }

        var result = new ModPackInstaller(Path.Combine(_root, "work"))
            .Install(packPath, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "777.vpk")));
    }

    [Fact]
    public void ProfileStore_roundtrips_and_deletes_atomically()
    {
        var store = new ProfileStore(Path.Combine(_root, "profiles.json"));
        Assert.Empty(store.LoadAll());

        var saved = store.Upsert(new ModProfile
        {
            Id = "p1",
            Name = "周五战役开黑",
            Role = "coop",
            States = new Dictionary<string, bool> { [@"workshop\111.vpk"] = true, ["a.vpk"] = false },
        });

        var loaded = store.LoadAll();
        Assert.Single(loaded);
        Assert.Equal("周五战役开黑", loaded[0].Name);
        Assert.Equal(1, loaded[0].EnabledCount);

        Assert.True(store.Delete(saved.Id));
        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void Importer_deduplicates_identical_mod_from_different_source_and_filename_by_sha256()
    {
        var payload = Encoding.UTF8.GetBytes("EXACT-SAME-MOD-BYTES-1234567890");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        // 接收方本地已有同名内容但不同文件名、不同来源（本地 addons/my_custom_copy.vpk）
        var localCopy = Path.Combine(_installation.AddonsRoot, "my_custom_copy.vpk");
        File.WriteAllBytes(localCopy, payload);

        // 发送方打包的是工坊来源 workshop/999888.vpk
        var packPath = Path.Combine(_root, "cross_source.l4d2pack");
        var manifest = new ModPackManifest
        {
            Name = "跨来源去重测试",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:999888",
                    WorkshopId = "999888",
                    Source = "workshop",
                    Title = "Same Mod From Workshop",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = "999888.vpk",
                            Role = "vpk",
                            Sha256 = sha,
                            Bytes = payload.Length,
                            Payload = $"payload/{sha}.vpk",
                        },
                    },
                },
            },
        };

        using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                w.Write(ModPackExporter.SerializeManifest(manifest));
            using (var s = zip.CreateEntry($"payload/{sha}.vpk").Open())
                s.Write(payload, 0, payload.Length);
        }

        var plan = new ModPackImporter().BuildPlan(packPath, _installation);
        Assert.Single(plan.Items);
        Assert.Equal(ImportAction.Reuse, plan.Items[0].Action);
        Assert.Equal(localCopy, plan.Items[0].LocalPath);
        Assert.Equal(0, plan.ImportCount);
        Assert.Contains("跨来源去重命中", plan.Items[0].Reason);
    }
}
