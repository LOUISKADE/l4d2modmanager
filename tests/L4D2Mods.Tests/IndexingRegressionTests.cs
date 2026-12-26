using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Indexing;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 外部审查提出的四条针对性回归（见 docs/review-round1.md 的 E.2）：
/// 1. 同大小同 mtime 换版 —— 元数据会漏判，目录复核能补上；
/// 2. 下载暂停后续写 —— 元数据变化必须被识别为更新；
/// 3. 坏包修复后恢复索引 —— 不因为曾经坏过就永久跳过；
/// 4. 迟到的旧扫描不能覆盖更新的结果 —— epoch 条件生效。
/// </summary>
public sealed class IndexingRegressionTests : IDisposable
{
    /// <summary>两个版本文本的**字节长度必须相同**，否则 VPK 大小不同，测试就退化成普通检测。</summary>
    private const string PayloadA = "\"AddonInfo\"{\"addonTitle\"\"AAAAA\"}";
    private const string PayloadB = "\"AddonInfo\"{\"addonTitle\"\"BBBBB\"}";

    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _dbPath;

    public IndexingRegressionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-reg-{Guid.NewGuid():N}");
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

    private static void WriteVpk(string path, string payload)
    {
        using var package = new Package();
        package.AddFile("addoninfo.txt", Encoding.UTF8.GetBytes(payload), multiChunk: false);
        package.Write(path, repack: false);
    }

    private static void WriteBytes(string path, byte[] bytes) => File.WriteAllBytes(path, bytes);

    [Fact]
    public void Equal_length_payloads_produce_equal_file_sizes()
    {
        // 前提校验：如果这条不成立，下面的漏判测试就没有意义
        Assert.Equal(PayloadA.Length, PayloadB.Length);

        var a = Path.Combine(_root, "a.vpk");
        var b = Path.Combine(_root, "b.vpk");
        WriteVpk(a, PayloadA);
        WriteVpk(b, PayloadB);

        Assert.Equal(new FileInfo(a).Length, new FileInfo(b).Length);
    }

    [Fact]
    public void Same_size_same_mtime_swap_is_missed_by_metadata_but_caught_by_digest_verify()
    {
        var target = Path.Combine(AddonsRoot, "swap.vpk");
        var staged = Path.Combine(_root, "staged.vpk");

        WriteVpk(target, PayloadA);
        var originalMtime = File.GetLastWriteTimeUtc(target);
        var originalSize = new FileInfo(target).Length;

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);

