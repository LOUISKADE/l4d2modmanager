using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 外部审查第二轮提出的「半写 addonlist 不能把整库开关改错」。
/// 场景：游戏正在写 addonlist.txt、文件被锁、解析异常、或文件突然变空。
/// 这些情况下必须保留库中已有的启停状态，而不是把 enabled 冲成 null。
/// </summary>
public sealed class AddonListResilienceTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _dbPath;

    public AddonListResilienceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-res-{Guid.NewGuid():N}");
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

    private void WriteAddonList(string content) =>
        File.WriteAllText(_installation.AddonListPath, content, new UTF8Encoding(false));

    [Fact]
    public void Empty_addonlist_does_not_wipe_known_enabled_state()
    {
        WriteVpk(Path.Combine(AddonsRoot, "keepon.vpk"), "KeepOn");
        WriteAddonList("\"AddonList\"\n{\n\t\"keepon.vpk\"\t\t\"1\"\n}\n");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);

        Assert.True(indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken).Inspected == 1);
        Assert.True(Assert.Single(store.Query(installId)).Enabled);

        // 游戏正在写：文件瞬间变空（半写）
        WriteAddonList(string.Empty);
        File.SetLastWriteTimeUtc(_installation.AddonListPath, DateTime.UtcNow.AddSeconds(10));

        var result = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        // 不解析、不覆盖，并明确报告本轮不可信
        Assert.Equal(0, result.Inspected);
        Assert.Contains(result.Diagnostics, d => d.Contains("本轮不可信"));
        Assert.True(Assert.Single(store.Query(installId)).Enabled, "半写不应把启用状态改成未知/关闭");

        // 文件恢复完整后，又能正常识别
        WriteAddonList("\"AddonList\"\n{\n\t\"keepon.vpk\"\t\t\"0\"\n}\n");
        File.SetLastWriteTimeUtc(_installation.AddonListPath, DateTime.UtcNow.AddSeconds(20));

        indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(store.Query(installId)).Enabled);
    }

    [Fact]
    public void Missing_addonlist_does_not_wipe_known_enabled_state()
    {
        WriteVpk(Path.Combine(AddonsRoot, "alpha.vpk"), "Alpha");
        WriteAddonList("\"AddonList\"\n{\n\t\"alpha.vpk\"\t\t\"1\"\n}\n");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);
        indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        File.Delete(_installation.AddonListPath);

        var result = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Inspected);
        Assert.Contains(result.Diagnostics, d => d.Contains("本轮不可信"));
        Assert.True(Assert.Single(store.Query(installId)).Enabled);
    }

    [Fact]
    public void Corrupt_new_package_still_gets_indexed_while_addonlist_is_untrusted()
    {
        WriteAddonList("\"AddonList\"\n{\n\t\"broken2.vpk\"\t\t\"1\"\n}\n");
        File.WriteAllBytes(Path.Combine(AddonsRoot, "broken2.vpk"), Encoding.UTF8.GetBytes("junk"));

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);

        // 先正常建库
        indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, store.Summarize(installId).Broken);

        // 再让 addonlist 变空，同时新增一个包：新包仍要入库，只是不开写 enabled
        WriteAddonList(string.Empty);
        WriteVpk(Path.Combine(AddonsRoot, "fresh.vpk"), "Fresh");

        var result = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Inspected);
        Assert.Equal(1, result.ParseSucceeded);
        Assert.Equal(2, store.Summarize(installId).Total);
    }

    [Fact]
    public void Truncated_line_does_not_wipe_existing_enabled_state_of_other_mods()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), "A");
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), "B");
        WriteAddonList("\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n\t\"b.vpk\"\t\t\"1\"\n}\n");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);
        indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        // a 行仍完整可解析，b 行缺右引号（半写/截断）。
        WriteAddonList("\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n\t\"b.vpk\"\t\t\"1\n}\n");
        File.SetLastWriteTimeUtc(_installation.AddonListPath, DateTime.UtcNow.AddSeconds(10));

        var result = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(result.Diagnostics, d => d.Contains("本轮不可信"));
        var rows = store.Query(installId).ToDictionary(m => m.StableKey);
        Assert.Equal(2, rows.Count);
        Assert.All(rows.Values, m => Assert.True(m.Enabled == true));
    }

    [Fact]
    public void Transient_missing_workshop_root_does_not_remove_indexed_rows()
    {
        WriteVpk(Path.Combine(AddonsRoot, "local.vpk"), "Local");
        WriteVpk(Path.Combine(_installation.WorkshopAddonsRoot, "999.vpk"), "Workshop");
        WriteAddonList("\"AddonList\"\n{\n\t\"local.vpk\"\t\t\"1\"\n\t\"workshop\\999.vpk\"\t\t\"1\"\n}\n");

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);
        indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, store.Summarize(installId).Total);

        var moved = _installation.WorkshopAddonsRoot + "-offline";
        Directory.Move(_installation.WorkshopAddonsRoot, moved);
        var offline = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, offline.Removed);
        Assert.Equal(2, store.Summarize(installId).Total);
        Assert.Contains(offline.Diagnostics, d => d.Contains("跳过删除") || d.Contains("不完整"));

        Directory.Move(moved, _installation.WorkshopAddonsRoot);
        File.Delete(Path.Combine(_installation.WorkshopAddonsRoot, "999.vpk"));
        var afterRealDelete = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, afterRealDelete.Removed);
        Assert.Equal(1, store.Summarize(installId).Total);
    }
}
