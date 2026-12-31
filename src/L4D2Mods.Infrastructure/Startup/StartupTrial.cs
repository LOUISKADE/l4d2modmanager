using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Infrastructure.Startup;

/// <summary>启动前快照里的一个文件。</summary>
public sealed record StartupFileEntry
{
    public required string RelativePath { get; init; }
    public long Bytes { get; init; }
    public DateTime MtimeUtc { get; init; }
}

/// <summary>
/// 游戏启动前的基线。启动后再拍一次，两者相减就是 R 实验要的证据。
/// </summary>
public sealed record StartupBaseline
{
    public required DateTimeOffset CapturedUtc { get; init; }
    public required string InstallRoot { get; init; }
    public required string GameDataRoot { get; init; }
    public string? BuildId { get; init; }
    public string? AddonListSha256 { get; init; }
    public int AddonListEntryCount { get; init; }
    public long WorkshopLogOffset { get; init; }
    public long ContentLogOffset { get; init; }
    public bool GameRunning { get; init; }
    public required IReadOnlyList<StartupFileEntry> Files { get; init; }
}

/// <summary>R 实验的判定档位。</summary>
public static class ReuseVerdict
{
    /// <summary>保留旧报告中的标识，文件时间与大小不能单独证明游戏复用了文件。</summary>
    public const string Reused = "r-reused";
    public const string Unchanged = "r-unchanged";

    /// <summary>内容大小变了：确实换过版本。</summary>
    public const string ContentChanged = "r-content-changed";

    /// <summary>只有 mtime 变、大小不变：可能重写同内容，或只是被触碰。</summary>
    public const string Rewritten = "r-rewritten";

    /// <summary>Steam 日志里出现了 550 的下载/更新记录。</summary>
    public const string SteamDownload = "r-steam-download";

    /// <summary>基线缺失或路径不可用。</summary>
    public const string Inconclusive = "r-inconclusive";
}

/// <summary>启动前后对照的结果。</summary>
public sealed record StartupComparisonResult
{
    public required DateTimeOffset BaselineUtc { get; init; }
    public required DateTimeOffset ComparedUtc { get; init; }
    public required int ElapsedSeconds { get; init; }
    public string? BuildIdBefore { get; init; }
    public string? BuildIdAfter { get; init; }
    public int FilesBefore { get; init; }
    public int FilesAfter { get; init; }
    public required IReadOnlyList<string> AddedFiles { get; init; }
    public required IReadOnlyList<string> RemovedFiles { get; init; }
    /// <summary>大小变化的文件（内容真的不同）。</summary>
    public required IReadOnlyList<string> SizeChangedFiles { get; init; }
    /// <summary>只有修改时间变化的文件（大小相同）。</summary>
    public required IReadOnlyList<string> TimeOnlyChangedFiles { get; init; }
    public string? AddonListBefore { get; init; }
    public string? AddonListAfter { get; init; }
    /// <summary>观察期内 Steam 日志里与目标 AppID 相关的新行。</summary>
    public required IReadOnlyList<WorkshopLogEvent> NewWorkshopLogEvents { get; init; }
    public required IReadOnlyList<string> SteamDownloadLines { get; init; }
    public required string Verdict { get; init; }
    public required string VerdictNote { get; init; }
    public required IReadOnlyList<string> Diagnostics { get; init; }
}

