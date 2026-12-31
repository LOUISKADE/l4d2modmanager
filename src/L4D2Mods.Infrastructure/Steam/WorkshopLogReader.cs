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

        long? length = null;
        DateTimeOffset? lastWrite = null;
        WorkshopLogEvent? lastChanged = null, lastCount = null;
        var events = new List<WorkshopLogEvent>();
        string? problem = null;

        try
        {
            using var stream = OpenLog(logPath);
            length = stream.Length;
            lastWrite = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            if (maxLines > 0) SeekTail(stream, maxLines, cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lineNumber = 0;
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parsed = ParseLine(line, ++lineNumber, appId);
                if (parsed is null)
                {
                    continue;
                }

                if (since.HasValue && parsed.Timestamp < since.Value)
                {
                    continue;
                }

                events.Add(parsed);
                if (parsed.Kind == "changed" && (lastChanged is null || parsed.Timestamp >= lastChanged.Timestamp))
                    lastChanged = parsed;
                if (parsed.ItemCount.HasValue && (lastCount is null || parsed.Timestamp >= lastCount.Timestamp))
                    lastCount = parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"{ex.GetType().Name}: {ex.Message}";
        }

        return new WorkshopLogScan
        {
            LogPath = logPath,
            Exists = true,
            FileLength = length,
            LastWriteUtc = lastWrite,
            AppId = appId,
            Events = events,
            LastKnownItemCount = lastCount?.ItemCount,
            LastChangeUtc = lastChanged?.Timestamp.ToUniversalTime(),
            LastChangeItemCount = lastChanged?.ItemCount,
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
    /// 只提交完整换行的 UTF-8 行（含 CRLF），未写完的尾行下次重读。若文件轮转变短，从头读。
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
            using var stream = OpenLog(logPath);

            var end = stream.Length;
            if (offset < 0 || end < offset) offset = 0;
            if (offset == end) return (Array.Empty<WorkshopLogEvent>(), offset);

            // 以本次打开的句柄长度为界，按字节记录换行位置，不使用 StreamReader 的预读位置。
            stream.Position = offset;
            var buffer = new byte[Math.Min(end - offset, 64 * 1024)];
            using var line = new MemoryStream();
            var events = new List<WorkshopLogEvent>();
            var lineNumber = 0;
            var committed = offset;
            while (stream.Position < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(end - stream.Position, buffer.Length);
                stream.ReadExactly(buffer, 0, count);
                var bytes = buffer.AsSpan(0, count);
                int newline;
                while ((newline = bytes.IndexOf((byte)'\n')) >= 0)
                {
                    line.Write(bytes[..newline]);
                    var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                    if (committed == 0) text = text.TrimStart('\uFEFF');
                    if (ParseLine(text, ++lineNumber, appId) is { } parsed) events.Add(parsed);
                    line.SetLength(0);
                    bytes = bytes[(newline + 1)..];
                    committed = stream.Position - bytes.Length;
                }
                line.Write(bytes);
            }
            return (events, committed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (Array.Empty<WorkshopLogEvent>(), offset);
        }
    }

    private static FileStream OpenLog(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // Walk backwards only to locate the first complete row. Decode forwards once, so
    // a block boundary cannot split a line or a multi-byte UTF-8 character.
    private static void SeekTail(FileStream stream, int maxLines, CancellationToken token)
    {
        const int chunkSize = 64 * 1024;
        var length = stream.Length;
        var position = length;
        var buffer = new byte[Math.Min(length, chunkSize)];
        while (position > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(position, chunkSize);
            position -= count;
            stream.Position = position;
            stream.ReadExactly(buffer, 0, count);
            for (var i = count - 1; i >= 0; i--)
            {
                if (buffer[i] != (byte)'\n' || position + i == length - 1) continue;
                if (--maxLines == 0)
                {
                    stream.Position = position + i + 1;
                    return;
                }
            }
        }
        stream.Position = 0;
    }
}
