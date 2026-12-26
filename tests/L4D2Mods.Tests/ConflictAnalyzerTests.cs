using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// F06 冲突引擎：只比较启用的包，元数据折叠，同内容可识别。
/// </summary>
public sealed class ConflictAnalyzerTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public ConflictAnalyzerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-conf-{Guid.NewGuid():N}");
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

    private static void WriteVpk(string path, params (string EntryPath, string Content)[] entries)
    {
        using var package = new Package();
        foreach (var (entryPath, content) in entries)
        {
            package.AddFile(entryPath, Encoding.UTF8.GetBytes(content), multiChunk: false);
        }

        package.Write(path, repack: false);
    }

    private void WriteAddonList(params (string Key, string Value)[] entries)
    {
        var sb = new StringBuilder("\"AddonList\"\n{\n");
        foreach (var (key, value) in entries)
        {
            sb.Append($"\t\"{key}\"\t\t\"{value}\"\n");
        }

        sb.Append("}\n");
        File.WriteAllText(_installation.AddonListPath, sb.ToString(), new UTF8Encoding(false));
    }

    [Fact]
    public void Same_path_different_content_is_a_resource_conflict()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), ("materials/x.vmt", "content-A"));
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), ("materials/x.vmt", "content-B-different"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var conflict = Assert.Single(report.Conflicts);
        Assert.Equal("materials/x.vmt", conflict.EntryPath);
        Assert.False(conflict.SameContent);
        Assert.False(conflict.IsMetadata);
        Assert.Equal(2, conflict.Providers.Count);
        Assert.Equal(1, report.ResourceConflicts);
        Assert.Equal(1, report.DifferingCount);
    }

    [Fact]
    public void Same_path_same_content_is_marked_identical()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), ("materials/same.vmt", "identical"));
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), ("materials/same.vmt", "identical"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var conflict = Assert.Single(report.Conflicts);
        Assert.True(conflict.SameContent);
        Assert.Equal(1, report.IdenticalCount);
        Assert.Equal(0, report.DifferingCount);
    }

    [Fact]
    public void Metadata_overlap_is_folded_out_of_resource_conflicts()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "a.vpk"),
            ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"A\"}"),
            ("addonimage.jpg", "jpg-A"),
            ("materials/m.vmt", "m"));
        WriteVpk(
            Path.Combine(AddonsRoot, "b.vpk"),
            ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"B\"}"),
            ("addonimage.jpg", "jpg-B-different"),
            ("materials/m.vmt", "m"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, report.MetadataOverlaps);
        Assert.Equal(1, report.ResourceConflicts);
        Assert.Contains(report.Conflicts, c => c.EntryPath == "materials/m.vmt" && !c.IsMetadata);
        Assert.All(
            report.Conflicts.Where(c => c.IsMetadata),
            c => Assert.True(c.EntryPath is "addoninfo.txt" or "addonimage.jpg"));
    }

    [Fact]
    public void Disabled_packages_do_not_participate()
    {
        WriteVpk(Path.Combine(AddonsRoot, "on.vpk"), ("materials/z.vmt", "x"));
        WriteVpk(Path.Combine(AddonsRoot, "off.vpk"), ("materials/z.vmt", "y"));
        WriteAddonList(("on.vpk", "1"), ("off.vpk", "0"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(report.Conflicts);
        Assert.Equal(1, report.EnabledMods);
        Assert.Equal(2, report.TotalMods);
    }

    [Fact]
    public void Packages_not_listed_in_addonlist_are_ignored()
    {
        WriteVpk(Path.Combine(AddonsRoot, "listed.vpk"), ("materials/q.vmt", "1"));
        WriteVpk(Path.Combine(AddonsRoot, "unlisted.vpk"), ("materials/q.vmt", "2"));
        WriteAddonList(("listed.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(report.Conflicts);
        Assert.Equal(1, report.EnabledMods);
    }

    [Fact]
    public void Broken_package_is_skipped_with_diagnostic()
    {
        WriteVpk(Path.Combine(AddonsRoot, "good.vpk"), ("materials/g.vmt", "1"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "broken.vpk"), Encoding.UTF8.GetBytes("not a vpk"));
        WriteAddonList(("good.vpk", "1"), ("broken.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(report.Diagnostics, d => d.Contains("broken.vpk") && d.Contains("读取目录失败"));
        Assert.Equal(2, report.EnabledMods);   // 两个都在 addonlist 里启用了
        Assert.Equal(1, report.AnalyzedMods);  // 但只有一个成功读到目录
    }

    [Fact]
    public void No_overlap_means_no_conflict()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), ("materials/one.vmt", "1"));
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), ("materials/two.vmt", "2"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(report.Conflicts);
        Assert.Equal(2, report.TotalEntries);
    }

    [Fact]
    public void Managed_patches_do_not_create_or_change_user_conflicts()
    {
        const string fix = Infrastructure.Optimization.SafehousePluginService.VmtFixPatchFileName;
        const string patch = ConflictOverrideService.PatchFileName;
        foreach (var name in new[] { fix, patch, "a.vpk", "b.vpk" })
        {
            WriteVpk(Path.Combine(AddonsRoot, name), ("materials/test.vmt", name == fix ? "fix" : "original"));
        }

        WriteAddonList((fix, "1"), (patch, "1"), ("a.vpk", "1"), ("b.vpk", "1"));
        var report = new ConflictAnalyzer().Analyze(_installation, TestContext.Current.CancellationToken);
        Assert.Equal(2, report.EnabledMods);
        var conflict = Assert.Single(report.Conflicts);
        Assert.True(conflict.SameContent);
        Assert.Equal(2, conflict.Providers.Count);
    }

    [Fact]
    public void Cancellation_is_observed_even_with_no_enabled_mods()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new ConflictAnalyzer().Analyze(_installation, source.Token));
    }

    [Fact]
    public void Resource_index_includes_all_providers_and_skips_metadata()
    {
        foreach (var name in new[] { "a.vpk", "b.vpk", "c.vpk" })
        {
            WriteVpk(Path.Combine(AddonsRoot, name), ("addoninfo.txt", name),
                ("materials/shared.vmt", name), ("materials/" + name + ".vmt", name));
        }

        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"), ("c.vpk", "1"));
        var report = new ConflictAnalyzer().Analyze(_installation, TestContext.Current.CancellationToken);
        Assert.Equal(1, report.MetadataOverlaps);
        var paths = report.BuildResourcePathsByMod();
        Assert.Equal(3, paths.Count);
        Assert.All(paths.Values, list => Assert.Equal("materials/shared.vmt", Assert.Single(list)));
    }

    [Fact]
    public async Task IConflictAnalyzer_AnalyzeAsync_returns_same_report_and_honors_cancellation()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), ("materials/x.vmt", "content-A"));
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), ("materials/x.vmt", "content-B"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "broken.vpk"), Encoding.UTF8.GetBytes("bad"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"), ("broken.vpk", "1"));

        IConflictAnalyzer analyzer = new ConflictAnalyzer();
        var report = await analyzer.AnalyzeAsync(
            _installation,
            enabledOverrides: null,
            titleByKey: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, report.EnabledMods);
        Assert.Equal(2, report.AnalyzedMods);
        Assert.Equal(1, report.SkippedMods);
        Assert.True(report.HasUncheckedMods);
        Assert.Equal(1, report.DifferingCount);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            analyzer.AnalyzeAsync(_installation, cancellationToken: cts.Token));
    }

    [Fact]
    public void ConflictGrouping_v2_ignore_key_detects_new_path_and_preserves_legacy_v1_compatibility()
    {
        var providers = new[] { "workshop:200", "workshop:100" };
        var initialPaths = new[] { "models/gun_b.mdl" };

        var legacyKey = ConflictGrouping.ComputeLegacyIgnoreKey(providers, initialPaths);
        Assert.Equal("workshop:100+workshop:200|models/gun_b.mdl", legacyKey);

        var v2Initial = ConflictGrouping.ComputeIgnoreKey(providers, "models", initialPaths);
        Assert.StartsWith(ConflictGrouping.IgnoreKeyV2Prefix, v2Initial, StringComparison.Ordinal);

        // 旧版 v1 键对未变化的组保持兼容（不丢失既有忽略）
        var legacyIgnored = new HashSet<string>(StringComparer.Ordinal)
        {
            legacyKey,
            "workshop:900+workshop:901|sound/unrelated.wav",
        };
        Assert.True(ConflictGrouping.IsGroupIgnored(providers, "models", initialPaths, legacyIgnored));

        // 同一 MOD 组合新增冲突路径（无论字典序在前或在后），v2 键都会变化，绝不静默吞掉新冲突
        var v2WithEarlierPath = ConflictGrouping.ComputeIgnoreKey(providers, "models", new[] { "models/gun_a.mdl", "models/gun_b.mdl" });
        var v2WithLaterPath = ConflictGrouping.ComputeIgnoreKey(providers, "models", new[] { "models/gun_b.mdl", "models/gun_z.mdl" });
        Assert.NotEqual(v2Initial, v2WithEarlierPath);
        Assert.NotEqual(v2Initial, v2WithLaterPath);
        Assert.NotEqual(v2WithEarlierPath, v2WithLaterPath);

        // 顺序无关性
        Assert.Equal(
            v2WithLaterPath,
            ConflictGrouping.ComputeIgnoreKey(new[] { "workshop:100", "workshop:200" }, "MODELS", new[] { "MODELS\\GUN_Z.MDL", "models/gun_b.mdl" }));

        var v2Ignored = new HashSet<string>(StringComparer.Ordinal) { v2Initial };
        Assert.True(ConflictGrouping.IsGroupIgnored(providers, "models", initialPaths, v2Ignored));
        Assert.False(ConflictGrouping.IsGroupIgnored(providers, "models", new[] { "models/gun_a.mdl", "models/gun_b.mdl" }, v2Ignored));
        Assert.False(ConflictGrouping.IsGroupIgnored(providers, "models", new[] { "models/gun_b.mdl", "models/gun_z.mdl" }, v2Ignored));

        // 取消忽略同时清除 v2 键与匹配的旧 v1 键，但不碰无关记录
        Assert.True(ConflictGrouping.RemoveIgnore(legacyIgnored, providers, "models", initialPaths));
        Assert.DoesNotContain(legacyKey, legacyIgnored);
        Assert.Contains("workshop:900+workshop:901|sound/unrelated.wav", legacyIgnored);
    }

    [Fact]
    public void ConflictGrouping_isolates_categories_and_respects_patch_enabled_state_per_report_source()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "a.vpk"),
            ("models/w_rifle.mdl", "mdl-A"),
            ("sound/weapons/fire.wav", "wav-A"),
            ("scripts/weapon_rifle.txt", "scr-A"));
        WriteVpk(
            Path.Combine(AddonsRoot, "b.vpk"),
            ("models/w_rifle.mdl", "mdl-B-diff"),
            ("sound/weapons/fire.wav", "wav-B-diff"),
            ("scripts/weapon_rifle.txt", "scr-B-diff"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, TestContext.Current.CancellationToken);
        var rules = new[]
        {
            new OverrideRuleRecord
            {
                ConflictPath = "sound/weapons/fire.wav",
                WinnerStableKey = "local:a.vpk",
                WinnerDisplayName = "Mod A",
                LoserDisplayNames = new[] { "Mod B" },
                BundledFiles = new[] { "sound/weapons/fire.wav" },
                CreatedUtc = DateTimeOffset.UtcNow,
            },
        };

        // 磁盘报告补丁启用 -> sound 组应标记为已覆盖，models 与 scripts 独立分组且未覆盖
        var diskOverrides = ConflictGrouping.BuildActiveOverrideMap(rules, patchEnabled: true);
        var diskGroups = ConflictGrouping.GroupConflicts(report, diskOverrides);
        Assert.Equal(3, diskGroups.Count);
        Assert.Single(diskGroups, g => g.TopLevel == "sound" && g.IsOverridden);
        Assert.Single(diskGroups, g => g.TopLevel == "models" && !g.IsOverridden && !g.IsBlockedLogic);
        Assert.Single(diskGroups, g => g.TopLevel == "scripts" && !g.IsOverridden && g.IsBlockedLogic);

        // 草稿报告中补丁被标为停用 -> sound 组不得继续显示已覆盖
        var draftOverrides = ConflictGrouping.BuildActiveOverrideMap(rules, patchEnabled: false);
        var draftGroups = ConflictGrouping.GroupConflicts(report, draftOverrides);
        Assert.Equal(3, draftGroups.Count);
        Assert.All(draftGroups, g => Assert.False(g.IsOverridden));
    }
}
