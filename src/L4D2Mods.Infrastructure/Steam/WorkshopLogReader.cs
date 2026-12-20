using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace L4D2Mods.Infrastructure.Steam;

/// <summary>
/// Steam 工坊日志（<c>Steam\logs\workshop_log.txt</c>）里的一个事件。
///
/// 这个日志比 VPK 落盘早得多：Steam 会周期性拉取订阅列表，
/// 无论游戏是否运行。对 D 实验（发现订阅）它是「更早、更可靠」的观测点。
/// </summary>
public sealed record WorkshopLogEvent
{
    public required DateTimeOffset Timestamp { get; init; }

    public required int AppId { get; init; }

    /// <summary>request / changed / unchanged / loaded / skipped / other。</summary>
    public required string Kind { get; init; }

    /// <summary>订阅条目总数；只有 changed / unchanged 带。</summary>
    public int? ItemCount { get; init; }

    /// <summary>日志里记录的 update time / cache update time（Unix 秒）。</summary>
    public long? UpdateTime { get; init; }

    /// <summary>loaded 事件：工坊目录与已装/需要的数量。</summary>
    public string? WorkshopPath { get; init; }

    public int? InstalledCount { get; init; }

    public int? NeededCount { get; init; }

    public required int LineNumber { get; init; }

    public required string RawLine { get; init; }
}

/// <summary>一次日志读取的结果。</summary>
public sealed record WorkshopLogScan
{
    public required string LogPath { get; init; }

    public required bool Exists { get; init; }

    public long? FileLength { get; init; }

    public DateTimeOffset? LastWriteUtc { get; init; }

    public required int AppId { get; init; }

    public required IReadOnlyList<WorkshopLogEvent> Events { get; init; }

    /// <summary>本 AppID 的订阅条目数的最后一次观测。</summary>
    public int? LastKnownItemCount { get; init; }

    public DateTimeOffset? LastChangeUtc { get; init; }

    public int? LastChangeItemCount { get; init; }

    /// <summary>读取过程中的问题（编码、文件被占用等）。</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// 解析 Steam 工坊日志。只读，不修改任何文件。
///
/// 已观测到的真实句式（2026-11-25，本机 Steam）：
/// <code>
/// [2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 1795532043)
/// [2026-11-24 23:38:54] [AppID 550] Subscribed items did not change. Number of items: 91 (cache update time: 1795534734)
/// [2026-11-24 17:39:21] [AppID 550] Requesting updated subscription list
/// [2026-11-24 17:38:51] [AppID 550] Loaded workshop items in "C:\...\steamapps\workshop" (0 installed, 0 needed)
/// [2026-11-24 23:38:54] [AppID 985] Skipping subscription list update. Last updated less than a day ago ( 1 < 2 ).
/// </code>
/// 句式可能随 Steam 版本变化，因此解析失败一律降级为 <c>other</c> 并保留原文。
/// </summary>
public sealed class WorkshopLogReader
{
    private static readonly Regex LineRegex = new(
        @"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]\s+\[AppID\s+(?<app>\d+)\]\s+(?<rest>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex ChangedRegex = new(
        @"^Subscribed items changed\.\s*Number of items:\s*(?<n>\d+)\s*\((?:update time:\s*)?(?<u>\d+)?\)?",
        RegexOptions.Compiled);

    private static readonly Regex UnchangedRegex = new(
        @"^Subscribed items did not change\.\s*Number of items:\s*(?<n>\d+)\s*\(cache update time:\s*(?<u>\d+)\)",
        RegexOptions.Compiled);

    private static readonly Regex LoadedRegex = new(
        @"^Loaded workshop items in ""(?<path>[^""]+)""\s*\((?<installed>\d+)\s+installed,\s*(?<needed>\d+)\s+needed\)",
        RegexOptions.Compiled);

