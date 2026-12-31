using System.Diagnostics;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Scanning;

/// <summary>单轮模组库扫描请求参数（零 WPF 依赖）。</summary>
public sealed record LibraryScanRequest
{
    public required GameInstallation Installation { get; init; }

    /// <summary>索引数据库路径；为 null 时使用 <see cref="IndexStore.DefaultDatabasePath"/>。</summary>
    public string? DatabasePath { get; init; }
    /// <summary>Set only by the desktop app to derive plugin status without another disk scan.</summary>
    public string? BundleWorkDirectory { get; init; }

    /// <summary>可选工坊元数据缓存，用于在效果/联机/冲突报告中解析更友好的显示名称。</summary>
    public IReadOnlyDictionary<string, WorkshopItemMetadata>? CachedWorkshopMetadata { get; init; }

    /// <summary>可选自定义冲突分析器（用于桌面端注入可延迟替身覆盖 A2 竞态测试）；为 null 时复用单轮扫描会话。</summary>
    public IConflictAnalyzer? ConflictAnalyzerOverride { get; init; }

    /// <summary>可选底层 VPK 读取器工厂（供测试注入计数读取器验证单轮物理打开次数）；为 null 时使用 <see cref="ValvePakVpkReader"/>。</summary>
    public Func<IVpkReader>? BaseVpkReaderFactory { get; init; }

    /// <summary>增量索引是否执行目录摘要复核（默认 true，确保同大小同 mtime 换版绝不漏判）。</summary>
    public bool VerifyDigests { get; init; } = true;

    /// <summary>增量索引只读 VPK 解析并行度（默认保守保持 1，可按需配置）。</summary>
    public int MaxDegreeOfParallelism { get; init; } = 1;

    /// <summary>单轮作用域 VPK 目录缓存条目预算（默认 250,000，离开扫描作用域立即释放）。</summary>
    public long MaxCachedEntriesBudget { get; init; } = CachingVpkReader.DefaultMaxCachedEntriesBudget;

    /// <summary>v3.4：用户已加入白名单的非标准 VPK 工坊分发包键集合（在冲突分析中安全跳过且不计入未检查坏包）。</summary>
    public IReadOnlySet<string>? WhitelistedNonVpkKeys { get; init; }
}

/// <summary>单轮模组库扫描完整结果（纯数据契约，供桌面端薄委托与单元测试直接断言）。</summary>
public sealed record LibraryScanOutcome
{
    public required GameInstallation Installation { get; init; }
    public required AddonListDocument BaselineDocument { get; init; }
    public required ModDiscoveryResult Discovery { get; init; }
    public required IReadOnlyList<string> DiscoveryDiagnostics { get; init; }
    public required string DatabasePath { get; init; }
    public required bool IsIndexReadOnly { get; init; }
    public string? WriteLockOwner { get; init; }
    /// <summary>Disk-only fallback: native-missing, native-incompatible, initialization or storage. Null for lock contention.</summary>
    public string? IndexUnavailableReason { get; init; }

    /// <summary>
    /// 索引完成、只读库精确命中当前安装或直接读取当前安装时为 true。
    /// 不授权写入，所有写入仍须独立检查 IsIndexReadOnly。
    /// </summary>
    public required bool HasTrustedSnapshot { get; init; }

