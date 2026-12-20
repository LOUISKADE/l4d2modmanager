using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;

namespace L4D2Mods.Infrastructure.Vpk;

/// <summary>单轮扫描 VPK 目录缓存与打开次数的脱敏统计指标（C1/C2）。</summary>
public sealed record VpkReaderMetrics
{
    public int PhysicalOpens { get; init; }
    public int ReadHits { get; init; }
    public int DetailHits { get; init; }
    public int FailureShortCircuits { get; init; }
    public int UnstableReadsSkipped { get; init; }
    public int Evictions { get; init; }
    public int CachedFiles { get; init; }
    public long CachedEntries { get; init; }
    public long PeakCachedEntries { get; init; }
}

/// <summary>
/// 一次扫描会话内的 VPK 目录缓存。
/// - 默认构造函数保持旧行为（仅缓存成功结果，失败不缓存，确保既有单测与独立调用兼容）；
/// - 扫描会话模式（<see cref="CreateScanSession"/>）在单轮扫描内通过 <see cref="IVpkSnapshotReader.ReadWithEntries"/>
///   让「索引摘要复核 + 效果标注 + 联机分类 + 冲突分析」共享一次物理 VPK 打开，并在同轮内对未变 stat 的坏包短路（3× → 1×）；
/// - 严格绑定文件 stat（大小 + 修改时间），读前后文件变化或取消绝不入缓存；
/// - 受 <c>maxCachedEntriesBudget</c> 内存预算约束，扫描结束或切换安装后调用 <see cref="Dispose"/> / <see cref="Clear"/> 立即释放。
/// </summary>
public sealed class CachingVpkReader : IVpkSnapshotReader, IDisposable
{
    public const long DefaultMaxCachedEntriesBudget = 250_000;

    private readonly IVpkReader _inner;
    private readonly long _maxCachedEntriesBudget;
    private readonly bool _cacheFailuresInSession;
    private readonly object _gate = new();

    private readonly Dictionary<string, CachedSummaryEntry> _summaries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedDetailsEntry> _details = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedFailureEntry> _sessionFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _detailFifo = new();

    private int _physicalOpens;
    private int _readHits;
    private int _detailHits;
    private int _failureShortCircuits;
    private int _unstableReadsSkipped;
    private int _evictions;
    private long _cachedEntryCount;
    private long _peakCachedEntries;

    public CachingVpkReader(IVpkReader? inner = null)
        : this(inner, DefaultMaxCachedEntriesBudget, cacheFailuresInSession: false)
    {
    }

    public CachingVpkReader(
        IVpkReader? inner,
        long maxCachedEntriesBudget,
        bool cacheFailuresInSession = false)
    {
        _inner = inner ?? new ValvePakVpkReader();
        _maxCachedEntriesBudget = Math.Max(0, maxCachedEntriesBudget);
        _cacheFailuresInSession = cacheFailuresInSession;
    }

    /// <summary>创建单轮扫描专用缓存会话（含单次快照合并、坏包同轮短路与内存预算），扫描结束或切安装后立即释放。</summary>
    public static CachingVpkReader CreateScanSession(
        IVpkReader? inner = null,
        long maxCachedEntriesBudget = DefaultMaxCachedEntriesBudget) =>
        new(inner, maxCachedEntriesBudget, cacheFailuresInSession: true);

    public VpkSummary Read(string vpkPath, CancellationToken cancellationToken = default) =>
        ReadWithEntries(vpkPath, cancellationToken).Summary;

    public VpkDirectorySnapshot ReadWithEntries(string vpkPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = NormalizeKey(vpkPath);
        var currentStat = ValvePakVpkReader.TryCaptureFileStat(vpkPath);

        lock (_gate)
        {
            if (_summaries.TryGetValue(key, out var cachedSummary) && cachedSummary.Stat == currentStat)
            {
                _readHits++;
                var entries = _details.TryGetValue(key, out var cachedDetails) && cachedDetails.Stat == currentStat
                    ? cachedDetails.Entries
                    : Array.Empty<VpkEntryRef>();
                return new VpkDirectorySnapshot
                {
                    Summary = cachedSummary.Summary,
                    Entries = entries,
                    FileChangedDuringRead = false,
                };
            }

            if (_cacheFailuresInSession
                && _sessionFailures.TryGetValue(key, out var cachedFailure)
                && cachedFailure.Stat == currentStat)
            {
                _failureShortCircuits++;
                return new VpkDirectorySnapshot
                {
                    Summary = new VpkSummary { Error = cachedFailure.Error },
                    Entries = Array.Empty<VpkEntryRef>(),
                    FileChangedDuringRead = false,
                };
            }
        }

        Interlocked.Increment(ref _physicalOpens);
        VpkDirectorySnapshot snapshot;
        if (_inner is IVpkSnapshotReader snapshotReader)
        {
            snapshot = snapshotReader.ReadWithEntries(vpkPath, cancellationToken);
        }
        else
        {
            var summary = _inner.Read(vpkPath, cancellationToken);
            snapshot = new VpkDirectorySnapshot
            {
                Summary = summary,
                Entries = Array.Empty<VpkEntryRef>(),
                FileChangedDuringRead = false,
            };
        }

        cancellationToken.ThrowIfCancellationRequested();
        var afterStat = ValvePakVpkReader.TryCaptureFileStat(vpkPath);
        var unstable = snapshot.FileChangedDuringRead || currentStat != afterStat;
        if (unstable)
        {
            Interlocked.Increment(ref _unstableReadsSkipped);
            return snapshot with { FileChangedDuringRead = true };
        }

        lock (_gate)
        {
            if (snapshot.Summary.Succeeded)
            {
                _sessionFailures.Remove(key);
                _summaries[key] = new CachedSummaryEntry(afterStat, snapshot.Summary);
                if (_inner is IVpkSnapshotReader)
                {
                    StoreDetailsLocked(key, afterStat, snapshot.Entries);
                }
            }
            else if (_cacheFailuresInSession && !string.IsNullOrWhiteSpace(snapshot.Summary.Error))
            {
                _sessionFailures[key] = new CachedFailureEntry(afterStat, snapshot.Summary.Error!);
            }
        }

        return snapshot;
    }

