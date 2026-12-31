using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using L4D2Mods.Core.Collections;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// Batch C（C1 脱敏阶段诊断 + C2 单次 VPK 解析/缓存预算/并行度一致性 + C3 集合同步与冲突纯计算）回归测试。
/// </summary>
public sealed class BatchCPerformanceAndCachingTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public BatchCPerformanceAndCachingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batchc-{Guid.NewGuid():N}");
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
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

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

    private sealed class CountingSnapshotVpkReader : IVpkSnapshotReader
    {
        private readonly ValvePakVpkReader _inner = new();
        private readonly Dictionary<string, int> _opensByFile = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();
        private readonly Action<string>? _onDuringRead;

        public CountingSnapshotVpkReader(Action<string>? onDuringRead = null)
        {
            _onDuringRead = onDuringRead;
        }

        public int TotalOpens
        {
            get { lock (_gate) return _opensByFile.Values.Sum(); }
        }

        public int OpensFor(string path)
        {
            var key = Path.GetFullPath(path);
            lock (_gate) return _opensByFile.GetValueOrDefault(key);
        }

        private void Record(string path)
        {
            var key = Path.GetFullPath(path);
            lock (_gate)
            {
                _opensByFile[key] = _opensByFile.GetValueOrDefault(key) + 1;
            }
        }

        public VpkSummary Read(string vpkPath, CancellationToken cancellationToken = default)
        {
            Record(vpkPath);
            _onDuringRead?.Invoke(vpkPath);
            return _inner.Read(vpkPath, cancellationToken);
        }

        public VpkDirectorySnapshot ReadWithEntries(string vpkPath, CancellationToken cancellationToken = default)
        {
            Record(vpkPath);
            var snap = _inner.ReadWithEntries(vpkPath, cancellationToken);
            if (_onDuringRead is not null)
            {
                _onDuringRead(vpkPath);
            }

            return snap;
        }

        public IReadOnlyList<string> ListEntries(string vpkPath, CancellationToken cancellationToken = default)
        {
            Record(vpkPath);
            return _inner.ListEntries(vpkPath, cancellationToken);
        }

        public IReadOnlyList<VpkEntryRef> ListEntryDetails(string vpkPath, CancellationToken cancellationToken = default)
        {
            Record(vpkPath);
            return _inner.ListEntryDetails(vpkPath, cancellationToken);
        }
    }

    [Fact]
    public void Scan_session_opens_each_vpk_once_including_corrupt_pack_and_matches_uncached_outputs()
    {
        var ct = TestContext.Current.CancellationToken;
        var vpkA = Path.Combine(_installation.WorkshopAddonsRoot, "101.vpk");
        var vpkB = Path.Combine(_installation.WorkshopAddonsRoot, "102.vpk");
        var vpkMap = Path.Combine(_installation.AddonsRoot, "campaign.vpk");
        var vpkBad = Path.Combine(_installation.WorkshopAddonsRoot, "999.vpk");
        var bareVol = Path.Combine(_installation.AddonsRoot, "orphan_000.vpk");

        WriteVpk(vpkA, ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"Skin A\"}"), ("materials/shared.vmt", "A-content"), ("models/weapons/ak47.mdl", "mdl-A"));
        WriteVpk(vpkB, ("addoninfo.txt", "\"AddonInfo\"{\"addonTitle\"\"Skin B\"}"), ("materials/shared.vmt", "B-different"), ("sound/weapons/ak47_fire.wav", "wav-B"));
        WriteVpk(vpkMap, ("maps/demo_01.bsp", "bsp-data"), ("missions/demo.txt", "mission-data"));
        File.WriteAllBytes(vpkBad, Encoding.UTF8.GetBytes("NOT-A-VALID-VPK"));
        File.WriteAllBytes(bareVol, Encoding.UTF8.GetBytes("BARE-ARCHIVE-NO-MAGIC"));

        WriteAddonList(
            ("workshop\\101.vpk", "1"),
            ("workshop\\102.vpk", "1"),
            ("campaign.vpk", "1"),
            ("workshop\\999.vpk", "1"),
            ("orphan_000.vpk", "1"));

        var dbPath = Path.Combine(_root, "catalog.db");
        using var store = new IndexStore(dbPath);
        store.Initialize();

        // 首次建立索引，随后再执行一次 verifyDigests=true 完整刷新，证明单轮仅开每个有索引包 1 次（含坏包 3×→1×）
        var warmupIndexer = new IncrementalIndexer(store);
        warmupIndexer.Index(_installation, verifyDigests: true, ct);

        var counting = new CountingSnapshotVpkReader();
        using var session = CachingVpkReader.CreateScanSession(counting);
        var scanner = new ModScanner(session);
        var discovery = scanner.DiscoverDetailed(_installation);
        var addonList = new AddonListReader().Read(_installation.AddonListPath);

        var indexer = new IncrementalIndexer(store, scanner);
        var idxResult = indexer.Index(_installation, verifyDigests: true, discovery, addonList, maxDegreeOfParallelism: 1, ct);
        var installId = store.TryFindInstallationId(_installation)!.Value;
        var cachedMods = store.Query(installId);

        var effects = new Dictionary<string, ModEffectAnalysis>(StringComparer.Ordinal);
        foreach (var mod in cachedMods)
        {
            if (string.IsNullOrWhiteSpace(mod.PrimaryPath) || !File.Exists(mod.PrimaryPath) || mod.Problem is not null) continue;
            var entries = session.ListEntryDetails(mod.PrimaryPath, ct).Select(e => e.Path);
            effects[mod.StableKey] = ModEffectAnalyzer.Analyze(entries);
        }

        var scopes = new LobbyClassifier(session).Classify(_installation, includeDisabled: true, titleByKey: null, discovery, addonList, ct);
        var conflicts = new ConflictAnalyzer(scanner, session).Analyze(_installation, enabledOverrides: null, titleByKey: null, discovery, addonList, ct);

        // 核心断言：每个有索引的包（3 健康 + 1 坏包）在本轮完整链路仅物理打开 1 次！裸分卷 0 次！
        Assert.Equal(1, counting.OpensFor(vpkA));
        Assert.Equal(1, counting.OpensFor(vpkB));
        Assert.Equal(1, counting.OpensFor(vpkMap));
        Assert.Equal(1, counting.OpensFor(vpkBad));
        Assert.Equal(0, counting.OpensFor(bareVol));
        Assert.Equal(4, counting.TotalOpens);

        var metrics = session.GetMetrics();
        Assert.Equal(4, metrics.PhysicalOpens);
        Assert.True(metrics.DetailHits >= 7);
        Assert.Equal(2, metrics.FailureShortCircuits); // Lobby + Conflict 两次均短路，未重复打开坏包

        // 与无缓存基线对比输出完全一致
        var baselineConflicts = new ConflictAnalyzer().Analyze(_installation, ct);
        Assert.Equal(baselineConflicts.DifferingCount, conflicts.DifferingCount);
        Assert.Equal(baselineConflicts.EnabledMods, conflicts.EnabledMods);
        Assert.Equal(baselineConflicts.AnalyzedMods, conflicts.AnalyzedMods);
        Assert.Equal(baselineConflicts.SkippedMods, conflicts.SkippedMods);

        var baselineScopes = new LobbyClassifier().Classify(_installation, includeDisabled: true, titleByKey: null, ct);
        Assert.Equal(baselineScopes.AllCount, scopes.AllCount);
        Assert.Equal(baselineScopes.PersonalCount, scopes.PersonalCount);
        Assert.Equal(baselineScopes.ReviewCount, scopes.ReviewCount);
        Assert.Equal(3, effects.Count);
        Assert.Equal(5, idxResult.DigestVerified + idxResult.Inspected);
    }

    [Fact]
    public void Same_size_same_mtime_directory_change_and_unstable_read_and_memory_budget_are_strictly_honored()
    {
        var ct = TestContext.Current.CancellationToken;
        var vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "555.vpk");
        var fixedMtime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        WriteVpk(vpkPath, ("materials/aa.vmt", "11111111"));
        File.SetLastWriteTimeUtc(vpkPath, fixedMtime);
        var originalLen = new FileInfo(vpkPath).Length;
        WriteAddonList(("workshop\\555.vpk", "1"));

        var dbPath = Path.Combine(_root, "digest.db");
        using var store = new IndexStore(dbPath);
        store.Initialize();

        // 轮次 1：建立基线摘要
        using (var s1 = CachingVpkReader.CreateScanSession())
        {
            var r1 = new IncrementalIndexer(store, new ModScanner(s1)).Index(_installation, verifyDigests: true, ct);
            Assert.Equal(1, r1.Added);
        }

        // 构造同大小、同 mtime 但目录内容不同的新包（同长度路径与同长度内容 → VPK 文件字节长度与 mtime 完全一致！）
        WriteVpk(vpkPath, ("materials/bb.vmt", "22222222"));
        File.SetLastWriteTimeUtc(vpkPath, fixedMtime);
        Assert.Equal(originalLen, new FileInfo(vpkPath).Length);

        // 轮次 2：新会话 + verifyDigests: true 必须检出目录摘要不一致！
        using (var s2 = CachingVpkReader.CreateScanSession())
        {
            var r2 = new IncrementalIndexer(store, new ModScanner(s2)).Index(_installation, verifyDigests: true, ct);
            Assert.Equal(1, r2.DigestMismatched);
            Assert.Equal(1, r2.Updated);
        }

        // 读期间文件变动：绝不入缓存
        var mutatedOnce = false;
        var unstableInner = new CountingSnapshotVpkReader(path =>
        {
            if (!mutatedOnce)
            {
                mutatedOnce = true;
                File.SetLastWriteTimeUtc(path, fixedMtime.AddSeconds(5));
            }
        });
        using (var unstableSession = CachingVpkReader.CreateScanSession(unstableInner))
        {
            var first = unstableSession.ReadWithEntries(vpkPath, ct);
            Assert.True(first.FileChangedDuringRead);
            Assert.Equal(1, unstableSession.GetMetrics().UnstableReadsSkipped);
            Assert.Equal(0, unstableSession.GetMetrics().CachedFiles);

            // 第二次文件稳定后才会入缓存
            var second = unstableSession.ReadWithEntries(vpkPath, ct);
            Assert.False(second.FileChangedDuringRead);
            Assert.Equal(1, unstableSession.GetMetrics().CachedFiles);
            Assert.Equal(2, unstableInner.OpensFor(vpkPath));
        }

        // 内存预算淘汰与 Dispose 彻底释放
        var v1 = Path.Combine(_installation.AddonsRoot, "m1.vpk");
        var v2 = Path.Combine(_installation.AddonsRoot, "m2.vpk");
        WriteVpk(v1, ("materials/1.vmt", "1"), ("materials/2.vmt", "2"), ("materials/3.vmt", "3"));
        WriteVpk(v2, ("materials/4.vmt", "4"), ("materials/5.vmt", "5"), ("materials/6.vmt", "6"));

        using var budgeted = CachingVpkReader.CreateScanSession(maxCachedEntriesBudget: 4);
        budgeted.ReadWithEntries(v1, ct);
        Assert.Equal(3, budgeted.GetMetrics().CachedEntries);
        budgeted.ReadWithEntries(v2, ct);
        Assert.True(budgeted.GetMetrics().PeakCachedEntries <= 4);
        Assert.True(budgeted.GetMetrics().Evictions >= 1);

        budgeted.Dispose();
        Assert.Equal(0, budgeted.GetMetrics().CachedFiles);
        Assert.Equal(0, budgeted.GetMetrics().CachedEntries);
    }

    [Fact]
    public async Task Cold_evicted_and_warm_scans_retain_conflicts_and_directory_encoding_evidence()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_installation.AddonsRoot, "小"));
        foreach (var key in new[] { "a.vpk", "b.vpk" })
            WriteVpk(Path.Combine(_installation.AddonsRoot, key), ("materials/shared.vmt", key), ("scripts/common.txt", "common"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"), ("С", "0")); // D0 A1 resolves to 小 via an unpacked directory.
        var coordinator = new LibraryScanCoordinator();
        var request = new LibraryScanRequest
        {
            Installation = _installation, DatabasePath = Path.Combine(_root, "evicted.db"),
            MaxDegreeOfParallelism = 1, VerifyDigests = false, MaxCachedEntriesBudget = 2,
        };
        var cold = await coordinator.ScanAsync(request, ct);
        var evicted = await coordinator.ScanAsync(request, ct);
        var warm = await coordinator.ScanAsync(request with { MaxCachedEntriesBudget = 4 }, ct);
        foreach (var scan in new[] { cold, evicted, warm })
        {
            Assert.True(scan.HasTrustedSnapshot);
            Assert.Null(scan.BaselineDocument.Problem);
            Assert.False(scan.BaselineDocument.Find("小")!.Enabled);
            Assert.Equal(2, scan.AnalyzedMods);
            Assert.Equal(1, scan.ConflictReport!.DifferingCount);
        }
        Assert.True(cold.VpkMetrics.Evictions > 0);
        Assert.True(evicted.VpkMetrics.Evictions > 0);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    [InlineData(2)]
    public void Eviction_or_oversize_never_returns_an_empty_snapshot_or_an_old_title(int budget)
    {
        var ct = TestContext.Current.CancellationToken;
        var a = Path.Combine(_installation.AddonsRoot, "a.vpk");
        var b = Path.Combine(_installation.AddonsRoot, "b.vpk");
        WriteVpk(a, ("addoninfo.txt", "\"AddonInfo\" { \"addontitle\" \"OriginalTitleA\" }"),
            ("materials/shared.vmt", "1"), ("scripts/a.txt", "2"), ("scripts/b.txt", "3"));
        WriteVpk(b, ("materials/shared.vmt", "other"), ("scripts/a.txt", "4"), ("scripts/b.txt", "5"));
        using var session = CachingVpkReader.CreateScanSession(maxCachedEntriesBudget: budget);

        var cold = session.ReadWithEntries(a, ct);
        Assert.Equal(4, cold.Entries.Count);
        Assert.Contains("OriginalTitleA", cold.Summary.AddonInfoRaw);
        session.ReadWithEntries(b, ct);
        Assert.Null(session.TryGetCachedAddonInfo(a));
        var again = session.ReadWithEntries(a, ct);
        Assert.True(again.Summary.Succeeded);
        Assert.Equal(cold.Entries, again.Entries);
        Assert.Equal(again.Summary.EntryCount, again.Entries.Count);
        Assert.Equal(3, session.GetMetrics().PhysicalOpens);

        session.ListEntries(b, ct);
        WriteVpk(a, ("scripts/now.txt", "new"));
        Assert.Equal(["scripts/now.txt"], session.ListEntries(a, ct));
        Assert.Null(session.TryGetCachedAddonInfo(a));
        var current = session.ReadWithEntries(a, ct);
        Assert.Null(current.Summary.AddonInfoRaw);
        Assert.Single(current.Entries);
        Assert.True(session.GetMetrics().PeakCachedEntries <= budget);
    }

    [Fact]
    public void Replacing_or_invalidating_fifo_node_cannot_evict_the_reinserted_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new[] { "a.vpk", "b.vpk", "c.vpk" }.Select(p => Path.Combine(_installation.AddonsRoot, p)).ToArray();
        foreach (var path in paths) WriteVpk(path, ("scripts/common.txt", "content"));
        using var session = CachingVpkReader.CreateScanSession(maxCachedEntriesBudget: 2);
        var a = session.ReadWithEntries(paths[0], ct);
        session.ReadWithEntries(paths[1], ct);
        session.Invalidate(paths[0]);
        session.SeedCachedDetails(paths[0], a.Entries, "seed");
        session.ReadWithEntries(paths[2], ct);
        Assert.Equal("seed", session.TryGetCachedAddonInfo(paths[0]));
        Assert.False(session.TryGetNewlyCapturedDetails(paths[0], out _, out _));
        Assert.Same(a.Entries, session.ListEntryDetails(paths[0], ct));
        Assert.Equal(3, session.GetMetrics().PhysicalOpens);
        Assert.Equal(1, session.GetMetrics().Evictions);
        Assert.False(session.TryGetNewlyCapturedDetails(paths[1], out _, out _));
        session.ReadWithEntries(paths[0], ct);
        Assert.Null(session.TryGetCachedAddonInfo(paths[0]));
        Assert.True(session.TryGetNewlyCapturedDetails(paths[0], out _, out _));
    }

    [Fact]
    public void IncrementalIndexer_parallelism_1_2_4_produce_identical_index_results()
    {
        var ct = TestContext.Current.CancellationToken;
        var entries = new List<(string, string)>();
        for (var i = 1; i <= 10; i++)
        {
            var p = Path.Combine(_installation.WorkshopAddonsRoot, $"{2000 + i}.vpk");
            WriteVpk(p, ("addoninfo.txt", $"\"AddonInfo\"{{\"addonTitle\"\"Mod {i}\"}}"), ($"materials/m{i}.vmt", $"v{i}"));
            entries.Add(($"workshop\\{2000 + i}.vpk", i % 2 == 0 ? "1" : "0"));
        }

        var broken = Path.Combine(_installation.WorkshopAddonsRoot, "2999.vpk");
        File.WriteAllBytes(broken, Encoding.UTF8.GetBytes("BROKEN"));
        entries.Add(("workshop\\2999.vpk", "1"));
        WriteAddonList(entries.ToArray());

        List<string> RunWithParallelism(int par)
        {
            var db = Path.Combine(_root, $"par-{par}.db");
            using var store = new IndexStore(db);
            store.Initialize();
            using var session = CachingVpkReader.CreateScanSession();
            var scanner = new ModScanner(session);
            var discovery = scanner.DiscoverDetailed(_installation);
            var addonList = new AddonListReader().Read(_installation.AddonListPath);
            var res = new IncrementalIndexer(store, scanner).Index(_installation, verifyDigests: true, discovery, addonList, maxDegreeOfParallelism: par, ct);
            Assert.Equal(11, res.Added);
            Assert.Equal(10, res.ParseSucceeded);
            Assert.Equal(1, res.ParseFailed);

            var id = store.TryFindInstallationId(_installation)!.Value;
            return store.Query(id)
                .OrderBy(m => m.StableKey, StringComparer.Ordinal)
                .Select(m => $"{m.StableKey}|{m.DisplayName}|{m.Enabled}|{m.EntryCount}|{m.DirectoryDigest}|{m.Problem is not null}")
                .ToList();
        }

        var seq1 = RunWithParallelism(1);
        var par2 = RunWithParallelism(2);
        var par4 = RunWithParallelism(4);

        Assert.Equal(seq1, par2);
        Assert.Equal(seq1, par4);
    }

    [Fact]
    public void ScanPerformanceTelemetry_sanitized_summary_omits_accounts_paths_and_mod_names()
    {
        var telemetry = new ScanPerformanceTelemetry
        {
            ProbeMs = 3.2,
            DiscoverMs = 2.1,
            IndexMs = 45.6,
            EffectAnalysisMs = 5.4,
            LobbyClassifyMs = 4.1,
            ConflictAnalyzeMs = 8.9,
            ConflictGroupMs = 1.8,
            UiCommitMs = 1.2,
            TotalMs = 72.3,
            DiscoveryEnumerations = 1,
            LocalSourceComplete = true,
            WorkshopSourceComplete = true,
            TotalMods = 103,
            AnalyzedMods = 101,
            SkippedMods = 2,
            IndexReused = 101,
            IndexRebuilt = 2,
            DigestVerified = 101,
            DigestMismatched = 0,
            PhysicalVpkOpens = 102,
            CacheReadHits = 0,
            CacheDetailHits = 202,
            CacheFailureShortCircuits = 2,
            PeakCachedEntries = 11716,
            ConflictGroupCount = 16,
            Parallelism = 1,
        };

        var summary = telemetry.FormatSanitizedSummary();
        Assert.StartsWith("[perf]", summary, StringComparison.Ordinal);
        Assert.Contains("opens=102", summary);
        Assert.Contains("failShort=2", summary);
        Assert.Contains("groups=16", summary);
        Assert.DoesNotContain(":\\", summary);
        Assert.DoesNotContain("Steam", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ObservableCollectionSync_and_BatchObservableCollection_handle_all_five_scenarios_preserving_references()
    {
        var items = Enumerable.Range(0, 1000).Select(i => new object()).ToList();

        // 1. BatchObservableCollection 五场景
        var batch = new BatchObservableCollection<object>(items);
        var events = new List<NotifyCollectionChangedAction>();
        batch.CollectionChanged += (_, e) => events.Add(e.Action);

        // 场景 1：无变化 -> 0 事件
        batch.SyncWith(items);
        Assert.Empty(events);

        // 场景 2：删 1 项 -> 1 Remove 事件，保留全部 999 存活对象引用
        var minusOne = items.Where((_, idx) => idx != 500).ToList();
        batch.SyncWith(minusOne);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Remove }, events);
        Assert.Equal(999, batch.Count);
        Assert.Same(items[0], batch[0]);
        Assert.Same(items[999], batch[998]);

        // 场景 3：恢复全部（999 → 1,000）-> 1 Add 事件，保留对象引用
        events.Clear();
        batch.SyncWith(items);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add }, events);
        Assert.Equal(1000, batch.Count);
        Assert.Same(items[500], batch[500]);

        // 场景 4：逆序 1,000 项 -> 单次 Reset 事件且 1,000 个对象引用全部保持相同
        events.Clear();
        var reversed = items.AsEnumerable().Reverse().ToList();
        batch.SyncWith(reversed);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, events);
        Assert.Equal(1000, batch.Count);
        for (var i = 0; i < 1000; i++)
        {
            Assert.Same(reversed[i], batch[i]);
        }

        // 场景 5：完全替换 1,000 项 -> 单次 Reset（而非 2,000 事件）
        events.Clear();
        var disjoint = Enumerable.Range(0, 1000).Select(_ => new object()).ToList();
        batch.SyncWith(disjoint);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, events);
        Assert.Same(disjoint[0], batch[0]);
        Assert.Same(disjoint[999], batch[999]);

        // 2. 普通 ObservableCollection 同样正确处理逆序与无变化
        var plain = new ObservableCollection<object>(items.Take(50));
        var plainEvents = new List<NotifyCollectionChangedAction>();
        plain.CollectionChanged += (_, e) => plainEvents.Add(e.Action);
        plain.SyncWith(items.Take(50).ToList());
        Assert.Empty(plainEvents);

        var rev50 = items.Take(50).Reverse().ToList();
        plain.SyncWith(rev50);
        for (var i = 0; i < 50; i++)
        {
            Assert.Same(rev50[i], plain[i]);
        }
    }

    [Fact]
    public async Task ConflictGrouping_precomputes_PlainSummary_and_honors_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteVpk(Path.Combine(_installation.AddonsRoot, "a.vpk"), ("sound/weapons/ak47/fire.wav", "A"));
        WriteVpk(Path.Combine(_installation.AddonsRoot, "b.vpk"), ("sound/weapons/ak47/fire.wav", "B-diff"));
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"));

        var report = new ConflictAnalyzer().Analyze(_installation, ct);
        var groups = await ConflictGrouping.GroupConflictsAsync(report, null, null, null, ct);
        var group = Assert.Single(groups);
        Assert.False(string.IsNullOrWhiteSpace(group.PlainSummary));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConflictGrouping.GroupConflictsAsync(report, null, null, null, cancelled.Token));
    }
}