/// <summary>
/// R 实验（游戏是否复用已准备好的文件）的执行器。
///
/// 背景：本机 `content_log.txt` 里 **AppID 550 的 `Workshop update` 记录为 0 条** ——
/// L4D2 的工坊内容不走 Steam 标准 workshop 管线，而是直接落在 `left4dead2\addons\workshop\`。
/// 所以「Steam 有没有重下工坊正文」不能靠 `Workshop update changed` 判断，
/// 只能靠**文件层的前后对比**，辅以 `workshop_log.txt` 的订阅/加载事件。
///
/// 用法：启动前拍一次基线，玩完退出后再拍一次对照。
/// </summary>
public sealed class StartupTrial
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly WorkshopLogReader _logReader = new();

    public StartupBaseline Capture(
        GameInstallation installation,
        string? steamRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var files = new List<StartupFileEntry>();

        if (Directory.Exists(installation.AddonsRoot))
        {
            var infos = new DirectoryInfo(installation.AddonsRoot)
                .GetFiles("*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                });

            foreach (var info in infos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(new StartupFileEntry
                {
                    RelativePath = Path.GetRelativePath(installation.AddonsRoot, info.FullName).Replace('\\', '/'),
                    Bytes = info.Length,
                    MtimeUtc = info.LastWriteTimeUtc,
                });
            }
        }

        var addonList = new Configuration.AddonListReader().Read(installation.AddonListPath);

        return new StartupBaseline
        {
            CapturedUtc = DateTimeOffset.UtcNow,
            InstallRoot = installation.InstallRoot,
            GameDataRoot = installation.GameDataRoot,
            BuildId = installation.BuildId,
            AddonListSha256 = addonList.Exists ? addonList.Sha256 : null,
            AddonListEntryCount = addonList.Entries.Count,
            WorkshopLogOffset = OffsetOf(steamRoot, "workshop_log.txt"),
            ContentLogOffset = OffsetOf(steamRoot, "content_log.txt"),
            GameRunning = !SteamLocator.IsGameConfirmedStopped(), // 无法确认退出时也提示退出后重试。
            Files = files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    public StartupComparisonResult Compare(
        GameInstallation installation,
        string? steamRoot,
        StartupBaseline baseline,
        int appId = 550,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (string.IsNullOrWhiteSpace(baseline.InstallRoot) ||
            !string.Equals(GameInstallation.NormalizeInstallRoot(baseline.InstallRoot),
                GameInstallation.NormalizeInstallRoot(installation.InstallRoot), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("基线来自其他安装目录，请为当前目录重新拍摄基线。");
        var diagnostics = new List<string>();
        var now = Capture(installation, steamRoot, cancellationToken);

        var before = baseline.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var after = now.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);

        var added = after.Keys.Except(before.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        var removed = before.Keys.Except(after.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        var sizeChanged = new List<string>();
        var timeOnly = new List<string>();

        foreach (var (path, afterEntry) in after)
        {
            if (!before.TryGetValue(path, out var beforeEntry))
            {
                continue;
            }

            if (beforeEntry.Bytes != afterEntry.Bytes)
            {
                sizeChanged.Add(path);
            }
            else if (beforeEntry.MtimeUtc != afterEntry.MtimeUtc)
            {
                timeOnly.Add(path);
            }
        }

        sizeChanged.Sort(StringComparer.OrdinalIgnoreCase);
        timeOnly.Sort(StringComparer.OrdinalIgnoreCase);

        // workshop_log：从基线偏移往后读
        var newEvents = Array.Empty<WorkshopLogEvent>();
        if (!string.IsNullOrWhiteSpace(steamRoot))
        {
            var logPath = WorkshopLogReader.ResolveDefaultLogPath(steamRoot);
            var (events, _) = _logReader.ReadFromOffset(logPath, baseline.WorkshopLogOffset, appId, cancellationToken);
            newEvents = events.ToArray();
        }
        else
        {
            diagnostics.Add("未提供 Steam 根目录，日志层缺席。");
        }

        // content_log：找 550 的下载/更新行（L4D2 通常没有 Workshop update，这里仍留作证据）
        var downloadLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(steamRoot))
        {
            downloadLines.AddRange(ReadDownloadLines(steamRoot, baseline.ContentLogOffset, appId));
        }

        if (baseline.BuildId is not null && now.BuildId is not null && baseline.BuildId != now.BuildId)
        {
            diagnostics.Add($"游戏 build 变了：{baseline.BuildId} → {now.BuildId}（期间 Steam 更新了本体）。");
        }

        var verdict = Decide(added, removed, sizeChanged, timeOnly, downloadLines, before.Count);
        var note = Explain(verdict, added, removed, sizeChanged, timeOnly, downloadLines, newEvents);

        return new StartupComparisonResult
        {
            BaselineUtc = baseline.CapturedUtc,
            ComparedUtc = now.CapturedUtc,
            ElapsedSeconds = (int)(now.CapturedUtc - baseline.CapturedUtc).TotalSeconds,
            BuildIdBefore = baseline.BuildId,
            BuildIdAfter = now.BuildId,
            FilesBefore = baseline.Files.Count,
            FilesAfter = now.Files.Count,
            AddedFiles = added,
            RemovedFiles = removed,
            SizeChangedFiles = sizeChanged,
            TimeOnlyChangedFiles = timeOnly,
            AddonListBefore = baseline.AddonListSha256,
            AddonListAfter = now.AddonListSha256,
            NewWorkshopLogEvents = newEvents,
            SteamDownloadLines = downloadLines,
            Verdict = verdict,
            VerdictNote = note,
            Diagnostics = diagnostics,
        };
    }

    private static string Decide(
        IReadOnlyList<string> added,
        IReadOnlyList<string> removed,
        IReadOnlyList<string> sizeChanged,
        IReadOnlyList<string> timeOnly,
        IReadOnlyList<string> downloadLines,
        int baselineCount)
    {
        if (downloadLines.Count > 0)
        {
            return ReuseVerdict.SteamDownload;
        }

        if (sizeChanged.Count > 0 || added.Count > 0 || removed.Count > 0)
        {
            return ReuseVerdict.ContentChanged;
        }

        if (timeOnly.Count > 0)
        {
            return ReuseVerdict.Rewritten;
        }

        return baselineCount == 0 ? ReuseVerdict.Inconclusive : ReuseVerdict.Unchanged;
    }

    private static string Explain(
        string verdict,
        IReadOnlyList<string> added,
        IReadOnlyList<string> removed,
        IReadOnlyList<string> sizeChanged,
        IReadOnlyList<string> timeOnly,
        IReadOnlyList<string> downloadLines,
        IReadOnlyList<WorkshopLogEvent> newEvents)
    {
        return verdict switch
        {
            ReuseVerdict.Inconclusive => "没有可比较的 VPK，无法判断是否复用。",
            ReuseVerdict.Unchanged =>
                $"前后两次检查的 VPK 大小和修改时间相同，workshop_log 新增 {newEvents.Count} 条订阅事件。" +
                "仅凭这些记录无法确认游戏是否启动、加载或重新下载了文件。",

            ReuseVerdict.ContentChanged =>
                $"VPK 文件有变化，新增 {added.Count}、移除 {removed.Count}、大小变化 {sizeChanged.Count}。" +
                "这些变化可能来自订阅调整或作者更新，请核对具体条目后再判断是否重下。",

            ReuseVerdict.Rewritten =>
                $"{timeOnly.Count} 个文件大小没变但修改时间变了。" +
                "可能是重写同内容，也可能只是被 Steam 触碰。单独看不足以判定重下，" +
                "建议用 --verify 索引对比目录摘要确认。",

            ReuseVerdict.SteamDownload =>
                $"content_log 里出现 {downloadLines.Count} 条与 AppID 相关的新下载/更新记录。" +
                "注意：L4D2 的工坊内容不走 Steam 标准 workshop 管线，" +
                "这些记录更可能是游戏本体更新，需要逐条确认是否涉及工坊。",

            _ => "无法判定。",
        };
    }

    /// <summary>从 content_log 的偏移往后找与目标 AppID 相关的下载/更新行。</summary>
    private static IReadOnlyList<string> ReadDownloadLines(string steamRoot, long offset, int appId)
    {
        var path = Path.Combine(steamRoot, "logs", "content_log.txt");
        if (!File.Exists(path))
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < offset)
            {
                offset = 0;
            }

            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!line.Contains($"AppID {appId} ", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.Contains("Downloading", StringComparison.Ordinal)
                    || line.Contains("update started", StringComparison.Ordinal)
                    || line.Contains("App update changed", StringComparison.Ordinal)
                    || line.Contains("Workshop update changed", StringComparison.Ordinal))
                {
                    result.Add(line);
                }
            }
        }
        catch
        {
            // 读不到就当没有，调用方会给出 inconclusive/说明
        }

        return result;
    }

    private static long OffsetOf(string? steamRoot, string fileName)
    {
        if (string.IsNullOrWhiteSpace(steamRoot))
        {
            return 0;
        }

        var path = Path.Combine(steamRoot, "logs", fileName);
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
}
