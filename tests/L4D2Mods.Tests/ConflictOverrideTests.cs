using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 纯本地无损覆盖补丁引擎测试：VPK v1 读写往返、.vmt 贴图依赖自动解析、三档安全边界与清除复原。
/// </summary>
public sealed class ConflictOverrideTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public ConflictOverrideTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-ovr-{Guid.NewGuid():N}");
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

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"workshop\\111.vpk\"\t\t\"1\"\n}\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VpkPatchWriter_roundtrips_with_ValvePak_reader()
    {
        var outVpk = Path.Combine(_root, "test_patch.vpk");
        var files = new Dictionary<string, byte[]>
        {
            ["materials/models/props_interiors/tvanimstatic.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\"\n{\n\t\"$basetexture\" \"models/props_interiors/tvanimstatic\"\n}\n"),
            ["materials/models/props_interiors/tvanimstatic.vtf"] = new byte[] { 0x56, 0x54, 0x46, 0x00, 0x07, 0x00, 0x00, 0x00 },
        };

        VpkPatchWriter.WriteVpk1(outVpk, files);

        var summary = new ValvePakVpkReader().Read(outVpk, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(summary.Succeeded, summary.Error);
        Assert.Equal(2, summary.EntryCount);
    }

    [Fact]
    public void Three_tier_safety_classification_blocks_scripts_and_maps()
    {
        Assert.Equal(OverrideTier.SafeCosmetic, ConflictOverrideService.ClassifyTier("materials/models/props_interiors/tvanimstatic.vmt"));
        Assert.Equal(OverrideTier.SafeCosmetic, ConflictOverrideService.ClassifyTier("sound/weapons/smg_silenced/fire.wav"));
        Assert.Equal(OverrideTier.ModelCaution, ConflictOverrideService.ClassifyTier("models/v_models/v_silenced_smg.mdl"));
        Assert.Equal(OverrideTier.BlockedLogic, ConflictOverrideService.ClassifyTier("scripts/vscripts/director_base.nut"));
        Assert.Equal(OverrideTier.BlockedLogic, ConflictOverrideService.ClassifyTier("maps/urban_flight_01.bsp"));
    }

    [Fact]
    public void Override_resolves_vmt_basetexture_dependency_applies_and_clears_cleanly()
    {
        var winnerVpk = Path.Combine(_installation.WorkshopAddonsRoot, "2655386719.vpk");
        VpkPatchWriter.WriteVpk1(winnerVpk, new Dictionary<string, byte[]>
        {
            ["materials/models/props_interiors/tvanimstatic.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\"\n{\n\t\"$basetexture\" \"models/props_interiors/custom_tv\"\n}\n"),
            ["materials/models/props_interiors/custom_tv.vtf"] = Encoding.UTF8.GetBytes("FAKE-VTF-BYTES"),
        });

        var svc = new ConflictOverrideService(Path.Combine(_root, "override_manifest.json"));
        var preview = svc.BuildPreview(
            "materials/models/props_interiors/tvanimstatic.vmt",
            "workshop:2655386719",
            winnerVpk,
            "R18 Television",
            new[] { "Urban Flight" });

        Assert.True(preview.Allowed);
        Assert.Equal(OverrideTier.SafeCosmetic, preview.Tier);
        // 自动识别并拉齐了 .vmt 引用的 custom_tv.vtf！
        Assert.Contains("materials/models/props_interiors/tvanimstatic.vmt", preview.FilesToBundle);
        Assert.Contains("materials/models/props_interiors/custom_tv.vtf", preview.FilesToBundle);

        var applied = svc.ApplyOverride(_installation, preview, requireGameStopped: false);
        Assert.True(applied.Success, applied.Error);
        Assert.Equal(2, applied.TotalBundledFiles);
        Assert.True(File.Exists(Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName)));

        var cleared = svc.ClearAllOverrides(_installation, requireGameStopped: false);
        Assert.True(cleared.Success, cleared.Error);
        Assert.False(File.Exists(Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName)));
    }

    [Fact]
    public void Material_preview_and_written_patch_use_only_real_references_including_quoted_paths()
    {
        var path = Path.Combine(_installation.WorkshopAddonsRoot, "111.vpk");
        const string main = "materials/main.vmt";
        const string material = """
            Patch
            {
                // "$basetexture" "unused"
                // include "materials/unused.vmt"
                "include" "materials/base layer.vmt"
                replace
                {
                    "$BASEtexture" "sky/blue sky"
                    $detail control // $bumpmap unused
                    "$comment" "quoted $detail unused"
                }
            }
            """;
        const string include = """
            UnlitGeneric
            {
                $bumpmap "sky\normal texture.vtf"
                include "main"
            }
            """;
        VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]>
        {
            [main] = Encoding.UTF8.GetBytes(material),
            ["materials/base layer.vmt"] = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(include)).ToArray(),
            ["materials/sky/blue sky.vtf"] = [1],
            ["materials/sky/blue.vtf"] = [2],
            ["materials/sky/normal texture.vtf"] = [3],
            ["materials/unused.vtf"] = [4],
            ["materials/unused.vmt"] = [5],
            ["materials/control.vtf"] = [6],
        });

        var service = new ConflictOverrideService(Path.Combine(_root, "override_manifest.json"));
        var preview = service.BuildPreview(main, "workshop:111", path, "Selected", ["Other"]);
        Assert.True(preview.Allowed);
        string[] expected = [main, "materials/base layer.vmt", "materials/sky/blue sky.vtf",
            "materials/sky/normal texture.vtf", "materials/control.vtf"];
        Assert.Equal(expected.Order(), preview.FilesToBundle.Order());
        var result = service.ApplyOverride(_installation, preview, requireGameStopped: false);
        Assert.True(result.Success, result.Error);
        var built = ReadAllVpkEntries(Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName));
        Assert.Equal(expected.Append("addoninfo.txt").Order(), built.Keys.Order());
        Assert.True(service.ClearAllOverrides(_installation, requireGameStopped: false).Success);
    }

    private static Dictionary<string, byte[]> ReadAllVpkEntries(string vpkPath)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
        foreach (var (_, entries) in pkg.Entries ?? throw new InvalidDataException("VPK 缺少目录"))
        {
            foreach (var entry in entries)
            {
                var p = (entry.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                pkg.ReadEntry(entry, out var bytes, validateCrc: false);
                result[p] = bytes ?? Array.Empty<byte>();
            }
        }

        return result;
    }

    [Fact]
    public void Single_to_group_switch_removes_stale_dependency_and_replaces_old_rule()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "1001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "1002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/old\" }");
        var oldVtf = Encoding.UTF8.GetBytes("OLD-VTF-FROM-A");
        var aVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 1 1]\" }");
        var bVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[0 1 0]\" }");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/old.vtf"] = oldVtf,
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtB,
            ["materials/ui/b.vmt"] = bVmtB,
        });

        var manifest = Path.Combine(_root, "ovr_single_to_group.json");
        var svc = new ConflictOverrideService(manifest);

        // 1. Single path a.vmt -> A
        var p1 = svc.BuildPreview("materials/ui/a.vmt", "workshop:1001", modA, "Mod A", new[] { "Mod B" });
        var r1 = svc.ApplyOverride(_installation, p1, requireGameStopped: false);
        Assert.True(r1.Success, r1.Error);
        var entries1 = ReadAllVpkEntries(r1.PatchVpkPath!);
        Assert.Equal(new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/old.vtf" }, entries1.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtA, entries1["materials/ui/a.vmt"]);
        Assert.Equal(oldVtf, entries1["materials/ui/old.vtf"]);

        // 2. Group [a.vmt, b.vmt] -> B
        var p2 = svc.BuildGroupPreview(new[] { "materials/ui/a.vmt", "materials/ui/b.vmt" }, "workshop:1002", modB, "Mod B", new[] { "Mod A" });
        var r2 = svc.ApplyOverride(_installation, p2, requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);
        var entries2 = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/b.vmt" }, entries2.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtB, entries2["materials/ui/a.vmt"]);
        Assert.Equal(bVmtB, entries2["materials/ui/b.vmt"]);

        var rules = new ConflictOverrideService(manifest).LoadRules();
        Assert.Equal(2, rules.Count);
        Assert.All(rules, r => Assert.Equal("workshop:1002", r.WinnerStableKey));
    }

    [Fact]
    public void Group_to_single_switch_keeps_untouched_member_and_drops_replaced_dependency()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "2001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "2002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/a_only\" }");
        var aOnlyVtf = Encoding.UTF8.GetBytes("A-ONLY-VTF");
        var bVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/b_only\" }");
        var bOnlyVtf = Encoding.UTF8.GetBytes("B-ONLY-VTF");
        var aVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[0.5 0.5 0.5]\" }");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/a_only.vtf"] = aOnlyVtf,
            ["materials/ui/b.vmt"] = bVmtA,
            ["materials/ui/b_only.vtf"] = bOnlyVtf,
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtB,
        });

        var manifest = Path.Combine(_root, "ovr_group_to_single.json");
        var svc = new ConflictOverrideService(manifest);

        var p1 = svc.BuildGroupPreview(new[] { "materials/ui/a.vmt", "materials/ui/b.vmt" }, "workshop:2001", modA, "Mod A", new[] { "Mod B" });
        Assert.True(svc.ApplyOverride(_installation, p1, requireGameStopped: false).Success);

        var p2 = svc.BuildPreview("materials/ui/a.vmt", "workshop:2002", modB, "Mod B", new[] { "Mod A" });
        var r2 = svc.ApplyOverride(_installation, p2, requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);

        var entries = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/b.vmt", "materials/ui/b_only.vtf" }, entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtB, entries["materials/ui/a.vmt"]);
        Assert.Equal(bVmtA, entries["materials/ui/b.vmt"]);
        Assert.Equal(bOnlyVtf, entries["materials/ui/b_only.vtf"]);
    }

    [Fact]
    public void Partially_overlapping_groups_preserve_non_overlapping_winner_and_clean_stale_deps()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "3001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "3002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/a_tex\" }");
        var aTex = Encoding.UTF8.GetBytes("A-TEX");
        var bVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/b_old\" }");
        var bOld = Encoding.UTF8.GetBytes("B-OLD");
        var bVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/b_new\" }");
        var bNew = Encoding.UTF8.GetBytes("B-NEW");
        var cVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 0 0]\" }");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/a_tex.vtf"] = aTex,
            ["materials/ui/b.vmt"] = bVmtA,
            ["materials/ui/b_old.vtf"] = bOld,
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/ui/b.vmt"] = bVmtB,
            ["materials/ui/b_new.vtf"] = bNew,
            ["materials/ui/c.vmt"] = cVmtB,
        });

        var manifest = Path.Combine(_root, "ovr_partial_overlap.json");
        var svc = new ConflictOverrideService(manifest);

        Assert.True(svc.ApplyOverride(_installation,
            svc.BuildGroupPreview(new[] { "materials/ui/a.vmt", "materials/ui/b.vmt" }, "workshop:3001", modA, "Mod A", new[] { "Mod B" }),
            requireGameStopped: false).Success);

        var r2 = svc.ApplyOverride(_installation,
            svc.BuildGroupPreview(new[] { "materials/ui/b.vmt", "materials/ui/c.vmt" }, "workshop:3002", modB, "Mod B", new[] { "Mod A" }),
            requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);

        var entries = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(
            new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/a_tex.vtf", "materials/ui/b.vmt", "materials/ui/b_new.vtf", "materials/ui/c.vmt" },
            entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtA, entries["materials/ui/a.vmt"]);
        Assert.Equal(aTex, entries["materials/ui/a_tex.vtf"]);
        Assert.Equal(bVmtB, entries["materials/ui/b.vmt"]);
        Assert.Equal(bNew, entries["materials/ui/b_new.vtf"]);
        Assert.Equal(cVmtB, entries["materials/ui/c.vmt"]);
    }

    [Fact]
    public void Shared_dependency_is_retained_while_another_active_rule_still_references_it()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "4001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "4002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/shared\" }");
        var bVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/shared\" }");
        var sharedVtf = Encoding.UTF8.GetBytes("SHARED-VTF");
        var aVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[0 0 1]\" }");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/b.vmt"] = bVmtA,
            ["materials/ui/shared.vtf"] = sharedVtf,
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtB,
        });

        var manifest = Path.Combine(_root, "ovr_shared_dep.json");
        var svc = new ConflictOverrideService(manifest);

        Assert.True(svc.ApplyOverride(_installation,
            svc.BuildGroupPreview(new[] { "materials/ui/a.vmt", "materials/ui/b.vmt" }, "workshop:4001", modA, "Mod A", new[] { "Mod B" }),
            requireGameStopped: false).Success);

        var r2 = svc.ApplyOverride(_installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:4002", modB, "Mod B", new[] { "Mod A" }),
            requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);

        var entries = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/b.vmt", "materials/ui/shared.vtf" }, entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtB, entries["materials/ui/a.vmt"]);
        Assert.Equal(bVmtA, entries["materials/ui/b.vmt"]);
        Assert.Equal(sharedVtf, entries["materials/ui/shared.vtf"]);
    }

    [Fact]
    public void Legacy_grouped_manifest_reloads_and_migrates_cleanly_or_refuses_unsafe_split()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "5001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "5002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/old_a\" }");
        var oldA = Encoding.UTF8.GetBytes("OLD-A");
        var bVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"ui/keep_b\" }");
        var keepB = Encoding.UTF8.GetBytes("KEEP-B");
        var aVmtB = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 1 0]\" }");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/old_a.vtf"] = oldA,
            ["materials/ui/b.vmt"] = bVmtA,
            ["materials/ui/keep_b.vtf"] = keepB,
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtB,
        });

        var patchPath = Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName);
        VpkPatchWriter.WriteVpk1(patchPath, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = aVmtA,
            ["materials/ui/old_a.vtf"] = oldA,
            ["materials/ui/b.vmt"] = bVmtA,
            ["materials/ui/keep_b.vtf"] = keepB,
        });

        // Case 1: Legacy grouped rule WITH WinnerVpkPath -> safe partial split after restart (new instance)
        var manifestWithSource = Path.Combine(_root, "ovr_legacy_with_src.json");
        var legacyRulesWithSrc = new[]
        {
            new OverrideRuleRecord
            {
                ConflictPath = "materials/ui/a.vmt|materials/ui/b.vmt",
                WinnerStableKey = "workshop:5001",
                WinnerVpkPath = modA,
                WinnerDisplayName = "Mod A",
                LoserDisplayNames = new[] { "Mod B" },
                BundledFiles = new[] { "materials/ui/a.vmt", "materials/ui/b.vmt", "materials/ui/keep_b.vtf", "materials/ui/old_a.vtf" },
                CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1),
            },
        };
        File.WriteAllText(manifestWithSource, JsonSerializer.Serialize(legacyRulesWithSrc));

        var reopened = new ConflictOverrideService(manifestWithSource);
        var res = reopened.ApplyOverride(_installation,
            reopened.BuildPreview("materials/ui/a.vmt", "workshop:5002", modB, "Mod B", new[] { "Mod A" }),
            requireGameStopped: false);
        Assert.True(res.Success, res.Error);
        var entries = ReadAllVpkEntries(res.PatchVpkPath!);
        Assert.Equal(new[] { "addoninfo.txt", "materials/ui/a.vmt", "materials/ui/b.vmt", "materials/ui/keep_b.vtf" }, entries.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(aVmtB, entries["materials/ui/a.vmt"]);
        Assert.Equal(keepB, entries["materials/ui/keep_b.vtf"]);

        // Case 2: Legacy grouped rule WITHOUT WinnerVpkPath on partial overlap -> must refuse and preserve existing patch & manifest
        var manifestNoSource = Path.Combine(_root, "ovr_legacy_no_src.json");
        var legacyRulesNoSrc = new[]
        {
            new OverrideRuleRecord
            {
                ConflictPath = "materials/ui/a.vmt|materials/ui/b.vmt",
                WinnerStableKey = "workshop:5001",
                WinnerVpkPath = null,
                WinnerDisplayName = "Mod A",
                LoserDisplayNames = new[] { "Mod B" },
                BundledFiles = new[] { "materials/ui/a.vmt", "materials/ui/b.vmt", "materials/ui/keep_b.vtf" },
                CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1),
            },
        };
        File.WriteAllText(manifestNoSource, JsonSerializer.Serialize(legacyRulesNoSrc));
        var patchBefore = File.ReadAllBytes(patchPath);
        var manifestBefore = File.ReadAllBytes(manifestNoSource);

        var svcNoSrc = new ConflictOverrideService(manifestNoSource);
        var blocked = svcNoSrc.ApplyOverride(_installation,
            svcNoSrc.BuildPreview("materials/ui/a.vmt", "workshop:5002", modB, "Mod B", new[] { "Mod A" }),
            requireGameStopped: false);
        Assert.False(blocked.Success);
        Assert.Contains("旧版分组规则", blocked.Error);
        Assert.Equal(patchBefore, File.ReadAllBytes(patchPath));
        Assert.Equal(manifestBefore, File.ReadAllBytes(manifestNoSource));
    }

    [Fact]
    public void Failure_in_source_vpk_or_missing_addonlist_rolls_back_and_preserves_existing_patch()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "6001.vpk");
        var badVpk = Path.Combine(_installation.WorkshopAddonsRoot, "6002.vpk");
        var aVmtA = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 1 1]\" }");
        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]> { ["materials/ui/a.vmt"] = aVmtA });
        File.WriteAllBytes(badVpk, Encoding.UTF8.GetBytes("NOT-A-VALID-VPK"));

        var manifest = Path.Combine(_root, "ovr_rollback.json");
        var svc = new ConflictOverrideService(manifest);

        var r1 = svc.ApplyOverride(_installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:6001", modA, "Mod A", new[] { "Mod B" }),
            requireGameStopped: false);
        Assert.True(r1.Success, r1.Error);

        var patchPath = r1.PatchVpkPath!;
        var patchBefore = File.ReadAllBytes(patchPath);
        var manifestBefore = File.ReadAllBytes(manifest);
        var addonListBefore = File.ReadAllBytes(_installation.AddonListPath);

        // 1. Corrupt source VPK
        var badPreview = svc.BuildPreview("materials/ui/a.vmt", "workshop:6002", badVpk, "Bad Mod", new[] { "Mod A" });
        var failCorrupt = svc.ApplyOverride(_installation, badPreview, requireGameStopped: false);
        Assert.False(failCorrupt.Success);
        Assert.Equal(patchBefore, File.ReadAllBytes(patchPath));
        Assert.Equal(manifestBefore, File.ReadAllBytes(manifest));
        Assert.Equal(addonListBefore, File.ReadAllBytes(_installation.AddonListPath));

        // 2. Missing addonlist.txt
        File.Delete(_installation.AddonListPath);
        var failMissingConfig = svc.ApplyOverride(_installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:6001", modA, "Mod A", new[] { "Mod B" }),
            requireGameStopped: false);
        Assert.False(failMissingConfig.Success);
        Assert.Equal(patchBefore, File.ReadAllBytes(patchPath));
        Assert.Equal(manifestBefore, File.ReadAllBytes(manifest));
    }

    [Fact]
    public void Three_way_model_and_sound_overrides_are_independent_and_preserve_each_category_winner()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "9001.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "9002.vpk");
        var modC = Path.Combine(_installation.WorkshopAddonsRoot, "9003.vpk");
        var modelA = Encoding.UTF8.GetBytes("MODEL-BYTES-A");
        var soundA = Encoding.UTF8.GetBytes("SOUND-BYTES-A");
        var modelB = Encoding.UTF8.GetBytes("MODEL-BYTES-B");
        var soundB = Encoding.UTF8.GetBytes("SOUND-BYTES-B");
        var modelC = Encoding.UTF8.GetBytes("MODEL-BYTES-C");
        var soundC = Encoding.UTF8.GetBytes("SOUND-BYTES-C");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]> { ["models/weapons/demo.mdl"] = modelA, ["sound/weapons/demo.wav"] = soundA });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]> { ["models/weapons/demo.mdl"] = modelB, ["sound/weapons/demo.wav"] = soundB });
        VpkPatchWriter.WriteVpk1(modC, new Dictionary<string, byte[]> { ["models/weapons/demo.mdl"] = modelC, ["sound/weapons/demo.wav"] = soundC });

        var svc = new ConflictOverrideService(Path.Combine(_root, "ovr_3way.json"));

        // Step 1: Select ONLY A's model -> sound MUST NOT be bundled
        var pModel = svc.BuildGroupPreview(new[] { "models/weapons/demo.mdl" }, "workshop:9001", modA, "Mod A", new[] { "Mod B", "Mod C" });
        var r1 = svc.ApplyOverride(_installation, pModel, requireGameStopped: false);
        Assert.True(r1.Success, r1.Error);
        var entries1 = ReadAllVpkEntries(r1.PatchVpkPath!);
        Assert.True(entries1.ContainsKey("models/weapons/demo.mdl"));
        Assert.False(entries1.ContainsKey("sound/weapons/demo.wav"));
        Assert.Equal(modelA, entries1["models/weapons/demo.mdl"]);

        // Step 2: Select ONLY C's sound -> A's model preserved AND C's sound added byte-for-byte
        var pSound = svc.BuildGroupPreview(new[] { "sound/weapons/demo.wav" }, "workshop:9003", modC, "Mod C", new[] { "Mod A", "Mod B" });
        var r2 = svc.ApplyOverride(_installation, pSound, requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);
        var entries2 = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(modelA, entries2["models/weapons/demo.mdl"]);
        Assert.Equal(soundC, entries2["sound/weapons/demo.wav"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deleted_winner_keeps_its_files_and_identifies_the_rule_in_the_warning(bool batch)
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "9101.vpk");
        var modC = Path.Combine(_installation.WorkshopAddonsRoot, "9103.vpk");
        var modelA = Encoding.UTF8.GetBytes("MODEL-A-HISTORICAL");
        var soundC = Encoding.UTF8.GetBytes("SOUND-C-NEW");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]> { ["models/weapons/hist.mdl"] = modelA });
        VpkPatchWriter.WriteVpk1(modC, new Dictionary<string, byte[]> { ["sound/weapons/new.wav"] = soundC });

        var svc = new ConflictOverrideService(Path.Combine(_root, "ovr_missing_hist.json"));
        var r1 = svc.ApplyOverride(
            _installation,
            svc.BuildPreview("models/weapons/hist.mdl", "workshop:9101", modA, "Mod A", new[] { "Mod B" }),
            requireGameStopped: false);
        Assert.True(r1.Success, r1.Error);

        // 模拟用户后续退订/删除了历史胜出方 Mod A
        File.Delete(modA);

        // 新增完全无关的音效冲突补丁时，不得因 Mod A 已删而报错瘫痪
        var sound = svc.BuildPreview("sound/weapons/new.wav", "workshop:9103", modC, "Mod C", ["Mod D"]);
        var r2 = batch ? svc.ApplyOverridesBatch(_installation, [sound], requireGameStopped: false)
            : svc.ApplyOverride(_installation, sound, requireGameStopped: false);
        Assert.True(r2.Success, r2.Error);
        Assert.NotEmpty(r2.Warnings);
        Assert.Contains(r2.Warnings, w => w.Contains("models/weapons/hist.mdl", StringComparison.OrdinalIgnoreCase));

        var missing = svc.FindRulesWithMissingSource();
        var missingRule = Assert.Single(missing);
        Assert.Equal("models/weapons/hist.mdl", missingRule.ConflictPath);

        var entries = ReadAllVpkEntries(r2.PatchVpkPath!);
        Assert.Equal(modelA, entries["models/weapons/hist.mdl"]);
        Assert.Equal(soundC, entries["sound/weapons/new.wav"]);
    }

    [Fact]
    public void RemoveRules_removes_single_missing_source_rule_and_clears_when_last_rule_removed()
    {
        var modA = Path.Combine(_installation.WorkshopAddonsRoot, "9201.vpk");
        var modB = Path.Combine(_installation.WorkshopAddonsRoot, "9202.vpk");
        var modelA = Encoding.UTF8.GetBytes("MODEL-A-TO-REMOVE");
        var soundB = Encoding.UTF8.GetBytes("SOUND-B-KEEP");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]> { ["models/weapons/old.mdl"] = modelA });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]> { ["sound/weapons/keep.wav"] = soundB });

        var svc = new ConflictOverrideService(Path.Combine(_root, "ovr_remove_single.json"));
        Assert.True(svc.ApplyOverride(_installation, svc.BuildPreview("models/weapons/old.mdl", "workshop:9201", modA, "Mod A", new[] { "Other" }), requireGameStopped: false).Success);
        Assert.True(svc.ApplyOverride(_installation, svc.BuildPreview("sound/weapons/keep.wav", "workshop:9202", modB, "Mod B", new[] { "Other" }), requireGameStopped: false).Success);

        // 即使原胜出方 Mod A 已删，仍可精准移除该单条规则而保留 Mod B
        File.Delete(modA);
        var rem1 = svc.RemoveRules(_installation, new[] { "models/weapons/old.mdl" }, requireGameStopped: false);
        Assert.True(rem1.Success, rem1.Error);
        Assert.Equal(1, rem1.ActiveRuleCount);
        Assert.Empty(svc.FindRulesWithMissingSource());

        var remainingEntries = ReadAllVpkEntries(rem1.PatchVpkPath!);
        Assert.False(remainingEntries.ContainsKey("models/weapons/old.mdl"));
        Assert.Equal(soundB, remainingEntries["sound/weapons/keep.wav"]);

        // 移除最后一条规则自动事务性清除补丁并同步关闭 addonlist.txt 中的补丁登记
        var rem2 = svc.RemoveRules(_installation, new[] { "sound/weapons/keep.wav" }, requireGameStopped: false);
        Assert.True(rem2.Success, rem2.Error);
        Assert.Equal(0, rem2.ActiveRuleCount);
        Assert.False(File.Exists(Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName)));
        Assert.False(new L4D2Mods.Infrastructure.Configuration.AddonListReader().Read(_installation.AddonListPath).Find(ConflictOverrideService.PatchFileName)?.Enabled == true);
    }
}
