using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Indexing;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// T04 / A03 的核心验收：增量索引必须做到
/// 「没变的包零解析、改一个只解析一个、只改开关连解析都不做、删掉的条目从库里清掉」。
/// </summary>
public sealed class IncrementalIndexerTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _dbPath;

    public IncrementalIndexerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-inc-{Guid.NewGuid():N}");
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

        _dbPath = Path.Combine(_root, "catalog.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string AddonsRoot => Path.Combine(_installation.GameDataRoot, "addons");

    private static void WriteVpk(string path, string title)
    {
        using var package = new Package();
        package.AddFile("addoninfo.txt", Encoding.UTF8.GetBytes($"\"AddonInfo\"{{\"addonTitle\"\"{title}\"}}"), multiChunk: false);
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

    private IncrementalScanResult Run(IndexStore store) =>
        new IncrementalIndexer(store).Index(_installation);

    [Fact]
    public void First_run_parses_everything_second_run_parses_nothing()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), "A");
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), "B");
        WriteVpk(Path.Combine(_installation.WorkshopAddonsRoot, "300000001.vpk"), "C");

        using var store = new IndexStore(_dbPath);
        store.Initialize();

        var first = Run(store);
        Assert.Equal(3, first.Inspected);
        Assert.Equal(3, first.Added);
        Assert.Equal(0, first.Reused);

        var second = Run(store);
        Assert.Equal(0, second.Inspected);
        Assert.Equal(3, second.Reused);
        Assert.Equal(0, second.Added);
        Assert.Equal(0, second.Updated);
    }

    [Fact]
    public void Changing_one_package_reparses_only_that_one()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), "A");
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), "B");
        WriteVpk(Path.Combine(_installation.WorkshopAddonsRoot, "300000002.vpk"), "C");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Run(store);

        // 只改 b.vpk：内容与修改时间都变
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), "B2");
        File.SetLastWriteTimeUtc(
            Path.Combine(AddonsRoot, "b.vpk"),
            DateTime.UtcNow.AddMinutes(1));

        var result = Run(store);

        Assert.Equal(1, result.Inspected);
        Assert.Equal(1, result.Updated);
        Assert.Equal(2, result.Reused);

        var mods = store.Query(store.EnsureInstallation(_installation));
        Assert.Contains(mods, m => m.DisplayName == "B2");
        Assert.Contains(mods, m => m.DisplayName == "A");
    }

    [Fact]
    public void Toggling_in_addonlist_updates_flag_without_reparsing()
    {
        WriteVpk(Path.Combine(AddonsRoot, "toggled.vpk"), "Toggled");
        WriteAddonList(("toggled.vpk", "1"));

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Run(store);

        var mods = store.Query(store.EnsureInstallation(_installation));
        Assert.True(Assert.Single(mods).Enabled);

        // 只翻转开关，文件本身一个字都没动
        WriteAddonList(("toggled.vpk", "0"));

        var result = Run(store);

        Assert.Equal(0, result.Inspected);
        Assert.Equal(1, result.Reused);
        Assert.Contains(result.Diagnostics, d => d.Contains("只更新了启停状态") || d.Contains("启停"));

        var after = store.Query(store.EnsureInstallation(_installation));
        Assert.False(Assert.Single(after).Enabled);
    }

    [Fact]
    public void Unavailable_workshop_retains_renamed_mods_but_allows_confirmed_local_removals()
    {
        var workshop = _installation.WorkshopAddonsRoot;
        WriteVpk(Path.Combine(workshop, "已改名.vpk"), "Workshop");
        WriteVpk(Path.Combine(workshop, "76543210.vpk"), "Numeric");
        var local = Path.Combine(AddonsRoot, "drop.vpk");
        WriteVpk(local, "Local");
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Assert.Equal(3, Run(store).Added);
        var id = store.EnsureInstallation(_installation);

        Directory.Move(workshop, Path.Combine(_root, "暂时断开"));
        File.Delete(local);
        Assert.Equal(1, Run(store).Removed);
        var kept = store.Query(id);
        Assert.Equal(2, kept.Count);
        Assert.All(kept, m => Assert.Equal(ModSource.Workshop, m.Source));

        Directory.CreateDirectory(workshop);
        Assert.Equal(2, Run(store).Removed);
        Assert.Empty(store.Query(id));
    }

    [Fact]
    public void Deleted_package_is_removed_from_index()
    {
        WriteVpk(Path.Combine(AddonsRoot, "keep.vpk"), "Keep");
        WriteVpk(Path.Combine(AddonsRoot, "drop.vpk"), "Drop");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Run(store);

        File.Delete(Path.Combine(AddonsRoot, "drop.vpk"));
        var result = Run(store);

        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.Total);

        var mods = store.Query(store.EnsureInstallation(_installation));
        Assert.Equal("Keep", Assert.Single(mods).DisplayName);
    }

    [Fact]
    public void Broken_package_is_indexed_once_then_reused()
    {
        File.WriteAllBytes(Path.Combine(AddonsRoot, "broken.vpk"), Encoding.UTF8.GetBytes("not a vpk"));
        WriteVpk(Path.Combine(AddonsRoot, "good.vpk"), "Good");

        using var store = new IndexStore(_dbPath);
        store.Initialize();

        var first = Run(store);
        Assert.Equal(2, first.Inspected);

        var second = Run(store);
        Assert.Equal(0, second.Inspected);
        Assert.Equal(2, second.Reused);

        var summary = store.Summarize(store.EnsureInstallation(_installation));
        Assert.Equal(1, summary.Broken);
        Assert.Equal(2, summary.Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preview_files_refresh_on_reuse_without_changing_the_package(bool verifyDigests)
    {
        var vpk = Path.Combine(AddonsRoot, "sample.vpk");
        var png = Path.ChangeExtension(vpk, ".png");
        var jpg = Path.ChangeExtension(vpk, ".jpg");
        WriteVpk(vpk, "Sample");
        WriteAddonList(("sample.vpk", "1"));
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Run(store);
        var id = store.EnsureInstallation(_installation);
        var original = Assert.Single(store.Query(id));
        Assert.Null(original.PreviewPath);

        void Check(string? expected)
        {
            var result = new IncrementalIndexer(store).Index(_installation, verifyDigests, TestContext.Current.CancellationToken);
            Assert.Equal(0, result.Inspected);
            Assert.Equal(1, result.Reused);
            Assert.Equal(verifyDigests ? 1 : 0, result.DigestVerified);
            var row = Assert.Single(store.Query(id));
            Assert.Equal(expected, row.PreviewPath);
            Assert.Equal(original.DirectoryDigest, row.DirectoryDigest);
            Assert.True(row.Enabled);
        }

        File.WriteAllBytes(png, [1]);
        Check(png);
        File.Delete(_installation.AddonListPath);
        File.WriteAllBytes(jpg, [2]);
        Check(jpg);
        File.Delete(jpg);
        Check(png);
        File.Delete(png);
        Check(null);
    }

    [Fact]
    public void Fingerprint_ignores_content_but_tracks_size_and_mtime()
    {
        var path = Path.Combine(AddonsRoot, "fp.vpk");
        WriteVpk(path, "FP");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Run(store);

        // 只改修改时间，大小不变 → 仍视为变化（保守做法：可能作者重写同尺寸内容）
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(1, Run(store).Inspected);
        Assert.Equal(0, Run(store).Inspected);
    }

    [Fact]
    public void Split_volume_change_reparses_group_once()
    {
        var dirPath = Path.Combine(AddonsRoot, "vol_dir.vpk");
        WriteVpk(dirPath, "Vol");
        File.WriteAllBytes(Path.Combine(AddonsRoot, "vol_000.vpk"), new byte[64]);

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        Assert.Equal(1, Run(store).Inspected);

        // 只有分卷变了，逻辑包应整体重解析一次（且只一次）
        File.WriteAllBytes(Path.Combine(AddonsRoot, "vol_000.vpk"), new byte[128]);
        var result = Run(store);

        Assert.Equal(1, result.Inspected);
        Assert.Equal(1, result.Total);
    }
}
