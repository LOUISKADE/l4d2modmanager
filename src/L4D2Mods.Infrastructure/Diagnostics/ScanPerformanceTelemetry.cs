using System.Globalization;

namespace L4D2Mods.Infrastructure.Diagnostics;

/// <summary>
/// C1 扫描与分析链路轻量阶段计时与缓存诊断快照。
/// 默认输出严格脱敏：仅含耗时、计数与状态标志，绝不输出 Steam 账号、完整本地路径或 MOD 名称/内容。
/// </summary>
public sealed record ScanPerformanceTelemetry
{
    public double ProbeMs { get; init; }
    public double DiscoverMs { get; init; }
    public double IndexMs { get; init; }
    public double EffectAnalysisMs { get; init; }
    public double LobbyClassifyMs { get; init; }
    public double ConflictAnalyzeMs { get; init; }
    public double ConflictGroupMs { get; init; }
    public double UiCommitMs { get; init; }
    public double TotalMs { get; init; }

    public int DiscoveryEnumerations { get; init; }
    public bool LocalSourceComplete { get; init; }
    public bool WorkshopSourceComplete { get; init; }

    public int TotalMods { get; init; }
    public int AnalyzedMods { get; init; }
    public int SkippedMods { get; init; }

    public int IndexReused { get; init; }
    public int IndexRebuilt { get; init; }
    public int DigestVerified { get; init; }
    public int DigestMismatched { get; init; }

    public int PhysicalVpkOpens { get; init; }
    public int CacheReadHits { get; init; }
    public int CacheDetailHits { get; init; }
    public int CacheFailureShortCircuits { get; init; }
    public int CacheUnstableSkipped { get; init; }
    public int CacheEvictions { get; init; }
    public long PeakCachedEntries { get; init; }

    public int ConflictGroupCount { get; init; }
    public int Parallelism { get; init; } = 1;
    public bool IsReadOnlyMode { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>
    /// 生成面向默认诊断日志的脱敏摘要行：绝不含账号、完整路径或 MOD 名称/内容。
    /// </summary>
    public string FormatSanitizedSummary() => string.Create(
        CultureInfo.InvariantCulture,
        $"[perf] total={TotalMs:F1}ms (probe={ProbeMs:F1} discover={DiscoverMs:F1} index={IndexMs:F1} effects={EffectAnalysisMs:F1} lobby={LobbyClassifyMs:F1} conflict={ConflictAnalyzeMs:F1} group={ConflictGroupMs:F1} ui={UiCommitMs:F1}) | " +
        $"enum={DiscoveryEnumerations} srcOk={(LocalSourceComplete ? 1 : 0)}/{(WorkshopSourceComplete ? 1 : 0)} | " +
        $"vpk opens={PhysicalVpkOpens} rHit={CacheReadHits} dHit={CacheDetailHits} failShort={CacheFailureShortCircuits} unstable={CacheUnstableSkipped} evict={CacheEvictions} peakEntries={PeakCachedEntries} | " +
        $"idx reuse={IndexReused} rebuild={IndexRebuilt} verify={DigestVerified} mismatch={DigestMismatched} | " +
        $"mods={TotalMods} analyzed={AnalyzedMods} skipped={SkippedMods} groups={ConflictGroupCount} | " +
        $"par={Parallelism} ro={(IsReadOnlyMode ? 1 : 0)} cancel={(Cancelled ? 1 : 0)}");
}
