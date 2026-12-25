using System.Diagnostics;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Conflicts;

namespace L4D2Mods.Desktop.Coordinators;

public enum ConflictRebuildOutcome
{
    Applied = 0,
    Cancelled = 1,
    Superseded = 2,
}

public delegate Task<IReadOnlyList<ConflictGroupData>> ConflictGroupingAsyncDelegate(
    ConflictReport report,
    IReadOnlyDictionary<string, OverrideRuleRecord>? activeOverridesByPath,
    IReadOnlySet<string>? ignoredConflictKeys,
    IReadOnlyDictionary<string, string>? displayNameByKey,
    CancellationToken cancellationToken);

public sealed record ConflictRebuildRequest
{
    public required ActiveConflictReportState ActiveReport { get; init; }
    public required Func<IReadOnlyList<OverrideRuleRecord>> LoadOverrideRules { get; init; }
    public required IReadOnlySet<string> IgnoredConflictKeys { get; init; }
    public required IReadOnlyDictionary<string, string> DisplayNameByKey { get; init; }
    public CampaignPartFamilyMap? CampaignFamilies { get; init; }
}

public sealed record ConflictRebuildResult
{
    public required ConflictRebuildOutcome Outcome { get; init; }
    public required long Generation { get; init; }
    public ActiveConflictReportState? ActiveReport { get; init; }
    public IReadOnlyList<ConflictGroupData> Groups { get; init; } = Array.Empty<ConflictGroupData>();
    public IReadOnlyDictionary<string, List<string>> ActionablePathsByMod { get; init; } = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    public int ActionableConflictCount { get; init; }
    public int CampaignPartOverlapCount { get; init; }
    public int ConflictModCount { get; init; }
    public double GroupElapsedMs { get; init; }
}

/// <summary>
/// C3 后台冲突分组与排序协调器（零 WPF 依赖，可直接单测）。
/// - 将规则读取、<see cref="ConflictGrouping.GroupConflictsAsync"/>、文案摘要与统计全部移出 UI 线程；
/// - 使用单调代数与取消令牌保证旧重建绝不覆盖新重建，切目录/清空时立即取消在途任务；
/// - 严格保留磁盘报告与草稿报告分离（按 <see cref="ActiveConflictReportState.PatchModEnabledInReport"/> 判定补丁生效）
///   以及模型/声音/贴图/逻辑资源类别隔离。
/// </summary>
public sealed class ConflictRebuildCoordinator : IDisposable
{
    private readonly ConflictGroupingAsyncDelegate? _customGroupConflictsAsync;
    private readonly object _gate = new();

    private CancellationTokenSource? _activeCts;
    private long _generation;
    private bool _disposed;

    public ConflictRebuildCoordinator(ConflictGroupingAsyncDelegate? groupConflictsAsync = null)
    {
        _customGroupConflictsAsync = groupConflictsAsync;
    }

    public long CurrentGeneration
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// 取消当前在途冲突重建并推进代数（用于清空快照、切目录或退出前清理）。
    /// </summary>
    public void CancelActive()
    {
        lock (_gate)
        {
            _generation++;
            CancelActiveLocked();
        }
    }

    /// <summary>
    /// 在后台线程基于不可变输入快照计算冲突分组、摘要、补丁状态、忽略状态与稳定排序。
    /// 调用方应在 UI 线程提前捕获 <paramref name="request"/> 中的不可变字典/集合快照。
    /// </summary>
    public async Task<ConflictRebuildResult> RebuildAsync(
        ConflictRebuildRequest request,
        CancellationToken externalCancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        long myGeneration;
        CancellationTokenSource cts;

        lock (_gate)
        {
            if (_disposed)
            {
                return new ConflictRebuildResult
                {
                    Outcome = ConflictRebuildOutcome.Cancelled,
                    Generation = _generation,
                };
            }

            CancelActiveLocked();
            myGeneration = ++_generation;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
            _activeCts = cts;
        }

        var token = cts.Token;
        var sw = Stopwatch.StartNew();

        try
        {
            // 将规则文件读取、补丁映射、分组排序与受冲突 MOD 统计全部放到后台线程执行，零阻塞 UI。
            var overrideMap = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var rules = request.LoadOverrideRules();
                return ConflictGrouping.BuildActiveOverrideMap(rules, request.ActiveReport.PatchModEnabledInReport);
            }, token).ConfigureAwait(false);

            var groups = _customGroupConflictsAsync is not null
                ? await _customGroupConflictsAsync(
                    request.ActiveReport.Report,
                    overrideMap,
                    request.IgnoredConflictKeys,
                    request.DisplayNameByKey,
                    token).ConfigureAwait(false)
                : await ConflictGrouping.GroupConflictsAsync(
                    request.ActiveReport.Report,
                    overrideMap,
                    request.IgnoredConflictKeys,
                    request.DisplayNameByKey,
                    token,
                    request.CampaignFamilies).ConfigureAwait(false);

            var (actionableCount, campaignOverlapCount, actionablePathsByMod) = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var actionable = 0;
                var campaignOverlaps = 0;
                for (var i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    if (g.IsCampaignPartOverlap)
                    {
                        campaignOverlaps++;
                    }

                    if (g.Providers.Count >= 2 && !g.IsBenign && !g.IsOverridden && !g.IsIgnored)
                    {
                        actionable++;
                    }
                }

                var pathsByMod = ConflictGrouping.BuildActionablePathsByMod(groups);
                return (actionable, campaignOverlaps, pathsByMod);
            }, token).ConfigureAwait(false);

            sw.Stop();

            lock (_gate)
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    return new ConflictRebuildResult
                    {
                        Outcome = ConflictRebuildOutcome.Cancelled,
                        Generation = myGeneration,
                        GroupElapsedMs = sw.Elapsed.TotalMilliseconds,
                    };
                }

                if (_generation != myGeneration)
                {
                    return new ConflictRebuildResult
                    {
                        Outcome = ConflictRebuildOutcome.Superseded,
                        Generation = myGeneration,
                        GroupElapsedMs = sw.Elapsed.TotalMilliseconds,
                    };
                }
            }

            return new ConflictRebuildResult
            {
                Outcome = ConflictRebuildOutcome.Applied,
                Generation = myGeneration,
                ActiveReport = request.ActiveReport,
                Groups = groups,
                ActionablePathsByMod = actionablePathsByMod,
                ActionableConflictCount = actionableCount,
                CampaignPartOverlapCount = campaignOverlapCount,
                ConflictModCount = actionablePathsByMod.Count,
                GroupElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            var superseded = false;
            lock (_gate)
            {
                superseded = !_disposed && _generation != myGeneration;
            }

            return new ConflictRebuildResult
            {
                Outcome = superseded ? ConflictRebuildOutcome.Superseded : ConflictRebuildOutcome.Cancelled,
                Generation = myGeneration,
                GroupElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                }
            }

            cts.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation++;
            CancelActiveLocked();
        }
    }

    private void CancelActiveLocked()
    {
        if (_activeCts is null)
        {
            return;
        }

        try
        {
            _activeCts.Cancel();
        }
        catch
        {
            // ignore
        }
    }
}
