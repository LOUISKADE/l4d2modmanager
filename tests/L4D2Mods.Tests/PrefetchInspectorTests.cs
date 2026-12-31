using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Prefetch;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class PrefetchInspectorTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public PrefetchInspectorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-prefetch-{Guid.NewGuid():N}");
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
            Directory.Delete(_root, recursive: true);
        }
    }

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
    public void Missing_item_reports_missing_without_claiming_download()
    {
        var state = new PrefetchInspector().Inspect(_installation, "123456789");

        Assert.Equal("missing", state.Status);
        Assert.Null(state.PrimaryPath);
        Assert.Contains(state.Notes, n => n.Contains("没有任何"));
    }

    [Fact]
    public void Present_item_reports_hash_entries_and_addonlist_state()
    {
        var vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "3442050033.vpk");
        WriteVpk(vpkPath, ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"示例\"}"));
        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"workshop\\3442050033.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false));

        var state = new PrefetchInspector().Inspect(_installation, "3442050033");

        Assert.Equal("present", state.Status);
        Assert.Equal("SingleFile", state.PackageShape);
        Assert.Equal(64, state.Sha256!.Length);
        Assert.Equal(1, state.VpkEntryCount);
        Assert.True(state.Enabled);
        Assert.Equal(@"workshop\3442050033.vpk", state.AddonListKey);
        Assert.Single(state.Members);
    }

    [Fact]
    public void Corrupt_item_is_reported_as_corrupt_not_present()
    {
        var vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "2751142098.vpk");
        File.WriteAllBytes(vpkPath, Encoding.UTF8.GetBytes("为什么要有大小才能上传"));

        var state = new PrefetchInspector().Inspect(_installation, "2751142098");

        Assert.Equal("corrupt", state.Status);
        Assert.NotNull(state.VpkError);
        Assert.Contains(state.Notes, n => n.Contains("VPK 读取失败"));
    }

    [Fact]
    public void Split_volume_members_are_aggregated_and_dir_used_as_primary()
    {
        WriteVpk(
            Path.Combine(_installation.WorkshopAddonsRoot, "555000111_dir.vpk"),
            ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"多卷\"}"));
        File.WriteAllBytes(Path.Combine(_installation.WorkshopAddonsRoot, "555000111_000.vpk"), new byte[128]);
        File.WriteAllBytes(Path.Combine(_installation.WorkshopAddonsRoot, "555000111_001.vpk"), new byte[128]);

        var state = new PrefetchInspector().Inspect(_installation, "555000111");

        Assert.Equal("present", state.Status);
        Assert.Equal("SplitVolume", state.PackageShape);
        Assert.Equal(3, state.Members.Count);
        Assert.EndsWith("_dir.vpk", state.PrimaryPath);
        Assert.Equal(128 + 128 + new FileInfo(state.PrimaryPath!).Length, state.Bytes);
    }

    [Fact]
    public void Missing_referenced_volume_is_corrupt_until_the_volume_returns()
    {
        var root = _installation.WorkshopAddonsRoot;
        var volume = Path.Combine(root, "555001_000.vpk");
        SplitVpkFixture.Write(Path.Combine(root, "555001_dir.vpk"));
        var inspector = new PrefetchInspector();
        Assert.Equal("present", inspector.Inspect(_installation, "555001").Status);

        File.Move(volume, volume + ".saved");
        File.WriteAllBytes(Path.Combine(root, "555001_002.vpk"), new byte[128]);
        var broken = inspector.Inspect(_installation, "555001");
        Assert.Equal("corrupt", broken.Status);
        Assert.Contains("555001_000.vpk", broken.VpkError);
        Assert.Contains(broken.VpkError, broken.Notes);
        File.Move(volume + ".saved", volume);
        Assert.Equal("present", inspector.Inspect(_installation, "555001").Status);
    }

    [Fact]
    public void Standalone_numeric_sibling_without_index_is_not_a_workshop_volume()
    {
        var root = _installation.WorkshopAddonsRoot;
        WriteVpk(Path.Combine(root, "555001_001.vpk"), ("b.txt", "independent"));
        var inspector = new PrefetchInspector();
        Assert.Equal("missing", inspector.Inspect(_installation, "555001").Status);
        WriteVpk(Path.Combine(root, "555001.vpk"), ("a.txt", "primary"));
        var state = inspector.Inspect(_installation, "555001");
        Assert.Equal("present", state.Status);
        Assert.Equal("555001.vpk", Assert.Single(state.Members));
    }

    [Fact]
    public void Volumes_without_dir_index_are_corrupt()
    {
        File.WriteAllBytes(Path.Combine(_installation.WorkshopAddonsRoot, "666000222_000.vpk"), new byte[64]);

        var state = new PrefetchInspector().Inspect(_installation, "666000222");

        Assert.Equal("corrupt", state.Status);
        Assert.Contains(state.Notes, n => n.Contains("_dir.vpk"));
    }

    [Fact]
    public void Non_numeric_id_is_rejected_instead_of_globbing()
    {
        var state = new PrefetchInspector().Inspect(_installation, "abc; rm -rf");

        Assert.Equal("missing", state.Status);
        Assert.Contains(state.Notes, n => n.Contains("十进制"));
    }

    [Fact]
    public void Item_absent_from_addonlist_is_flagged()
    {
        WriteVpk(
            Path.Combine(_installation.WorkshopAddonsRoot, "777000333.vpk"),
            ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"x\"}"));

        var state = new PrefetchInspector().Inspect(_installation, "777000333");

        Assert.Equal("present", state.Status);
        Assert.Null(state.Enabled);
        Assert.Contains(state.Notes, n => n.Contains("addonlist.txt 中没有"));
    }
}