    public IReadOnlyList<string> ListEntries(string vpkPath, CancellationToken cancellationToken = default) =>
        ListEntryDetails(vpkPath, cancellationToken)
            .Select(e => e.Path)
            .ToList();

    public IReadOnlyList<VpkEntryRef> ListEntryDetails(string vpkPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = NormalizeKey(vpkPath);
        var currentStat = ValvePakVpkReader.TryCaptureFileStat(vpkPath);

        lock (_gate)
        {
            if (_details.TryGetValue(key, out var cached) && cached.Stat == currentStat)
            {
                _detailHits++;
                return cached.Entries;
            }

            if (_cacheFailuresInSession
                && _sessionFailures.TryGetValue(key, out var cachedFailure)
                && cachedFailure.Stat == currentStat)
            {
                _failureShortCircuits++;
                throw new InvalidDataException(cachedFailure.Error);
            }
        }

        Interlocked.Increment(ref _physicalOpens);
        IReadOnlyList<VpkEntryRef> loaded;
        try
        {
            loaded = _inner.ListEntryDetails(vpkPath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_cacheFailuresInSession)
            {
                var failAfterStat = ValvePakVpkReader.TryCaptureFileStat(vpkPath);
                if (currentStat == failAfterStat)
                {
                    lock (_gate)
                    {
                        _sessionFailures[key] = new CachedFailureEntry(failAfterStat, $"{ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var afterStat = ValvePakVpkReader.TryCaptureFileStat(vpkPath);
        if (currentStat != afterStat)
        {
            Interlocked.Increment(ref _unstableReadsSkipped);
            return loaded;
        }

        lock (_gate)
        {
            _sessionFailures.Remove(key);
            if (_details.TryGetValue(key, out var winner) && winner.Stat == afterStat)
            {
                return winner.Entries;
            }

            StoreDetailsLocked(key, afterStat, loaded);
            return loaded;
        }
    }

    public void Invalidate(string vpkPath)
    {
        if (string.IsNullOrWhiteSpace(vpkPath))
        {
            return;
        }

        var key = NormalizeKey(vpkPath);
        lock (_gate)
        {
            _summaries.Remove(key);
            _sessionFailures.Remove(key);
            if (_details.Remove(key, out var removed))
            {
                _cachedEntryCount = Math.Max(0, _cachedEntryCount - removed.Entries.Count);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _summaries.Clear();
            _details.Clear();
            _sessionFailures.Clear();
            _detailFifo.Clear();
            _cachedEntryCount = 0;
        }
    }

    public VpkReaderMetrics GetMetrics()
    {
        lock (_gate)
        {
            return new VpkReaderMetrics
            {
                PhysicalOpens = Volatile.Read(ref _physicalOpens),
                ReadHits = _readHits,
                DetailHits = _detailHits,
                FailureShortCircuits = _failureShortCircuits,
                UnstableReadsSkipped = Volatile.Read(ref _unstableReadsSkipped),
                Evictions = _evictions,
                CachedFiles = _details.Count,
                CachedEntries = _cachedEntryCount,
                PeakCachedEntries = _peakCachedEntries,
            };
        }
    }

    public void Dispose() => Clear();

    private void StoreDetailsLocked(string key, (long Length, long LastWriteUtcTicks)? stat, IReadOnlyList<VpkEntryRef> entries)
    {
        var count = entries.Count;
        if (_maxCachedEntriesBudget <= 0 || count > _maxCachedEntriesBudget)
        {
            if (count > _maxCachedEntriesBudget)
            {
                _evictions++;
            }

            return;
        }

        if (_details.TryGetValue(key, out var existing))
        {
            _cachedEntryCount = Math.Max(0, _cachedEntryCount - existing.Entries.Count);
            _details.Remove(key);
        }

        while (_cachedEntryCount + count > _maxCachedEntriesBudget && _detailFifo.Count > 0)
        {
            var oldestKey = _detailFifo.Dequeue();
            if (_details.Remove(oldestKey, out var evicted))
            {
                _cachedEntryCount = Math.Max(0, _cachedEntryCount - evicted.Entries.Count);
                _evictions++;
            }
        }

        _details[key] = new CachedDetailsEntry(stat, entries);
        _detailFifo.Enqueue(key);
        _cachedEntryCount += count;
        if (_cachedEntryCount > _peakCachedEntries)
        {
            _peakCachedEntries = _cachedEntryCount;
        }
    }

    private static string NormalizeKey(string vpkPath)
    {
        try
        {
            return Path.GetFullPath(vpkPath);
        }
        catch
        {
            return vpkPath;
        }
    }

    private readonly record struct CachedSummaryEntry((long Length, long LastWriteUtcTicks)? Stat, VpkSummary Summary);
    private readonly record struct CachedDetailsEntry((long Length, long LastWriteUtcTicks)? Stat, IReadOnlyList<VpkEntryRef> Entries);
    private readonly record struct CachedFailureEntry((long Length, long LastWriteUtcTicks)? Stat, string Error);
}