    /// <summary>Steam 默认安装位置下的日志路径。</summary>
    public static string ResolveDefaultLogPath(string steamRoot) =>
        Path.Combine(steamRoot, "logs", "workshop_log.txt");

    /// <summary>
    /// 读取并解析日志。
    /// </summary>
    /// <param name="maxLines">只取最后 N 行（0 或负数表示全读）。</param>
    /// <param name="since">只保留该时间之后的事件（本地时间）。</param>
    public WorkshopLogScan Scan(
        string logPath,
        int appId = 550,
        int maxLines = 0,
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(logPath))
        {
            return new WorkshopLogScan
            {
                LogPath = logPath,
                Exists = false,
                AppId = appId,
                Events = Array.Empty<WorkshopLogEvent>(),
            };
        }

        var fileInfo = new FileInfo(logPath);
        var events = new List<WorkshopLogEvent>();
        string? problem = null;

        try
        {
            var lines = maxLines > 0 ? ReadTail(logPath, maxLines) : File.ReadLines(logPath, Encoding.UTF8).ToList();
            var baseLine = 1;

            for (var i = 0; i < lines.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = lines[i];
                var parsed = ParseLine(line, baseLine + i, appId);
                if (parsed is null)
                {
                    continue;
                }

                if (since.HasValue && parsed.Timestamp < since.Value)
                {
                    continue;
                }

                events.Add(parsed);
            }
        }
        catch (Exception ex)
        {
            problem = $"{ex.GetType().Name}: {ex.Message}";
        }

        var changed = events.Where(e => e.Kind == "changed").OrderBy(e => e.Timestamp).ToList();
        var counts = events.Where(e => e.ItemCount.HasValue).OrderBy(e => e.Timestamp).ToList();

        return new WorkshopLogScan
        {
            LogPath = logPath,
            Exists = true,
            FileLength = fileInfo.Length,
            LastWriteUtc = fileInfo.LastWriteTimeUtc,
            AppId = appId,
            Events = events,
            LastKnownItemCount = counts.Count > 0 ? counts[^1].ItemCount : null,
            LastChangeUtc = changed.Count > 0 ? changed[^1].Timestamp : null,
            LastChangeItemCount = changed.Count > 0 ? changed[^1].ItemCount : null,
            Problem = problem,
        };
    }

    /// <summary>解析单行；不属于目标 AppID 或格式不符返回 null。</summary>
    public static WorkshopLogEvent? ParseLine(string line, int lineNumber, int appId)
    {
        var m = LineRegex.Match(line);
        if (!m.Success)
        {
            return null;
        }

        if (!int.TryParse(m.Groups["app"].Value, out var parsedApp) || parsedApp != appId)
        {
            return null;
        }

        if (!DateTime.TryParseExact(
                m.Groups["ts"].Value,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var timestamp))
        {
            return null;
        }

        var rest = m.Groups["rest"].Value.Trim();
        var ts = new DateTimeOffset(timestamp);

        var changed = ChangedRegex.Match(rest);
        if (changed.Success)
        {
            return new WorkshopLogEvent
            {
                Timestamp = ts,
                AppId = appId,
                Kind = "changed",
                ItemCount = int.TryParse(changed.Groups["n"].Value, out var n) ? n : null,
                UpdateTime = long.TryParse(changed.Groups["u"].Value, out var u) ? u : null,
                LineNumber = lineNumber,
                RawLine = line,
            };
        }

        var unchanged = UnchangedRegex.Match(rest);
        if (unchanged.Success)
        {
            return new WorkshopLogEvent
            {
                Timestamp = ts,
                AppId = appId,
                Kind = "unchanged",
                ItemCount = int.TryParse(unchanged.Groups["n"].Value, out var n) ? n : null,
                UpdateTime = long.TryParse(unchanged.Groups["u"].Value, out var u) ? u : null,
                LineNumber = lineNumber,
                RawLine = line,
            };
        }

        var loaded = LoadedRegex.Match(rest);
        if (loaded.Success)
        {
            return new WorkshopLogEvent
            {
                Timestamp = ts,
                AppId = appId,
                Kind = "loaded",
                WorkshopPath = loaded.Groups["path"].Value,
                InstalledCount = int.TryParse(loaded.Groups["installed"].Value, out var inst) ? inst : null,
                NeededCount = int.TryParse(loaded.Groups["needed"].Value, out var need) ? need : null,
                LineNumber = lineNumber,
                RawLine = line,
            };
        }

        var kind = rest switch
        {
            _ when rest.StartsWith("Requesting updated subscription list", StringComparison.Ordinal) => "request",
            _ when rest.StartsWith("Skipping subscription list update", StringComparison.Ordinal) => "skipped",
            _ => "other",
        };

        return new WorkshopLogEvent
        {
            Timestamp = ts,
            AppId = appId,
            Kind = kind,
            LineNumber = lineNumber,
            RawLine = line,
        };
    }

