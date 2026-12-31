using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Infrastructure.Discovery;

/// <summary>
/// D 实验的结论档位。每一档都对应「下一步该做什么」，不允许含糊。
/// </summary>
public static class DiscoveryVerdict
{
    /// <summary>订阅总数增加且同时观察到新的可读工坊包。</summary>
    public const string Confirmed = "d-confirmed";

    /// <summary>订阅列表变化，但没有同时观察到数量增加与可读的新工坊包。</summary>
    public const string ListOnly = "d-list-only";

    /// <summary>有新文件，但订阅列表没记录变化 —— 可能是已有条目的更新，或日志没来得及写。</summary>
    public const string FileOnly = "d-file-only";

    /// <summary>两者都没观察到。</summary>
    public const string NotObserved = "d-not-observed";

    /// <summary>缺少日志或目录，无法判定。</summary>
    public const string Inconclusive = "d-inconclusive";
}

/// <summary>一次 D 实验的结果。</summary>
public sealed record DiscoveryTrialResult
{
    public required DateTimeOffset StartedUtc { get; init; }

    public required DateTimeOffset EndedUtc { get; init; }

    public required int DurationSeconds { get; init; }

    public required int AppId { get; init; }

    public string? LogPath { get; init; }

    public long LogOffsetStart { get; init; }

    public long LogOffsetEnd { get; init; }

    /// <summary>观察开始时 Steam 记录的订阅条目数。</summary>
    public int? StartItemCount { get; init; }

    /// <summary>观察结束时 Steam 记录的订阅条目数。</summary>
    public int? EndItemCount { get; init; }

    /// <summary>L1：观察期内新增的日志事件（只含目标 AppID）。</summary>
    public IReadOnlyList<WorkshopLogEvent> SubscriptionEvents { get; init; } = Array.Empty<WorkshopLogEvent>();

    /// <summary>L1：其中的「订阅列表变化」事件。</summary>
    public int SubscriptionChangeCount { get; init; }

    /// <summary>L3：观察期内新出现的文件。</summary>
    public IReadOnlyList<string> NewFiles { get; init; } = Array.Empty<string>();

    /// <summary>L3：其中已完成落盘稳定的数量。</summary>
    public int StabilizedFiles { get; init; }

    public required string Verdict { get; init; }

    public required string VerdictNote { get; init; }

    public string? WatchJsonlPath { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 把 L1（Steam 工坊日志的订阅列表变化）与 L3（addons/workshop 文件落盘）
/// 放在同一条时间轴上观察，一次运行直接给出 D 的结论。
///
/// 为什么需要它：分别跑 <c>logfeed</c> 和 <c>watch</c> 时，
/// 「订阅变了吗」「文件来了吗」「谁先谁后」要人工对两个输出；
/// 而这三件事恰好是 D 实验的全部内容。
/// </summary>
public sealed class DiscoveryTrial
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly WorkshopLogReader _logReader;

    public DiscoveryTrial(WorkshopLogReader? logReader = null)
    {
        _logReader = logReader ?? new WorkshopLogReader();
    }

    public async Task<DiscoveryTrialResult> RunAsync(
        GameInstallation installation,
        string? steamRoot,
        string watchJsonlPath,
        TimeSpan duration,
        TimeSpan pollInterval,
        int appId = 550,
        Action<string>? live = null,
        CancellationToken externalToken = default)
    {
        var diagnostics = new List<string>();
        var startedUtc = DateTimeOffset.UtcNow;

        var logPath = string.IsNullOrWhiteSpace(steamRoot)
            ? null
            : WorkshopLogReader.ResolveDefaultLogPath(steamRoot);

        int? startCount = null;
        long logOffset = 0;

        if (logPath is not null && File.Exists(logPath))
        {
            // 基线条数和偏移来自同一次读取，避免跳过读取结束后追加的内容或半行。
            var initial = _logReader.ReadFromOffset(logPath, 0, appId, externalToken);
            startCount = initial.Events.LastOrDefault(e => e.ItemCount.HasValue)?.ItemCount;
            logOffset = initial.NewOffset;
            diagnostics.Add($"L1 起点：偏移 {logOffset} 字节，Steam 记录的订阅条目数 {startCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(未知)"}");
        }
        else
        {
            diagnostics.Add(logPath is null
                ? "未提供 Steam 根目录，L1 观测缺席。"
                : $"工坊日志不存在：{logPath}；L1 观测缺席。");
        }

        var startLogOffset = logOffset;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(duration);

        var watcher = new AddonWatcher(installation, watchJsonlPath, TimeSpan.FromSeconds(5))
        {
            Live = live,
        };

        var watchTask = watcher.RunAsync(cts.Token);

        var newEvents = new List<WorkshopLogEvent>();

        while (!cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollInterval, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // 到达观察时限时，同文件监听器一起补齐最后一个轮询间隔。
                if (externalToken.IsCancellationRequested) break;
            }

            if (logPath is null)
            {
                continue;
            }

            var (events, newOffset) = _logReader.ReadFromOffset(logPath, logOffset, appId, CancellationToken.None);
            logOffset = newOffset;

            foreach (var e in events)
            {
                newEvents.Add(e);
                if (e.Kind == "changed")
                {
                    live?.Invoke($"[L1] {e.Timestamp:HH:mm:ss} 订阅列表变化 → {e.ItemCount} 项");
                }
            }
        }

        var summary = await watchTask.ConfigureAwait(false);
        var endedUtc = DateTimeOffset.UtcNow;

        var changedEvents = newEvents.Where(e => e.Kind == "changed").ToList();
        var endCount = newEvents.LastOrDefault(e => e.ItemCount.HasValue)?.ItemCount ?? startCount;

        var newPackage = endCount > startCount && changedEvents.Count > 0 &&
            summary.NewStableWorkshopPackages.Any(path => IsReadablePackage(installation, path));
        var verdict = Decide(logPath is not null && File.Exists(logPath), changedEvents.Count,
            summary.CreatedPaths.Count, newPackage);
        var note = Explain(verdict, changedEvents, summary, startCount, endCount);

        return new DiscoveryTrialResult
        {
            StartedUtc = startedUtc,
            EndedUtc = endedUtc,
            DurationSeconds = (int)(endedUtc - startedUtc).TotalSeconds,
            AppId = appId,
            LogPath = logPath,
            LogOffsetStart = startLogOffset,
            LogOffsetEnd = logOffset,
            StartItemCount = startCount,
            EndItemCount = endCount,
            SubscriptionEvents = newEvents,
            SubscriptionChangeCount = changedEvents.Count,
            NewFiles = summary.CreatedPaths,
            StabilizedFiles = summary.StableCount,
            Verdict = verdict,
            VerdictNote = note,
            WatchJsonlPath = summary.OutputPath,
            Diagnostics = diagnostics,
        };
    }

