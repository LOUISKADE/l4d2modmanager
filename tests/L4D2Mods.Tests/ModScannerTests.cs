using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Configuration;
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