    /// <summary>
    /// 从给定的字节偏移往后读新行。用于「观察期间新增了什么」。
    /// 若文件比偏移还短（日志被轮转/清空），自动从头读。
    /// </summary>
    public (IReadOnlyList<WorkshopLogEvent> Events, long NewOffset) ReadFromOffset(
        string logPath,
        long offset,
        int appId,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(logPath))
        {
            return (Array.Empty<WorkshopLogEvent>(), offset);
        }

        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            if (stream.Length < offset)
            {
                // 轮转：文件变短了，从头来
                offset = 0;
            }

            stream.Seek(offset, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var events = new List<WorkshopLogEvent>();
            var lineNumber = 0;
            string? line;

            while ((line = reader.ReadLine()) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                var parsed = ParseLine(line, lineNumber, appId);
                if (parsed is not null)
                {
                    events.Add(parsed);
                }
            }

            return (events, stream.Position);
        }
        catch (Exception)
        {
            return (Array.Empty<WorkshopLogEvent>(), offset);
        }
    }

    /// <summary>只读文件尾部 N 行，避免把几十 MB 的日志整个读进内存。</summary>
    private static List<string> ReadTail(string path, int maxLines)
    {
        const int chunkSize = 64 * 1024;
        var result = new List<string>(maxLines);

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        if (length == 0)
        {
            return result;
        }

        var buffer = new byte[chunkSize];
        var position = length;
        var carry = new List<byte>();

        while (position > 0 && result.Count < maxLines)
        {
            var toRead = (int)Math.Min(chunkSize, position);
            position -= toRead;
            stream.Seek(position, SeekOrigin.Begin);
            var read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                break;
            }

            var chunk = new List<byte>(read + carry.Count);
            chunk.AddRange(buffer.Take(read));
            chunk.AddRange(carry);

            var lines = SplitLines(chunk, out var remainder);
            // 从后往前收集，凑够就停
            for (var i = lines.Count - 1; i >= 0 && result.Count < maxLines; i--)
            {
                result.Add(lines[i]);
            }

            carry = remainder;
        }

        if (carry.Count > 0 && result.Count < maxLines)
        {
            result.Add(Encoding.UTF8.GetString(carry.ToArray()));
        }

        result.Reverse();
        return result;
    }

    private static List<string> SplitLines(List<byte> data, out List<byte> remainder)
    {
        var lines = new List<string>();
        var start = 0;

        for (var i = 0; i < data.Count; i++)
        {
            if (data[i] != (byte)'\n')
            {
                continue;
            }

            var end = i;
            if (end > start && data[end - 1] == (byte)'\r')
            {
                end--;
            }

            lines.Add(Encoding.UTF8.GetString(data.GetRange(start, end - start).ToArray()));
            start = i + 1;
        }

        remainder = start < data.Count
            ? data.GetRange(start, data.Count - start)
            : new List<byte>();

        return lines;
    }
}