    public long? MatchedInstallationId { get; init; }
    public required int KnownInstallationCount { get; init; }
    public IncrementalScanResult? IndexResult { get; init; }
    public required IReadOnlyList<CachedMod> Mods { get; init; }
    public IReadOnlyDictionary<string, string> TitleByKey { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ModEffectAnalysis> EffectsByKey { get; init; } = new Dictionary<string, ModEffectAnalysis>(StringComparer.Ordinal);
    public LobbyClassificationReport? ScopeReport { get; init; }
    public ConflictReport? ConflictReport { get; init; }
    public IReadOnlyDictionary<string, List<string>> ConflictsByMod { get; init; } = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    public MemoryBudgetReport? MemoryBudget { get; init; }
    public required VpkReaderMetrics VpkMetrics { get; init; }
    public VpkBundleStatus? BundleStatus { get; init; }

    public double DiscoverMs { get; init; }
    public double IndexMs { get; init; }
    public double EffectAnalysisMs { get; init; }
    public double LobbyClassifyMs { get; init; }
    public double ConflictAnalyzeMs { get; init; }
    public int AnalyzedMods { get; init; }
    public int SkippedMods { get; init; }
    public int Parallelism { get; init; } = 1;

    /// <summary>汇总阶段耗时与缓存指标，生成严格脱敏的 <see cref="ScanPerformanceTelemetry"/>。</summary>
    public ScanPerformanceTelemetry BuildTelemetry(
        double probeMs = 0,
        double conflictGroupMs = 0,
        double uiCommitMs = 0,
        double totalMs = 0,
        int conflictGroupCount = 0,
        bool cancelled = false) => new()
    {
        ProbeMs = probeMs,
        DiscoverMs = DiscoverMs,
        IndexMs = IndexMs,
        EffectAnalysisMs = EffectAnalysisMs,
        LobbyClassifyMs = LobbyClassifyMs,
        ConflictAnalyzeMs = ConflictAnalyzeMs,
        ConflictGroupMs = conflictGroupMs,
        UiCommitMs = uiCommitMs,
        TotalMs = totalMs,
        DiscoveryEnumerations = 1,
        LocalSourceComplete = Discovery.LocalComplete,
        WorkshopSourceComplete = Discovery.WorkshopComplete,
        TotalMods = Mods.Count,
        AnalyzedMods = AnalyzedMods,
        SkippedMods = SkippedMods,
        IndexReused = IndexResult?.Reused ?? 0,
        IndexRebuilt = IndexResult?.Inspected ?? 0,
        DigestVerified = IndexResult?.DigestVerified ?? 0,
        DigestMismatched = IndexResult?.DigestMismatched ?? 0,
        PhysicalVpkOpens = VpkMetrics.PhysicalOpens,
        CacheReadHits = VpkMetrics.ReadHits,
        CacheDetailHits = VpkMetrics.DetailHits,
        CacheFailureShortCircuits = VpkMetrics.FailureShortCircuits,
        CacheUnstableSkipped = VpkMetrics.UnstableReadsSkipped,
        CacheEvictions = VpkMetrics.Evictions,
        PeakCachedEntries = VpkMetrics.PeakCachedEntries,
        ConflictGroupCount = conflictGroupCount,
        Parallelism = Parallelism,
        IsReadOnlyMode = IsIndexReadOnly,
        Cancelled = cancelled,
    };
}

/// <summary>纯 Infrastructure 模组库扫描协调器接口（Batch D2），供桌面端注入与端到端单测。</summary>
public interface ILibraryScanCoordinator
{
    Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 统一编排单轮扫描链路（DiscoverDetailed → AddonListReader → IndexStore → IncrementalIndexer →
/// ModEffectAnalyzer → LobbyClassifier → ConflictAnalyzer → ScanPerformanceTelemetry）：
/// - 共享单次目录枚举、单次配置读取与单轮作用域 <see cref="CachingVpkReader.CreateScanSession"/>；
/// - 离开扫描作用域（完成/异常/取消）确定性释放 VPK 缓存内存；
/// - 严格保留 A1 只读模式按当前安装根精确查找（绝不回退其他安装记录、零写入）。
/// </summary>
public sealed class LibraryScanCoordinator : ILibraryScanCoordinator
{
    internal Func<string, IndexStore> OpenIndex { get; init; } = path => new IndexStore(path);

    public async Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Installation);
        cancellationToken.ThrowIfCancellationRequested();

        var installation = request.Installation;
        var effectiveParallelism = Math.Max(1, request.MaxDegreeOfParallelism);
        var dbPathToUse = string.IsNullOrWhiteSpace(request.DatabasePath)
            ? IndexStore.DefaultDatabasePath
            : request.DatabasePath;

        var baseReader = request.BaseVpkReaderFactory?.Invoke() ?? new ValvePakVpkReader();
        using var scanSession = CachingVpkReader.CreateScanSession(baseReader, request.MaxCachedEntriesBudget);

        // 1) 在后台线程池执行发现、索引、效果分析与联机分类
        var preConflict = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var scanner = new ModScanner(scanSession);
            var discoveryDiagnostics = new List<string>();

            var swDiscover = Stopwatch.StartNew();
            var discovery = scanner.DiscoverDetailed(installation, discoveryDiagnostics);
            var doc = new AddonListReader().Read(installation.AddonListPath, PhysicalKeys(discovery));
            swDiscover.Stop();