        var first = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, first.Inspected);

        // 用等长的另一个版本覆盖，并把 mtime 改回原值
        WriteVpk(staged, PayloadB);
        write_over(target, staged);
        File.SetLastWriteTimeUtc(target, originalMtime);

        Assert.Equal(originalSize, new FileInfo(target).Length);
        Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(target));

        // ① 只看元数据：正确漏判。这是已知边界，必须诚实记录，而不是假装没问题。
        var withoutVerify = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, withoutVerify.Inspected);
        Assert.Equal(1, withoutVerify.Reused);

        var stale = store.Query(store.EnsureInstallation(_installation));
        Assert.Equal("AAAAA", ExtractTitle(Assert.Single(stale).DisplayName));

        // ② 加目录复核：抓到，并重写索引
        var withVerify = indexer.Index(_installation, verifyDigests: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, withVerify.DigestVerified);
        Assert.Equal(1, withVerify.DigestMismatched);
        Assert.Equal(1, withVerify.Inspected);

        var refreshed = store.Query(store.EnsureInstallation(_installation));
        Assert.Equal("BBBBB", ExtractTitle(Assert.Single(refreshed).DisplayName));

        static void write_over(string dst, string src) => File.Copy(src, dst, overwrite: true);
    }

    private static string ExtractTitle(string? addonTitleOrName)
    {
        // DisplayName 来自 addoninfo 的 addonTitle
        return addonTitleOrName ?? string.Empty;
    }

    [Fact]
    public void Resume_after_pause_append_is_detected_as_update()
    {
        var target = Path.Combine(AddonsRoot, "growing.vpk");
        WriteVpk(target, PayloadA);

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        Assert.Equal(1, indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken).Inspected);

        // 模拟「下载暂停后又续写」：追加 512 字节并更新 mtime
        using (var fs = new FileStream(target, FileMode.Append, FileAccess.Write))
        {
            fs.Write(new byte[512]);
        }

        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddSeconds(5));

        var resumed = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, resumed.Inspected);
        Assert.Equal(1, resumed.Updated);
    }

    [Fact]
    public void Broken_package_recovers_after_repair()
    {
        var target = Path.Combine(AddonsRoot, "repair.vpk");
        WriteBytes(target, Encoding.UTF8.GetBytes("not a vpk"));

        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var indexer = new IncrementalIndexer(store);
        var installId = store.EnsureInstallation(_installation);

        var broken = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, broken.Inspected);
        Assert.Equal(0, broken.ParseSucceeded);
        Assert.Equal(1, broken.ParseFailed);
        Assert.Equal(1, store.Summarize(installId).Broken);

        // 修复：换成合法 VPK
        WriteVpk(target, PayloadA);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddSeconds(60));

        var repaired = indexer.Index(_installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, repaired.Inspected);
        Assert.Equal(1, repaired.ParseSucceeded);
        Assert.Equal(0, repaired.ParseFailed);
        Assert.Equal(0, store.Summarize(installId).Broken);
    }

    [Fact]
    public void Stale_write_with_older_epoch_is_rejected()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(_installation);

        var newer = MakeMod("workshop:900", "新结果", true);
        var older = MakeMod("workshop:900", "旧结果", false);

        var epochNew = IncrementalIndexer.NextEpoch();
        var epochOld = epochNew - 1000;

        var idNew = store.Upsert(installId, newer, "fp-new", epochNew);
        Assert.True(idNew > 0);

        // 迟到的旧任务想覆盖：必须被拒
        var idOld = store.Upsert(installId, older, "fp-old", epochOld);
        Assert.Equal(-1, idOld);

        var mod = Assert.Single(store.Query(installId));
        Assert.Equal("新结果", mod.DisplayName);
        Assert.True(mod.Enabled);
        Assert.Equal("fp-new", mod.StatFingerprint);
        Assert.Equal(epochNew, mod.Epoch);
    }

    [Fact]
    public void Equal_or_newer_epoch_still_writes()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(_installation);

        var epoch1 = IncrementalIndexer.NextEpoch();
        store.Upsert(installId, MakeMod("workshop:901", "第一版", true), "fp-1", epoch1);

        var epoch2 = IncrementalIndexer.NextEpoch();
        Assert.True(epoch2 > epoch1);

        store.Upsert(installId, MakeMod("workshop:901", "第二版", false), "fp-2", epoch2);

        var mod = Assert.Single(store.Query(installId));
        Assert.Equal("第二版", mod.DisplayName);
        Assert.False(mod.Enabled);
    }

    [Fact]
    public void NextEpoch_is_monotonic()
    {
        var values = Enumerable.Range(0, 200).Select(_ => IncrementalIndexer.NextEpoch()).ToArray();

        for (var i = 1; i < values.Length; i++)
        {
            Assert.True(values[i] > values[i - 1], $"epoch 非单调: {values[i - 1]} → {values[i]}");
        }
    }

    // ── 外部审查第二轮补的三条（docs/review-round2.md） ──────────────────────

    [Fact]
    public void Same_epoch_rewrite_is_rejected()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(_installation);

        var epoch = store.AllocateEpoch();
        Assert.True(store.Upsert(installId, MakeMod("workshop:70", "第一次", true), "fp-a", epoch) > 0);

        // 同代不同内容：严格 > 不接受，避免「同代互踩」
        Assert.Equal(-1, store.Upsert(installId, MakeMod("workshop:70", "第二次", false), "fp-b", epoch));

        var mod = Assert.Single(store.Query(installId));
        Assert.Equal("第一次", mod.DisplayName);
        Assert.True(mod.Enabled);
    }

    [Fact]
    public void Epoch_survives_store_restart()
    {
        long first;
        using (var s1 = new IndexStore(_dbPath))
        {
            s1.Initialize();
            first = s1.AllocateEpoch();
        }

        long second;
        using (var s2 = new IndexStore(_dbPath))
        {
            s2.Initialize();
            second = s2.AllocateEpoch();
        }

        // 代数存在库里而不是内存里，所以「新进程从 1 开始」这个坑不会出现
        Assert.True(second > first, $"重启后代数必须继续增长：{first} → {second}");
    }

    [Fact]
    public void Deleted_entry_cannot_be_resurrected_by_stale_write()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(_installation);

        var e1 = store.AllocateEpoch();
        store.Upsert(installId, MakeMod("workshop:71", "将被删", true), "fp-1", e1);
        Assert.Single(store.Query(installId));

        var e2 = store.AllocateEpoch();
        store.Remove(installId, new[] { "workshop:71" }, e2);
        Assert.Empty(store.Query(installId));

        // 迟到的旧任务想把它插回来：墓碑拦住
        Assert.Equal(-1, store.Upsert(installId, MakeMod("workshop:71", "不该出现", true), "fp-old", e1));
        Assert.Empty(store.Query(installId));

        // 新一轮扫描真的又看到这个包（代数更新）：必须允许重新入库，
        // 墓碑不能变成永久封杀。
        var e3 = store.AllocateEpoch();
        Assert.True(store.Upsert(installId, MakeMod("workshop:71", "合法回归", true), "fp-new", e3) > 0);
        var restored = Assert.Single(store.Query(installId));
        Assert.Equal("合法回归", restored.DisplayName);
    }

    private static ModEntry MakeMod(string key, string name, bool? enabled) => new()
    {
        StableKey = key,
        Source = ModSource.Workshop,
        WorkshopId = key.Split(':')[^1],
        DisplayName = name,
        AddonListKey = "workshop\\" + key.Split(':')[^1] + ".vpk",
        Shape = ModPackageShape.SingleFile,
        Enabled = enabled,
        Members = Array.Empty<ModMember>(),
        Vpk = new VpkSummary { EntryCount = 1, DirectoryDigest = "DIGEST" },
    };
}
