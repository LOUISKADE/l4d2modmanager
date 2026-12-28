using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Scanning;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ModScannerTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public ModScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-scan-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            BuildId = "23990068",
            ManifestValid = true,
            IsUsable = true,
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string AddonsRoot => Path.Combine(_installation.GameDataRoot, "addons");

    private static void WriteVpk(string path, params (string Path, string Content)[] entries)
    {
        using var package = new Package();
        foreach (var (entryPath, content) in entries)
        {
            package.AddFile(entryPath, Encoding.UTF8.GetBytes(content), multiChunk: false);
        }

        package.Write(path, repack: false);
    }

    [Fact]
    public void Scans_single_file_local_vpk_and_marks_enabled_from_addonlist()
    {
        var vpkPath = Path.Combine(AddonsRoot, "mymap.vpk");
        WriteVpk(vpkPath, ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"我的地图\"\n}\n"));
        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"mymap.vpk\"\t\t\"1\"\n}\n");

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.Equal(ModSource.Local, mod.Source);
        Assert.Equal(ModPackageShape.SingleFile, mod.Shape);
        Assert.Equal("我的地图", mod.DisplayName);
        Assert.True(mod.Enabled);
        Assert.Equal("addonlist.txt", mod.EnabledEvidence);
        Assert.Null(mod.Problem);
        Assert.Single(mod.Members);
    }

    [Fact]
    public void Groups_dir_vpk_with_its_volume_files_into_one_entry()
    {
        var dirPath = Path.Combine(AddonsRoot, "bigmap_dir.vpk");
        WriteVpk(dirPath, ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"三卷战役\"\n}\n"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "bigmap_000.vpk"), new byte[64]);
        File.WriteAllBytes(Path.Combine(AddonsRoot, "bigmap_001.vpk"), new byte[64]);

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.Equal(ModPackageShape.SplitVolume, mod.Shape);
        Assert.Equal(3, mod.Members.Count);
        Assert.Contains(mod.Members, m => m.Role == "dir");
        Assert.Contains(mod.Members, m => m.Role == "volume-000");
        Assert.Contains(mod.Members, m => m.Role == "volume-001");
        Assert.Null(mod.Problem);
    }

    [Fact]
    public void Volumes_without_dir_index_are_recorded_with_problem_but_do_not_block_others()
    {
        var okPath = Path.Combine(AddonsRoot, "ok.vpk");
        WriteVpk(okPath, ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"正常包\"\n}\n"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "orphan_000.vpk"), new byte[32]);

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Mods.Count);
        var orphan = result.Mods.Single(m => m.DisplayName.Contains("orphan"));
        Assert.NotNull(orphan.Problem);
        Assert.Contains("_dir.vpk", orphan.Problem);

        var ok = result.Mods.Single(m => m.DisplayName == "正常包");
        Assert.Null(ok.Problem);
    }

    [Fact]
    public void Workshop_ids_become_stable_keys_and_workshop_scope()
    {
        WriteVpk(
            Path.Combine(_installation.WorkshopAddonsRoot, "3254847741.vpk"),
            ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"工坊包\"\n}\n"));
        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"workshop\\3254847741.vpk\"\t\t\"0\"\n}\n");

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.Equal(ModSource.Workshop, mod.Source);
        Assert.Equal("3254847741", mod.WorkshopId);
        Assert.Equal("workshop:3254847741", mod.StableKey);
        Assert.False(mod.Enabled);
    }

    [Fact]
    public void Unlisted_packages_have_null_enabled_and_are_reported()
    {
        WriteVpk(Path.Combine(AddonsRoot, "unlisted.vpk"), ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"x\"}"));

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.Null(mod.Enabled);
        Assert.Contains(result.Diagnostics, d => d.Contains("未出现在 addonlist.txt"));
    }

    [Fact]
    public void Missing_addons_directory_is_normal_empty_state()
    {
        Directory.Delete(AddonsRoot, recursive: true);

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(result.Mods);
        Assert.Contains(result.Diagnostics, d => d.Contains("addons 目录不存在"));
    }

    [Fact]
    public void Corrupt_vpk_does_not_prevent_other_entries()
    {
        WriteVpk(Path.Combine(AddonsRoot, "good.vpk"), ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"好\"}"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "bad.vpk"), Encoding.UTF8.GetBytes("not a vpk"));

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Mods.Count);
        Assert.Equal(1, result.FailedCount);
        Assert.NotNull(result.Mods.Single(m => m.DisplayName == "bad").Problem);
    }

    [Fact]
    public void Preview_jpg_next_to_vpk_is_discovered()
    {
        var vpkPath = Path.Combine(AddonsRoot, "withpreview.vpk");
        WriteVpk(vpkPath, ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"带预览\"}"));
        File.WriteAllBytes(Path.ChangeExtension(vpkPath, ".jpg"), new byte[] { 0xFF, 0xD8, 0xFF });

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.NotNull(mod.PreviewImagePath);
        Assert.EndsWith(".jpg", mod.PreviewImagePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Single_file_vpk_named_like_a_volume_is_not_misclassified()
    {
        var vpkPath = Path.Combine(AddonsRoot, "aaa_001.vpk");
        WriteVpk(vpkPath, ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"看起来像分卷的单文件\"}"));
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"aaa_001.vpk\"\t\t\"1\"\n}\n");

        var result = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var mod = Assert.Single(result.Mods);
        Assert.Null(mod.Problem);
        Assert.Equal(ModPackageShape.SingleFile, mod.Shape);
        Assert.Equal("看起来像分卷的单文件", mod.DisplayName);
        Assert.True(mod.Enabled);
    }

    [Fact]
    public void Extension_in_split_stem_does_not_merge_the_index_with_an_unrelated_single_file()
    {
        WriteVpk(Path.Combine(AddonsRoot, "map.vpk"), ("a.txt", "single"));
        WriteVpk(Path.Combine(AddonsRoot, "map.vpk_dir.vpk"), ("b.txt", "index"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "map.vpk_000.vpk"), new byte[20]);

        var groups = new ModScanner().Discover(_installation);
        Assert.Equal(2, groups.Count);
        var single = Assert.Single(groups, g => g.SingleFile is not null);
        Assert.Equal("map.vpk", single.RelativeKey);
        Assert.Null(single.IndexFile);
        Assert.Empty(single.Volumes);
        var split = Assert.Single(groups, g => g.IndexFile is not null);
        Assert.Equal("map.vpk_dir.vpk", split.RelativeKey);
        Assert.Equal("map.vpk_000.vpk", Assert.Single(split.Volumes).File.Name);
    }

    [Fact]
    public void Uppercase_index_suffix_is_matched_case_insensitively_in_windows_libraries()
    {
        WriteVpk(Path.Combine(AddonsRoot, "战役_DIR.vpk"), ("a.txt", "index"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "战役_000.vpk"), new byte[20]);
        var split = Assert.Single(new ModScanner().Discover(_installation));
        Assert.NotNull(split.IndexFile);
        Assert.Equal("战役", split.BaseName);
        Assert.Single(split.Volumes);
        var result = new ModScanner().Scan(_installation, TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(result.Mods).Problem);
    }

    [Fact]
    public void Numbered_single_package_is_independent_of_unrelated_orphan_volumes()
    {
        WriteVpk(Path.Combine(AddonsRoot, "武器_001.vpk"), ("a.txt", "single"));
        File.WriteAllBytes(Path.Combine(AddonsRoot, "武器_002.vpk"), new byte[20]);
        var groups = new ModScanner().Discover(_installation);
        Assert.Equal(2, groups.Count);
        Assert.Equal("武器_001.vpk", Assert.Single(groups, g => g.SingleFile is not null).RelativeKey);
        Assert.Equal("武器_002.vpk", Assert.Single(groups, g => !g.HasIndex).RelativeKey);
    }

    [Theory]
    [InlineData("55000001_001.vpk")]
    [InlineData("55000001_dir.vpk")]
    public void A_sibling_does_not_assume_the_workshop_identity_of_another_package(string sibling)
    {
        var root = _installation.WorkshopAddonsRoot;
        WriteVpk(Path.Combine(root, "55000001.vpk"), ("a.txt", "release"));
        WriteVpk(Path.Combine(root, sibling), ("b.txt", "standalone"));
        var mods = new ModScanner().Scan(_installation, TestContext.Current.CancellationToken).Mods;
        Assert.Equal(2, mods.Select(m => m.StableKey).Distinct().Count());
        var canonical = Assert.Single(mods, m => m.StableKey == "workshop:55000001");
        Assert.Equal("55000001", canonical.WorkshopId);
        Assert.Equal(@"workshop\55000001.vpk", canonical.AddonListKey);
        var other = Assert.Single(mods, m => m != canonical);
        Assert.Equal(sibling.Contains("_dir", StringComparison.Ordinal) ? "55000001" : null, other.WorkshopId);
    }

    [Fact]
    public void Split_and_single_workshop_drafts_stay_bound_to_their_original_rows_as_siblings_come_and_go()
    {
        var root = _installation.WorkshopAddonsRoot;
        var scanner = new ModScanner();
        var split = Path.Combine(root, "123_dir.vpk");
        var single = Path.Combine(root, "123.vpk");
        WriteVpk(split, ("a.txt", "split"));
        File.WriteAllBytes(Path.Combine(root, "123_000.vpk"), new byte[20]);
        var first = Assert.Single(scanner.Discover(_installation));
        Assert.Equal("123", ModScanner.ResolveWorkshopId(first));

        WriteVpk(single, ("b.txt", "single"));
        var both = scanner.Discover(_installation);
        Assert.Equal(first.RelativeKey, Assert.Single(both, g => g.Key == first.Key).RelativeKey);
        Assert.Equal("workshop/123.vpk", Assert.Single(both, g => g.Key == "workshop:123").RelativeKey);
        Assert.All(both, g => Assert.Equal("123", ModScanner.ResolveWorkshopId(g)));

        File.Delete(split);
        var orphaned = scanner.Discover(_installation);
        Assert.DoesNotContain(orphaned, g => g.Key == first.Key);
        Assert.Equal("workshop/123.vpk", Assert.Single(orphaned, g => g.Key == "workshop:123").RelativeKey);
        File.Delete(single);
        WriteVpk(split, ("a.txt", "split"));
        Assert.Equal(first.Key, Assert.Single(scanner.Discover(_installation)).Key);
    }

    [Fact]
    public void Split_export_retains_legacy_workshop_key_for_order_and_winner_when_unambiguous()
    {
        var root = _installation.WorkshopAddonsRoot;
        WriteVpk(Path.Combine(root, "123_dir.vpk"), ("a.txt", "split"));
        File.WriteAllBytes(Path.Combine(root, "123_000.vpk"), new byte[20]);
        var split = Assert.Single(new ModScanner().Discover(_installation));
        var winner = new ModPackOverrideRule { WinnerKey = split.Key, ConflictPaths = ["a.txt"] };
        var (manifest, _, _) = new ModPackExporter().BuildManifest(_installation, "split",
            selectedStableKeys: new HashSet<string> { split.Key }, loadOrder: [split.Key], overrideRules: [winner]);
        Assert.Equal("workshop:123", Assert.Single(manifest.Items).Key);
        Assert.Equal("workshop:123", Assert.Single(manifest.LoadOrder!));
        Assert.Equal("workshop:123", Assert.Single(manifest.OverrideRules!).WinnerKey);
    }

    [Fact]
    public void Missing_referenced_archive_volume_marks_the_package_broken()
    {
        var dirPath = Path.Combine(AddonsRoot, "split_dir.vpk");
        using (var package = new Package())
        {
            package.SetFileName(dirPath);
            package.AddFile("test.bin", new byte[300_000], multiChunk: true);
            package.Write(dirPath, repack: false);
        }

        var complete = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);
        var ok = Assert.Single(complete.Mods);
        Assert.Null(ok.Problem);
        Assert.Equal(ModPackageShape.SplitVolume, ok.Shape);
        Assert.Equal(2, ok.Members.Count);

        File.Delete(Path.Combine(AddonsRoot, "split_000.vpk"));
        var broken = new ModScanner().Scan(_installation, cancellationToken: TestContext.Current.CancellationToken);
        var missing = Assert.Single(broken.Mods);
        Assert.NotNull(missing.Problem);
        Assert.Contains("缺少分卷", missing.Problem);
        Assert.Contains("split_000.vpk", missing.Problem);
    }
}