            cancellationToken.ThrowIfCancellationRequested();

            var swIndex = Stopwatch.StartNew();
            IncrementalScanResult? indexRes = null;
            IReadOnlyList<CachedMod> queriedMods;
            string resolvedDbPath;
            string? writeLockOwner = null;
            string? unavailable = null;
            long? matchedInstallId;
            bool trustedSnapshot;
            bool indexReadOnly;
            int installCount;
            Dictionary<string, CachedVpkEntryData> persistedEntryCache = new(StringComparer.Ordinal);

            var initializing = true;
            try
            {
                using var store = OpenIndex(dbPathToUse);
                store.Initialize();
                initializing = false;
                var existingInstalls = store.ListInstallations().Count;

                if (store.IsReadOnly)
                {
                    // A1：只读模式严格按当前安装根目录精确查找，绝不回退 existing[0].Id，且零写入
                    matchedInstallId = store.TryFindInstallationId(installation);
                    queriedMods = [];
                    if (matchedInstallId.HasValue && !request.VerifyDigests)
                    {
                        queriedMods = store.Query(matchedInstallId.Value, limit: -1);
                        persistedEntryCache = store.LoadVpkEntryCache(matchedInstallId.Value);
                    }

                    resolvedDbPath = store.DatabasePath;
                    writeLockOwner = store.WriteLockOwner;
                    trustedSnapshot = matchedInstallId.HasValue;
                    indexReadOnly = true;
                    installCount = existingInstalls;
                }
                else
                {
                    var installId = store.EnsureInstallation(installation);
                    var indexer = new IncrementalIndexer(store, scanner);
                    indexRes = indexer.Index(
                        installation,
                        verifyDigests: request.VerifyDigests,
                        cancellationToken: cancellationToken,
                        preDiscovered: discovery,
                        preReadAddonList: doc,
                        maxDegreeOfParallelism: effectiveParallelism);
                    queriedMods = store.Query(installId, limit: -1);
                    // Full verification already filled the scan session. Fetch only fingerprints,
                    // not a second copy of every compressed resource directory.
                    persistedEntryCache = store.LoadVpkEntryCache(installId, includeEntries: !request.VerifyDigests);
                    resolvedDbPath = store.DatabasePath;
                    matchedInstallId = installId;
                    trustedSnapshot = true;
                    indexReadOnly = false;
                    installCount = store.ListInstallations().Count;
                }
            }
            catch (Exception ex) when ((unavailable = IndexFailure(ex, initializing)) is not null)
            {
                // Never seed from a partially read database. Only the current installation's
                // discovery and list are used, and the desktop write gate stays closed.
                cancellationToken.ThrowIfCancellationRequested();
                discoveryDiagnostics.Add($"索引不可用（{unavailable}），已直接读取当前安装，限只读浏览。");
                indexReadOnly = true;
                writeLockOwner = null;
                resolvedDbPath = dbPathToUse;
                matchedInstallId = null;
                installCount = 0;
                indexRes = null;
                persistedEntryCache.Clear();
                queriedMods = ReadFromDisk(scanner, discovery, installation, doc, cancellationToken);
                trustedSnapshot = true;
            }

            // A reader cannot refresh SQLite. Match against the current discovery and
            // re-inspect only new or changed packages, outside the database lifetime.
            if (indexReadOnly && matchedInstallId.HasValue)
                queriedMods = ReadFromDisk(scanner, discovery, installation, doc, cancellationToken, queriedMods);

            // Keep the last known state in the database if a formerly populated list becomes
            // empty. The UI must still distinguish unlisted files from explicitly enabled rows.
            if (doc.Exists && doc.Problem is null && doc.Entries.Count == 0 && !indexReadOnly)
                queriedMods = queriedMods.Select(m => m with { Enabled = null }).ToArray();

            swIndex.Stop();

            if (!trustedSnapshot)
            {
                return new PreConflictState
                {
                    Scanner = scanner,
                    Baseline = doc,
                    Discovery = discovery,
                    DiscoveryDiagnostics = discoveryDiagnostics,
                    DatabasePath = resolvedDbPath,
                    IsIndexReadOnly = indexReadOnly,
                    WriteLockOwner = writeLockOwner,
                    HasTrustedSnapshot = false,
                    MatchedInstallationId = matchedInstallId,
                    KnownInstallationCount = installCount,
                    IndexResult = indexRes,
                    Mods = queriedMods,
                    DiscoverMs = swDiscover.Elapsed.TotalMilliseconds,
                    IndexMs = swIndex.Elapsed.TotalMilliseconds,
                };
            }