    private static bool IsReadablePackage(GameInstallation installation, string relative)
    {
        var stem = Path.GetFileNameWithoutExtension(relative);
        var id = stem.EndsWith("_dir", StringComparison.OrdinalIgnoreCase) ? stem[..^4] : stem;
        if (id.Length == 0 || !id.All(char.IsAsciiDigit)) return false;
        try
        {
            var state = new PrefetchInspector().Inspect(installation, id);
            return state.Status == "present" && string.Equals(state.PrimaryPath,
                Path.Combine(installation.AddonsRoot, relative.Replace('/', Path.DirectorySeparatorChar)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Decide(bool logAvailable, int changeCount, int newFileCount, bool newPackage)
    {
        if (!logAvailable)
        {
            // 没有 L1 时只能凭 L3；这不足以判定 D。
            return newFileCount > 0 ? DiscoveryVerdict.FileOnly : DiscoveryVerdict.Inconclusive;
        }

        if (newPackage)
        {
            return DiscoveryVerdict.Confirmed;
        }

        if (changeCount > 0)
        {
            return DiscoveryVerdict.ListOnly;
        }

        if (newFileCount > 0)
        {
            return DiscoveryVerdict.FileOnly;
        }

        return DiscoveryVerdict.NotObserved;
    }

    private static string Explain(
        string verdict,
        IReadOnlyList<WorkshopLogEvent> changes,
        WatchSummary summary,
        int? startCount,
        int? endCount)
    {
        return verdict switch
        {
            DiscoveryVerdict.Confirmed =>
                $"订阅列表变化 {changes.Count} 次（{startCount} → {changes[^1].ItemCount} 项），" +
                "同期发现新的可读工坊 VPK。日志只有总数，无法确认具体订阅与文件的对应关系。",

            DiscoveryVerdict.ListOnly =>
                $"订阅列表变化 {changes.Count} 次，未能同时确认订阅数增加和新的可读工坊 VPK。" +
                "无法判断具体条目的下载进度。延长观察或检查 Steam 下载队列。",

            DiscoveryVerdict.FileOnly =>
                $"出现 {summary.CreatedPaths.Count} 个新文件，但日志里没有订阅列表变化。" +
                "可能是已有条目的作者更新，或日志尚未刷写。不要据此判定 D 成立。",

            DiscoveryVerdict.NotObserved =>
                "观察期内既没有订阅列表变化，也没有新文件。" +
                "若确实执行了订阅动作，先确认 Steam 已登录且在线；否则这段观察只能记为「未观察到」。",

            _ => "缺少工坊日志，无法判定 D。请用 --steam-root 指定 Steam 根目录。",
        };
    }

    public static string Serialize(DiscoveryTrialResult result) =>
        JsonSerializer.Serialize(result, JsonOptions);
}