            cancellationToken.ThrowIfCancellationRequested();

            var workshopMeta = request.CachedWorkshopMetadata;
            var titleMap = queriedMods.ToDictionary(
                m => m.StableKey,
                m => (!string.IsNullOrWhiteSpace(m.WorkshopId)
                      && workshopMeta is not null
                      && workshopMeta.TryGetValue(m.WorkshopId, out var wm)
                      && !string.IsNullOrWhiteSpace(wm.Title))
                    ? wm.Title!
                    : m.DisplayName,
                StringComparer.Ordinal);

            var swEffects = Stopwatch.StartNew();
            var effects = new Dictionary<string, ModEffectAnalysis>(StringComparer.Ordinal);
            var entriesByKey = new Dictionary<string, IReadOnlyList<VpkEntryRef>>(StringComparer.Ordinal);
            var analyzedMods = 0;
            var skippedMods = 0;
            var analysisFailures = 0;
            var cacheUpdates = new List<CachedVpkEntryData>();
            foreach (var mod in queriedMods)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(mod.PrimaryPath) || !File.Exists(mod.PrimaryPath) || mod.Problem is not null)
                {
                    skippedMods++;
                    continue;
                }

                try
                {
                    // Seed on demand. Seeding the whole library before visiting the first
                    // mod turns a single FIFO eviction into a miss for every package.
                    var persisted = persistedEntryCache.TryGetValue(mod.StableKey, out var cached)
                        && string.Equals(cached.StatFingerprint, mod.StatFingerprint, StringComparison.Ordinal) ? cached : null;
                    if (persisted is not null && !request.VerifyDigests &&
                        mod.Members.FirstOrDefault(m => m.Role is "vpk" or "dir") is { } primary)
                    {
                        scanSession.SeedCachedDetails(mod.PrimaryPath, persisted.Entries, persisted.AddonInfoRaw,
                            (primary.Bytes, primary.LastWriteUtc.UtcTicks));
                    }

                    var entryDetails = scanSession.ListEntryDetails(mod.PrimaryPath, out var addonInfoRaw, cancellationToken);
                    entriesByKey[mod.StableKey] = entryDetails;
                    effects[mod.StableKey] = ModEffectAnalyzer.Analyze(entryDetails.Select(e => e.Path), addonInfoRaw);
                    analyzedMods++;

                    if (!indexReadOnly && persisted is null
                        && scanSession.TryGetNewlyCapturedDetails(mod.PrimaryPath, out var capturedEntries, out var capturedInfo))
                    {
                        cacheUpdates.Add(new CachedVpkEntryData
                        {
                            StableKey = mod.StableKey,
                            CapturedEpoch = mod.Epoch,
                            StatFingerprint = mod.StatFingerprint,
                            AddonInfoRaw = capturedInfo,
                            Entries = capturedEntries,
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (++analysisFailures <= 3)
                        discoveryDiagnostics.Add($"VPK 资源分析失败（{ex.GetType().Name}）：{mod.StableKey}");
                    skippedMods++;
                }
            }
            if (analysisFailures > 3) discoveryDiagnostics.Add($"另有 {analysisFailures - 3} 项 VPK 资源分析失败。");

            if (!indexReadOnly && matchedInstallId.HasValue && cacheUpdates.Count > 0)
            {
                try
                {
                    using var writeStore = OpenIndex(dbPathToUse);
                    if (!writeStore.IsReadOnly)
                    {
                        writeStore.Initialize();
                        writeStore.SaveVpkEntryCache(matchedInstallId.Value, cacheUpdates);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
                {
                    discoveryDiagnostics.Add("本轮 VPK 目录缓存未保存，下次扫描将重新读取。");
                }
            }

            swEffects.Stop();
            cancellationToken.ThrowIfCancellationRequested();

            // Once the FIFO has wrapped, share the directory lists already needed by
            // the memory and bundle reports. Do not keep an unstable snapshot.
            IVpkReader analysisReader = scanSession;
            if (scanSession.GetMetrics() is { Evictions: > 0, UnstableReadsSkipped: 0 })
                analysisReader = new AnalysisReader(scanSession, queriedMods, entriesByKey);

            var swLobby = Stopwatch.StartNew();
            var scopes = new LobbyClassifier(analysisReader).Classify(
                installation,
                includeDisabled: true,
                titleByKey: titleMap,
                cancellationToken: cancellationToken,
                preDiscovered: discovery,
                preReadAddonList: doc);
            swLobby.Stop();

            var memoryBudget = MemoryBudgetAnalyzer.Analyze(queriedMods, entriesByKey, titleMap);
            var bundleStatus = request.BundleWorkDirectory is null ? null :
                new VpkBundleService(request.BundleWorkDirectory).InspectScanResult(installation, doc, queriedMods, entriesByKey);

            return new PreConflictState
            {
                Scanner = scanner,
                Baseline = doc,
                Discovery = discovery,
                DiscoveryDiagnostics = discoveryDiagnostics,
                DatabasePath = resolvedDbPath,
                IsIndexReadOnly = indexReadOnly,
                WriteLockOwner = writeLockOwner,
                IndexUnavailableReason = unavailable,
                HasTrustedSnapshot = true,
                MatchedInstallationId = matchedInstallId,
                KnownInstallationCount = installCount,
                IndexResult = indexRes,
                Mods = queriedMods,
                TitleByKey = titleMap,
                EffectsByKey = effects,
                ScopeReport = scopes,
                AnalysisReader = analysisReader,
                MemoryBudget = memoryBudget,
                BundleStatus = bundleStatus,
                DiscoverMs = swDiscover.Elapsed.TotalMilliseconds,
                IndexMs = swIndex.Elapsed.TotalMilliseconds,
                EffectMs = swEffects.Elapsed.TotalMilliseconds,
                LobbyMs = swLobby.Elapsed.TotalMilliseconds,
                AnalyzedMods = analyzedMods,
                SkippedMods = skippedMods,
            };
        }, cancellationToken).ConfigureAwait(false);

        if (!preConflict.HasTrustedSnapshot)
        {
            return new LibraryScanOutcome
            {
                Installation = installation,
                BaselineDocument = preConflict.Baseline,
                Discovery = preConflict.Discovery,
                DiscoveryDiagnostics = preConflict.DiscoveryDiagnostics,
                DatabasePath = preConflict.DatabasePath,
                IsIndexReadOnly = preConflict.IsIndexReadOnly,
                WriteLockOwner = preConflict.WriteLockOwner,
                HasTrustedSnapshot = false,
                MatchedInstallationId = preConflict.MatchedInstallationId,
                KnownInstallationCount = preConflict.KnownInstallationCount,
                IndexResult = preConflict.IndexResult,
                Mods = preConflict.Mods,
                VpkMetrics = scanSession.GetMetrics(),
                DiscoverMs = preConflict.DiscoverMs,
                IndexMs = preConflict.IndexMs,
                Parallelism = effectiveParallelism,
            };
        }

        // 2) 冲突分析（默认路径在后台线程共享 scanSession / discovery / doc；自定义分析器走异步契约）
        cancellationToken.ThrowIfCancellationRequested();
        var swConflict = Stopwatch.StartNew();
        ConflictReport conflicts;
        Dictionary<string, List<string>> pathsByMod;
        if (request.ConflictAnalyzerOverride is not null)
        {
            conflicts = await request.ConflictAnalyzerOverride.AnalyzeAsync(
                installation,
                enabledOverrides: null,
                titleByKey: preConflict.TitleByKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            pathsByMod = conflicts.BuildResourcePathsByMod();
        }
        else
        {
            (conflicts, pathsByMod) = await Task.Run(() =>
            {
                var rep = new ConflictAnalyzer(preConflict.Scanner, preConflict.AnalysisReader).Analyze(
                    installation,
                    enabledOverrides: null,
                    titleByKey: preConflict.TitleByKey,
                    cancellationToken: cancellationToken,
                    preDiscovered: preConflict.Discovery,
                    preReadAddonList: preConflict.Baseline,
                    whitelistedNonVpkKeys: request.WhitelistedNonVpkKeys);
                return (rep, rep.BuildResourcePathsByMod());
            }, cancellationToken).ConfigureAwait(false);
        }

        swConflict.Stop();

        return new LibraryScanOutcome
        {
            Installation = installation,
            BaselineDocument = preConflict.Baseline,
            Discovery = preConflict.Discovery,
            DiscoveryDiagnostics = preConflict.DiscoveryDiagnostics,
            DatabasePath = preConflict.DatabasePath,
            IsIndexReadOnly = preConflict.IsIndexReadOnly,
            WriteLockOwner = preConflict.WriteLockOwner,
            IndexUnavailableReason = preConflict.IndexUnavailableReason,
            HasTrustedSnapshot = true,
            MatchedInstallationId = preConflict.MatchedInstallationId,
            KnownInstallationCount = preConflict.KnownInstallationCount,
            IndexResult = preConflict.IndexResult,
            Mods = preConflict.Mods,
            TitleByKey = preConflict.TitleByKey,
            EffectsByKey = preConflict.EffectsByKey,
            ScopeReport = preConflict.ScopeReport,
            ConflictReport = conflicts,
            ConflictsByMod = pathsByMod,
            MemoryBudget = preConflict.MemoryBudget,
            BundleStatus = preConflict.BundleStatus,
            VpkMetrics = scanSession.GetMetrics(),
            DiscoverMs = preConflict.DiscoverMs,
            IndexMs = preConflict.IndexMs,
            EffectAnalysisMs = preConflict.EffectMs,
            LobbyClassifyMs = preConflict.LobbyMs,
            ConflictAnalyzeMs = swConflict.Elapsed.TotalMilliseconds,
            AnalyzedMods = preConflict.AnalyzedMods,
            SkippedMods = preConflict.SkippedMods,
            Parallelism = effectiveParallelism,
        };
    }

    private static string? IndexFailure(Exception error, bool initializing)
    {
        if (error is OperationCanceledException) return null;
        var cause = error.GetBaseException();
        return cause switch
        {
            DllNotFoundException => "native-missing",
            FileNotFoundException when initializing => "native-missing",
            EntryPointNotFoundException or BadImageFormatException or TypeLoadException or
                FileLoadException or MissingMethodException or PlatformNotSupportedException => "native-incompatible",
            System.Data.Common.DbException or IOException or UnauthorizedAccessException or InvalidDataException or
                InvalidCastException or FormatException or OverflowException => "storage",
            InvalidOperationException when initializing => "initialization",
            _ when error is TypeInitializationException && cause is not (OutOfMemoryException or OperationCanceledException)
                => "initialization",
            _ => null,
        };
    }

    // Reuse discovery rather than re-enumerating addons for encoding detection. A split
    // package is one UI row, but every physical member can be present in addonlist.txt.
    internal static IEnumerable<string> PhysicalKeys(ModDiscoveryResult discovery)
    {
        if (discovery.LocalRootExists && !discovery.LocalEnumerationComplete ||
            discovery.WorkshopRootExists && !discovery.WorkshopEnumerationComplete)
            throw new IOException("无法用不完整的 MOD 目录核对清单编码。");
        foreach (var group in discovery.Groups)
        {
            if (group.HasIndex) yield return group.RelativeKey;
            foreach (var (_, file) in group.Volumes)
                yield return group.Source == ModSource.Workshop ? "workshop/" + file.Name : file.Name;
        }
    }

    private static IReadOnlyList<CachedMod> ReadFromDisk(ModScanner scanner, ModDiscoveryResult discovery,
        GameInstallation game, AddonListDocument list, CancellationToken token, IReadOnlyList<CachedMod>? cached = null)
    {
        var previous = cached is { Count: > 0 } ? cached.ToDictionary(m => m.StableKey, StringComparer.Ordinal) : null;
        var observed = DateTimeOffset.UtcNow;
        var results = new List<CachedMod>(discovery.Groups.Count);
        foreach (var group in discovery.Groups)
        {
            token.ThrowIfCancellationRequested();
            var fingerprint = group.StatFingerprint;
            if (previous is not null && previous.TryGetValue(group.Key, out var item)
                && item.StatFingerprint == fingerprint && !item.IsBroken
                && string.Equals(item.PrimaryPath, group.Primary.FullName, StringComparison.OrdinalIgnoreCase))
            {
                var enabled = list.Exists && list.Problem is null ? list.Find(group.RelativeKey)?.Enabled : null;
                results.Add(enabled == item.Enabled ? item : item with { Enabled = enabled });
                continue;
            }
            var mod = scanner.Inspect(group, game, list, null, token);
            results.Add(new CachedMod
            {
                StableKey = mod.StableKey, Source = mod.Source, WorkshopId = mod.WorkshopId,
                DisplayName = mod.DisplayName, AddonListKey = mod.AddonListKey, Shape = mod.Shape,
                Enabled = list.Exists && list.Problem is null ? mod.Enabled : null,
                PreviewPath = mod.PreviewImagePath, Problem = mod.Problem, TotalBytes = mod.TotalBytes,
                EntryCount = mod.Vpk?.EntryCount ?? 0, HasMissions = mod.Vpk?.HasMissions == true,
                PrimaryPath = mod.Members.FirstOrDefault()?.AbsolutePath, StatFingerprint = fingerprint,
                DirectoryDigest = mod.Vpk?.DirectoryDigest, IndexedUtc = observed,
                Members = mod.Members.Select(m => new CachedMember
                {
                    RelativeName = m.RelativeName, Role = m.Role, Bytes = m.Bytes, LastWriteUtc = m.LastWriteUtc,
                }).ToArray(),
            });
        }
        return results;
    }

    // Scoped to the remaining two passes of this scan. The path index holds references,
    // not copies of the entries. A changed file falls back to the live reader.
    internal sealed class AnalysisReader : IVpkReader
    {
        private readonly IVpkReader _live;
        private readonly Dictionary<string, (CachedMember File, IReadOnlyList<VpkEntryRef> Entries)> _byPath =
            new(StringComparer.OrdinalIgnoreCase);

        internal AnalysisReader(IVpkReader live, IReadOnlyList<CachedMod> mods,
            IReadOnlyDictionary<string, IReadOnlyList<VpkEntryRef>> entriesByKey)
        {
            _live = live;
            foreach (var mod in mods)
            {
                if (mod.PrimaryPath is { } path && entriesByKey.TryGetValue(mod.StableKey, out var entries)
                    && mod.Members.FirstOrDefault(m => m.Role is "vpk" or "dir") is { } file)
                    _byPath[path] = (file, entries);
            }
        }

        public IReadOnlyList<VpkEntryRef> ListEntryDetails(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_byPath.TryGetValue(path, out var item))
            {
                if (ValvePakVpkReader.TryCaptureFileStat(path) == (item.File.Bytes, item.File.LastWriteUtc.UtcTicks))
                    return item.Entries;
                _byPath.Remove(path);
            }
            return _live.ListEntryDetails(path, cancellationToken);
        }

        public VpkSummary Read(string path, CancellationToken cancellationToken = default) =>
            _live.Read(path, cancellationToken);

        public IReadOnlyList<string> ListEntries(string path, CancellationToken cancellationToken = default) =>
            ListEntryDetails(path, cancellationToken).Select(e => e.Path).ToArray();
    }

    private sealed class PreConflictState
    {
        public required ModScanner Scanner { get; init; }
        public IVpkReader? AnalysisReader { get; init; }
        public required AddonListDocument Baseline { get; init; }
        public required ModDiscoveryResult Discovery { get; init; }
        public required IReadOnlyList<string> DiscoveryDiagnostics { get; init; }
        public required string DatabasePath { get; init; }
        public required bool IsIndexReadOnly { get; init; }
        public string? WriteLockOwner { get; init; }
        public string? IndexUnavailableReason { get; init; }
        public required bool HasTrustedSnapshot { get; init; }
        public long? MatchedInstallationId { get; init; }
        public required int KnownInstallationCount { get; init; }
        public IncrementalScanResult? IndexResult { get; init; }
        public required IReadOnlyList<CachedMod> Mods { get; init; }
        public IReadOnlyDictionary<string, string> TitleByKey { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, ModEffectAnalysis> EffectsByKey { get; init; } = new Dictionary<string, ModEffectAnalysis>(StringComparer.Ordinal);
        public LobbyClassificationReport? ScopeReport { get; init; }
        public MemoryBudgetReport? MemoryBudget { get; init; }
        public VpkBundleStatus? BundleStatus { get; init; }
        public double DiscoverMs { get; init; }
        public double IndexMs { get; init; }
        public double EffectMs { get; init; }
        public double LobbyMs { get; init; }
        public int AnalyzedMods { get; init; }
        public int SkippedMods { get; init; }
    }
}
