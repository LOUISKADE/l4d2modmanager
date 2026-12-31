using System.Globalization;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Diagnostics;

public sealed record CrashSuspectMod
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<string> MatchedPaths { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<ResourceWarning> ResourceWarnings { get; init; } = [];
    public string? StatFingerprint { get; init; }
    [JsonIgnore] public string MatchedPathText => string.Join("\n", MatchedPaths ?? []);
}

public sealed record CrashDiagnosisReport
{
    public required string ReportId { get; init; }
    public required DateTimeOffset CapturedUtc { get; init; }
    public required bool IsAbnormalExit { get; init; }
    public int? ExitCode { get; init; }
    public double PeakWorkingSetMb { get; init; }
    public double PeakVirtualMemoryMb { get; init; }
    public double RunDurationSeconds { get; init; }
    public string? FaultingModule { get; init; }
    public string? FaultingExceptionCode { get; init; }
    public string? LatestMdmpPath { get; init; }
    public required string PrimaryCauseTitle { get; init; }
    public required string PrimaryCauseExplanation { get; init; }
    public required string SuggestedAction { get; init; }
    public required IReadOnlyList<CrashSuspectMod> SuspectMods { get; init; }
    public required IReadOnlyList<string> KeyErrorLines { get; init; }
    public required IReadOnlyList<string> ConsoleLogTail { get; init; }
    public bool IsConsoleSampled { get; init; }
    public required IReadOnlyList<string> EnabledModNames { get; init; }
    public string? ConsoleLogPath { get; init; }
    public string? InstallationRoot { get; init; }
}

/// <summary>
/// L4D2 崩溃与运行诊断分析器。
/// 1) 结合 console.log（官方 -condebug 参数生成）、Windows 事件日志故障 DLL、最新 .mdmp 与 32 位内存峰值；
/// 2) 将报错日志中的资源路径与本机 VPK 对照，列出待核对的资源提供者。
/// 3) 一键导出完整报错诊断包（.zip）与可直接发给朋友/AI 的脱敏摘要。
/// </summary>
public sealed class CrashAnalyzer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex ResourcePathRegex = new(
        @"\b((?:models|materials|sound|scripts|maps|missions|particles|resource)[\\/][a-zA-Z0-9_+\-/\.\\]+\.[a-zA-Z0-9]{2,5})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>匹配 L4D2 控制台裸材质路径告警，例如 <c>Material lemon2022/char/all_lance_base uses unknown shader ...</c>。</summary>
    private static readonly Regex BareMaterialPathRegex = new(
        @"\bMaterial\s+['""]?([a-zA-Z0-9_\-]+(?:[\\/][a-zA-Z0-9_\-\.]+)+)['""]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RejectedVpkRegex = new(
        @"^\s*Can't load malformed vpk\s+""([^""\r\n]+\.vpk)""(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private const int MaxTailReadBytes = 256 * 1024;
    private const int MaxSessionReadBytes = 2 * 1024 * 1024;

    private static readonly string[] ErrorKeywords =
    {
        "error", "failed", "missing", "overflow", "ed_alloc", "out of memory",
        "bad inline", "corrupt", "an error has occured", "script perf warning",
        "malformed vpk", "unknown particle system", "unknown shader", "can't load",
        "too many vertex format changes in frame", "requesting texture value from var",
        "cannot load", "couldn't load", "host_error", "engine error", "fatal",
        "exception", "crash", "invalid", "mismatch",
    };

    private readonly string _reportsDir;

    public CrashAnalyzer(string? reportsDirectory = null)
    {
        _reportsDir = reportsDirectory ?? DefaultReportsDirectory;
    }

    public static string DefaultReportsDirectory =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("crash-reports");

    public string LatestReportPath => Path.Combine(_reportsDir, "latest-report.json");

    public sealed record ConsoleCheckpoint(string Path, long Length, byte[] LastBytes);

    public static ConsoleCheckpoint? CaptureConsole(string gameDataRoot)
    {
        var path = Path.Combine(gameDataRoot, "console.log");
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = file.Length;
            var sample = new byte[(int)Math.Min(128, length)];
            file.Position = length - sample.Length;
            file.ReadExactly(sample);
            return new(path, length, sample);
        }
        catch (FileNotFoundException) { return new(path, 0, []); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public CrashDiagnosisReport Analyze(
        GameInstallation installation,
        int? exitCode,
        double peakWorkingSetMb,
        double peakVirtualMb,
        DateTimeOffset sessionStartUtc,
        TimeSpan runDuration,
        IReadOnlyDictionary<string, string>? titleByKey = null,
        ConsoleCheckpoint? consoleCheckpoint = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var consoleLogPath = Path.Combine(installation.GameDataRoot, "console.log");
        var gap = -1;
        var sessionLines = File.GetLastWriteTimeUtc(consoleLogPath) >= sessionStartUtc.UtcDateTime
            ? ReadSessionLines(consoleLogPath, consoleCheckpoint, out gap)
            : Array.Empty<string>();
        var tail = sessionLines.TakeLast(200).ToArray();
        var maps = new LoggedMapChecks();
        var keyErrors = ExtractKeyErrorLines(sessionLines, gap, maps);

        var (faultModule, faultException) = TryQueryWindowsCrashEvent(sessionStartUtc);
        var latestMdmp = FindRecentMdmp(installation.InstallRoot, sessionStartUtc);

        var abnormal = HasAbnormalEvidence(exitCode, latestMdmp, faultModule, keyErrors);
        peakWorkingSetMb = Math.Round(peakWorkingSetMb, 1);
        peakVirtualMb = Math.Round(peakVirtualMb, 1);

        // Successful script loads and search path listings are not evidence of a fault.
        var (suspects, enabledNames) = MatchSuspectMods(installation, keyErrors, titleByKey, maps);

        var (causeTitle, causeExplain, advice) = DiagnoseRootCause(
            exitCode, peakWorkingSetMb, peakVirtualMb, faultModule, faultException, keyErrors, suspects, latestMdmp, abnormal);

        var report = new CrashDiagnosisReport
        {
            ReportId = $"crash-{DateTime.Now:yyyyMMdd-HHmmss}",
            CapturedUtc = DateTimeOffset.UtcNow,
            IsAbnormalExit = abnormal,
            ExitCode = exitCode,
            PeakWorkingSetMb = peakWorkingSetMb,
            PeakVirtualMemoryMb = peakVirtualMb,
            RunDurationSeconds = Math.Round(runDuration.TotalSeconds, 1),
            FaultingModule = faultModule,
            FaultingExceptionCode = faultException,
            LatestMdmpPath = latestMdmp,
            PrimaryCauseTitle = causeTitle,
            PrimaryCauseExplanation = causeExplain,
            SuggestedAction = advice,
            SuspectMods = suspects,
            KeyErrorLines = keyErrors,
            ConsoleLogTail = tail,
            IsConsoleSampled = gap >= 0,
            EnabledModNames = enabledNames,
            ConsoleLogPath = File.Exists(consoleLogPath) ? consoleLogPath : null,
            InstallationRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot),
        };

        SaveLatest(report);
        return report;
    }

    public CrashDiagnosisReport? LoadLatest()
    {
        if (!File.Exists(LatestReportPath)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<CrashDiagnosisReport>(File.ReadAllText(LatestReportPath, Encoding.UTF8), JsonOptions);
            // Required JSON members can still be explicitly null. Validate before binding or export.
            if (saved?.SuspectMods is null || saved.KeyErrorLines is null || saved.ConsoleLogTail is null ||
                saved.EnabledModNames is null || saved.SuspectMods.Any(mod =>
                    mod?.MatchedPaths is null || mod.ResourceWarnings is null ||
                    string.IsNullOrWhiteSpace(mod.StableKey) || mod.DisplayName is null || mod.Reason is null))
                return null;
            return ConsistentDiagnosis(saved);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>默认只包含由固定枚举和数值构成的诊断信息。原始日志、名称与路径不参与序列化。</summary>
    public string FormatPlainTextSummary(CrashDiagnosisReport r, bool includePrivateDetails = false)
    {
        r = ConsistentDiagnosis(r);
        if (!includePrivateDetails) return ShareableDiagnosis.From(r).AsText();
        var sb = new StringBuilder(2048);
        sb.AppendLine("================ L4D2 崩溃与运行诊断报告 ================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"报告编号   : {r.ReportId}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"捕获时间   : {r.CapturedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.Append($"退出状态   : {(r.IsAbnormalExit ? "异常退出 / 崩溃" : "正常退出 / 手动体检")}");
        if (r.ExitCode is int code) sb.Append(CultureInfo.InvariantCulture, $" (ExitCode=0x{code:X8} / {code})");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"运行时长   : {r.RunDurationSeconds:F0} 秒");
        sb.AppendLine(CultureInfo.InvariantCulture, $"内存峰值   : 物理 {r.PeakWorkingSetMb:F0} MB / 虚拟 {r.PeakVirtualMemoryMb:F0} MB（32位进程上限约 3200 MB）");
        if (!string.IsNullOrWhiteSpace(r.FaultingModule))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"故障模块   : {r.FaultingModule} ({r.FaultingExceptionCode ?? "-"})");
        }
        if (!string.IsNullOrWhiteSpace(r.LatestMdmpPath))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"崩溃转储   : {Path.GetFileName(r.LatestMdmpPath)}");
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"【初步结论】 {r.PrimaryCauseTitle}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"【原因分析】 {r.PrimaryCauseExplanation}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"【建议操作】 {r.SuggestedAction}");

        if (r.SuspectMods.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"【反查到的嫌疑 MOD ({r.SuspectMods.Count} 个)】");
            foreach (var s in r.SuspectMods)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {s.DisplayName} [{s.StableKey}]");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    证据：{s.Reason}（涉及：{string.Join(", ", s.MatchedPaths.Take(3))}）");
            }
        }

        if (r.KeyErrorLines.Count > 0)
        {
            sb.AppendLine();
            if (r.IsConsoleSampled) sb.AppendLine("日志已分段取样。条数仅代表已读取的部分。");
            sb.AppendLine(CultureInfo.InvariantCulture, $"【console.log 关键报错行 (最近 {Math.Min(25, r.KeyErrorLines.Count)} 条)】");
            foreach (var line in r.KeyErrorLines.TakeLast(25))
            {
                sb.AppendLine("  " + line);
            }
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"【本次启用的 MOD 共 {r.EnabledModNames.Count} 项】");
        foreach (var name in r.EnabledModNames.Take(40))
        {
            sb.AppendLine("  • " + name);
        }
        if (r.EnabledModNames.Count > 40)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  … 其余 {r.EnabledModNames.Count - 40} 项见压缩包内 03-enabled-mods.txt");
        }

        return sb.ToString();
    }

    /// <summary>仅显式选择完整模式时写出本机路径、MOD 名称及原始日志。</summary>
    public void ExportReportZip(CrashDiagnosisReport report, string outputZipPath, bool includePrivateDetails = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        report = ConsistentDiagnosis(report);
        if (!string.Equals(Path.GetExtension(outputZipPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("诊断文件只能另存为 ZIP。");
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = outputZipPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                WriteZipText(zip, "00-崩溃诊断摘要.txt", FormatPlainTextSummary(report, includePrivateDetails));
                if (includePrivateDetails)
                {
                    WriteZipText(zip, "01-report.json", JsonSerializer.Serialize(report, JsonOptions));
                    WriteZipText(zip, "02-console-tail.log", string.Join(System.Environment.NewLine, report.ConsoleLogTail));
                    WriteZipText(zip, "03-enabled-mods.txt", string.Join(System.Environment.NewLine, report.EnabledModNames));
                }
                else
                {
                    WriteZipText(zip, "01-report.json", JsonSerializer.Serialize(ShareableDiagnosis.From(report), JsonOptions));
                }
            }

            File.Move(temp, outputZipPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }

            throw;
        }
    }

    public const string MemoryWarningTitle = "内存压力提示";
    private const string Marker = @"\b(?:engine\s+error|host_error|ed_alloc)\b";
    private const RegexOptions MarkerOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex EngineMarker = new(Marker, MarkerOptions);
    // Printed cvar settings and resource paths can contain "consistency" on successful runs.
    private const string DisconnectPrefix = @"^\s*(?:(?:Disconnect(?:ed)?|Host_Error|Error)\s*:\s*)?";
    private const string ConsistencyFile = @"Server is enforcing consistency for (?:this |the )?file\b";
    private static readonly Regex ConsistencyFailure = new(
        DisconnectPrefix + "(?:" + ConsistencyFile + @"|(?:sv_)?consistency(?: check)? (?:failed|failure|violation)\b)",
        MarkerOptions);
    private static readonly Regex ConsistencyFileHeader = new(DisconnectPrefix + ConsistencyFile + @"\s*:\s*$", MarkerOptions);
    // Restrict numeric counts and suffixes to complete statements. Neither a timestamp
    // ending in ".0" nor "Host_Error: not found: map.bsp" negates an engine error.
    private const string StatementEnd = @"\s*(?:$|[.!;,|](?:\s|$))";
    private static readonly Regex NegatedMarker = new(
        @"\b(?:no|without|zero|not(?:\s+an?)?)\s+" + Marker + "|" +
        @"^\s*0\s+" + Marker + @"(?:\s+(?:detected|found|reported))?" + StatementEnd + "|" +
        Marker + @"(?:\s+|:\s*)(?:none|0|not\s+(?:detected|found|reported|present))" + StatementEnd, MarkerOptions);

    // Remove only the negated phrase. A separate real error on that line remains evidence.
    private static string Evidence(string line) => NegatedMarker.Replace(line, "");
    private static bool HasEngineFailure(IReadOnlyList<string> lines) =>
        lines.Any(line => EngineMarker.IsMatch(Evidence(line)));

    private static bool HasAbnormalEvidence(int? exitCode, string? dump, string? module, IReadOnlyList<string> errors) =>
        exitCode is not null and not 0 || !string.IsNullOrWhiteSpace(dump)
        || !string.IsNullOrWhiteSpace(module) || HasEngineFailure(errors);

    // Old reports can have a fatal status with a nonfatal summary. Repair the presentation
    // only; never rewrite the user's saved report or the original lines.
    public static CrashDiagnosisReport ConsistentDiagnosis(CrashDiagnosisReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var errors = report.KeyErrorLines ?? [];
        var abnormal = HasAbnormalEvidence(report.ExitCode, report.LatestMdmpPath, report.FaultingModule, errors)
            || (report.IsAbnormalExit && !errors.Any(line => NegatedMarker.IsMatch(line)));
        var conflict = abnormal
            ? report.PrimaryCauseTitle is "游戏正常退出（发现非致命资源告警）" or "未检测到致命崩溃特征" or MemoryWarningTitle
            : report.PrimaryCauseTitle is "32 位进程内存耗尽闪退 (OOM)" or "3D 模型渲染异常 (studiorender.dll)" or "模型文件数据异常"
                or "游戏引擎报错，异常退出" or "地图实体数超出引擎上限 (ED_Alloc)";
        conflict |= report.PrimaryCauseTitle == "3D 模型渲染异常 (studiorender.dll)" &&
            !string.Equals(report.FaultingModule, "studiorender.dll", StringComparison.OrdinalIgnoreCase);
        conflict |= report.PrimaryCauseTitle == "联机一致性校验未通过 (sv_consistency)" &&
            !errors.Any(line => ConsistencyFailure.IsMatch(line));
        // Old advice selected the first provider by path count, regardless of the fault.
        conflict |= report.SuggestedAction is { } advice &&
            (advice.StartsWith("优先停用嫌疑 MOD「", StringComparison.Ordinal) ||
             advice.StartsWith("优先停用嫌疑脚本 MOD「", StringComparison.Ordinal) ||
             advice.StartsWith("停用被服务器拒绝的 MOD「", StringComparison.Ordinal) ||
             advice.StartsWith("日志尾部指向嫌疑 MOD「", StringComparison.Ordinal));
        if (abnormal == report.IsAbnormalExit && !conflict) return report;
        var result = DiagnoseRootCause(report.ExitCode, report.PeakWorkingSetMb, report.PeakVirtualMemoryMb,
            report.FaultingModule, report.FaultingExceptionCode, errors, report.SuspectMods ?? [],
            report.LatestMdmpPath, abnormal);
        return report with { IsAbnormalExit = abnormal, PrimaryCauseTitle = result.Title,
            PrimaryCauseExplanation = result.Explanation, SuggestedAction = result.Advice };
    }

    internal static (string Title, string Explanation, string Advice) DiagnoseRootCause(
        int? exitCode,
        double peakWorkingSetMb,
        double peakVirtualMb,
        string? faultModule,
        string? faultException,
        IReadOnlyList<string> keyErrors,
        IReadOnlyList<CrashSuspectMod> suspects,
        string? latestMdmp) =>
        DiagnoseRootCause(
            exitCode,
            peakWorkingSetMb,
            peakVirtualMb,
            faultModule,
            faultException,
            keyErrors,
            suspects,
            latestMdmp,
            isAbnormalExit: HasAbnormalEvidence(exitCode, latestMdmp, faultModule, keyErrors));

    internal static (string Title, string Explanation, string Advice) DiagnoseRootCause(
        int? exitCode,
        double peakWorkingSetMb,
        double peakVirtualMb,
        string? faultModule,
        string? faultException,
        IReadOnlyList<string> keyErrors,
        IReadOnlyList<CrashSuspectMod> suspects,
        string? latestMdmp,
        bool isAbnormalExit)
    {
        var joined = string.Join("\n", keyErrors);

        if (isAbnormalExit && joined.Contains("ED_Alloc: no free edicts", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "地图实体数超出引擎上限 (ED_Alloc)",
                "Source 引擎单局最多支持 2048 个动态实体。当前地图或刷怪/特效/武器脚本生成的实体过多导致直接崩溃。",
                "停用额外刷怪/多特感/大量特效脚本 MOD，或换一张实体开销更低的地图。"
            );
        }

        if (peakVirtualMb >= 2850 || peakWorkingSetMb >= 2500
            || joined.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("failed to lock vertex buffer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(faultModule, "tier0.dll", StringComparison.OrdinalIgnoreCase))
        {
            if (!isAbnormalExit)
                return (MemoryWarningTitle,
                    "检测到较高的内存占用或内存相关告警。没有足够证据认定游戏异常退出。",
                    "若游戏卡顿，可尝试减少高清模型或贴图，并对比下次运行的内存峰值。");
            return (
                "32 位进程内存耗尽闪退 (OOM)",
                $"L4D2 是 32 位游戏，可用虚拟内存上限约 3.2 GB（本次峰值：物理 {peakWorkingSetMb:F0} MB / 虚拟 {peakVirtualMb:F0} MB）。同时启用过多高精度 3D 模型或 4K 贴图极易触发闪退。",
                "1) 在游戏视频设置中将「页池内存可用性」调为「低」；2) 停用部分大体积角色/枪械高模 MOD 或建一个轻量开黑方案。"
            );
        }

        if (isAbnormalExit && (string.Equals(faultModule, "studiorender.dll", StringComparison.OrdinalIgnoreCase)
            || keyErrors.Any(line => line.Contains("bad inline", StringComparison.OrdinalIgnoreCase) &&
                (line.Contains(".mdl", StringComparison.OrdinalIgnoreCase) || line.Contains("Vertex File", StringComparison.OrdinalIgnoreCase)))))
        {
            var module = string.Equals(faultModule, "studiorender.dll", StringComparison.OrdinalIgnoreCase);
            return (
                module ? "3D 模型渲染异常 (studiorender.dll)" : "模型文件数据异常",
                module ? "系统记录的故障模块为 studiorender.dll。请核对模型和相关材质。" :
                    "游戏异常退出，日志还记录了模型数据错误。可先对照日志中提到的模型文件。",
                "逐个停用最近启用的人物、特感或武器模型，在相同地图中复测。"
            );
        }

        // Providers are ordered by all matching paths across the session, including
        // unrelated campaign warnings. Keep concrete evidence on each provider.
        if (string.Equals(faultModule, "materialsystem.dll", StringComparison.OrdinalIgnoreCase)
            || string.Equals(faultModule, "shaderapidx9.dll", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "贴图材质 / DX9 渲染崩溃",
                $"故障发生在渲染模块 {faultModule}，常见于损坏的 .vtf 贴图、过大的贴图分辨率或显存不足。",
                "核对日志中的材质路径和对应文件，逐一停用最近启用的贴图包，在同一场景复测。"
            );
        }

        if (string.Equals(faultModule, "vscript.dll", StringComparison.OrdinalIgnoreCase)
            || string.Equals(faultModule, "server.dll", StringComparison.OrdinalIgnoreCase)
            || joined.Contains("AN ERROR HAS OCCURED", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "玩法脚本 / 服务端逻辑报错",
                "检测到 VScript 脚本或服务端逻辑（server.dll）异常，通常由不兼容的脚本 MOD 或战役自定义脚本冲突引起。",
                "先核对脚本报错中的文件和行号，再逐一停用最近启用的玩法脚本复测。"
            );
        }

        if (keyErrors.Any(line => ConsistencyFailure.IsMatch(line)))
        {
            return (
                "联机一致性校验未通过 (sv_consistency)",
                "日志记录了服务器文件一致性检查失败。请核对拒绝消息中列出的文件。",
                "在「方案选择」中切换到纯净联机方案后重试。"
            );
        }

        if (HasEngineFailure(keyErrors))
        {
            return (
                "游戏引擎报错，异常退出",
                "日志记录了引擎级错误。仅凭这些信息无法确定具体原因。",
                "查看控制台末尾的错误，核对最近更改的模组，再用相同地图复测。"
            );
        }

        if (isAbnormalExit)
        {
            return (
                $"游戏异常退出（{faultModule ?? (exitCode is not null and not 0 ? $"代码 0x{exitCode:X8}" : "原因未确定")}）",
                $"检测到游戏非正常退出（退出码 {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "未知"}，故障模块 {faultModule ?? "未记录"}，异常 {faultException ?? "-"}）。",
                "核对退出前的报错并导出脱敏摘要。仅凭资源路径命中，无法确定具体 MOD 引发了异常。"
            );
        }

        if (suspects.Count > 0 || keyErrors.Count > 0)
        {
            return (
                "游戏正常退出（发现非致命资源告警）",
                "本次运行记录中有资源或脚本告警。仅凭告警无法判断它是否影响了游戏体验。",
                suspects.Count > 0
                    ? "先查看下面的文件与提示。若遇到异常，请在同一关卡中逐项对照，保留原始文件。"
                    : "如游戏体验正常可忽略；若遇到局部紫黑贴图可查看下方去重后的告警行。"
            );
        }

        return (
            "未检测到致命崩溃特征",
            "本次运行未捕获到明显的异常退出码或崩溃转储文件（或游戏为正常退出）。",
            "如果游戏刚才确实闪退了，请确保勾选「诊断模式启动」后复现一次，并导出诊断报告。"
        );
    }

    private static (IReadOnlyList<CrashSuspectMod> Suspects, IReadOnlyList<string> EnabledNames) MatchSuspectMods(
        GameInstallation installation,
        IReadOnlyList<string> errorLines,
        IReadOnlyDictionary<string, string>? titleByKey,
        LoggedMapChecks maps)
    {
        var mentionedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in errorLines)
        {
            if (RejectedVpkRegex.Match(line) is { Success: true } malformed)
                rejected.Add(malformed.Groups[1].Value.Replace('\\', '/'));
            foreach (Match m in ResourcePathRegex.Matches(line))
            {
                mentionedPaths.Add(m.Groups[1].Value.Replace('\\', '/').TrimStart('/').ToLowerInvariant());
            }

            foreach (Match m in BareMaterialPathRegex.Matches(line))
            {
                var rel = m.Groups[1].Value.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                if (!rel.StartsWith("materials/", StringComparison.Ordinal))
                {
                    rel = "materials/" + rel;
                }

                if (!rel.EndsWith(".vmt", StringComparison.Ordinal) && !rel.EndsWith(".vtf", StringComparison.Ordinal))
                {
                    // A bare material identifier names its definition. The texture
                    // it references may have a different path or another owner.
                    mentionedPaths.Add(rel + ".vmt");
                }
                else
                {
                    mentionedPaths.Add(rel);
                }
            }
        }

        var scanner = new ModScanner();
        var vpkReader = new ValvePakVpkReader();
        var addonList = new AddonListReader().Read(installation.AddonListPath);
        var groups = scanner.Discover(installation);
        var checks = new LoggedResourceChecks(errorLines, ResourcePathRegex);
        mentionedPaths.UnionWith(checks.CollisionPaths);
        mentionedPaths.UnionWith(checks.MeshPaths);
        var campaignPaths = maps.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        mentionedPaths.UnionWith(campaignPaths);
        var particles = checks.TraceParticles(groups, addonList);
        var checkManifest = checks.HasMissingParticles && mentionedPaths.Add(LoggedResourceChecks.ParticleManifest);

        var enabledNames = new List<string>();
        var suspects = new List<CrashSuspectMod>();

        foreach (var group in groups)
        {
            var listed = addonList.Find(group.RelativeKey)?.Enabled == true;
            var packageRejected = rejected.Contains(group.Primary.FullName.Replace('\\', '/'));
            if (!listed && !packageRejected) continue;

            var name = titleByKey is not null && titleByKey.TryGetValue(group.Key, out var t) && !string.IsNullOrWhiteSpace(t)
                ? t
                : Path.GetFileNameWithoutExtension(group.Primary.Name);
            if (listed) enabledNames.Add(name);
            if (packageRejected)
            {
                suspects.Add(new CrashSuspectMod
                {
                    StableKey = group.Key, DisplayName = name, MatchedPaths = [group.RelativeKey],
                    StatFingerprint = group.StatFingerprint,
                    Reason = "游戏拒绝加载这个 VPK。请查看文件体检结果，可先在草稿中停用它。",
                });
                continue;
            }

            particles.TryGetValue(group.Key, out var effects);
            if ((mentionedPaths.Count == 0 && effects is null) || !group.HasIndex) continue;

            try
            {
                var entries = mentionedPaths.Count == 0 ? Array.Empty<string>() : vpkReader.ListEntries(group.Primary.FullName);
                const int maxMatches = 64;
                var hits = entries
                    .Select(e => e.Replace('\\', '/').TrimStart('/').ToLowerInvariant())
                    .Where(e => mentionedPaths.Contains(e))
                    .OrderByDescending(campaignPaths.Contains)
                    .ThenByDescending(checks.MeshPaths.Contains)
                    .ThenByDescending(checks.NeedsTextCheck)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(maxMatches + 1)
                    .ToList();
                var hasMore = hits.Count > maxMatches;
                if (hasMore) hits.RemoveAt(maxMatches);

                var findings = checks.CheckText(group, hits);
                if (checkManifest && findings.All(w => w.Kind != ResourceWarningKind.MissingParticleFiles))
                    hits.Remove(LoggedResourceChecks.ParticleManifest);
                findings.AddRange(hits.SelectMany(maps.ForPath));
                findings.AddRange(hits.Where(checks.MeshPaths.Contains).Select(path =>
                    new ResourceWarning(ResourceWarningKind.MeshFormat, path)));
                findings.AddRange(hits.Where(checks.CollisionPaths.Contains).Select(path =>
                    new ResourceWarning(ResourceWarningKind.FileCollision, path)));
                if (hasMore)
                    findings.Add(new(ResourceWarningKind.MatchesLimited, "", maxMatches.ToString(CultureInfo.InvariantCulture)));
                if (effects is not null)
                {
                    hits.AddRange(effects.Select(e => e.Path).Except(hits, StringComparer.OrdinalIgnoreCase));
                    findings.AddRange(effects);
                }
                if (hits.Count > 0)
                {
                    suspects.Add(new CrashSuspectMod
                    {
                        StableKey = group.Key,
                        DisplayName = name,
                        MatchedPaths = hits,
                        StatFingerprint = group.StatFingerprint,
                        ResourceWarnings = findings,
                        Reason = findings.Count > 0 ? ResourceWarning.FormatGroup(findings, english: false) :
                            $"该 MOD 提供了日志告警中的 {hits.Count} 个资源文件。可单独停用后对照。",
                    });
                }
            }
            catch
            {
                // 单包损坏跳过
            }
        }

        return (suspects.OrderByDescending(s => s.MatchedPaths.Count).ToList(), enabledNames);
    }

    private static IReadOnlyList<string> ReadSessionLines(string path, ConsoleCheckpoint? checkpoint, out int gap)
    {
        gap = -1;
        if (!File.Exists(path)) return Array.Empty<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0) return Array.Empty<string>();

            long startPos = 0;
            var hasValidCheckpoint = false;
            if (checkpoint is not null
                && string.Equals(checkpoint.Path, path, StringComparison.OrdinalIgnoreCase)
                && checkpoint.Length <= fs.Length
                && checkpoint.LastBytes.Length <= checkpoint.Length)
            {
                fs.Position = checkpoint.Length - checkpoint.LastBytes.Length;
                var sample = new byte[checkpoint.LastBytes.Length];
                fs.ReadExactly(sample);
                if (sample.AsSpan().SequenceEqual(checkpoint.LastBytes))
                {
                    startPos = checkpoint.Length;
                    hasValidCheckpoint = true;
                }
            }

            // Include startup diagnostics even when later map output scrolls them out of the last
            // 200 lines. Read the head only with a verified session boundary. Keep I/O bounded.
            var end = fs.Length;
            var readLimit = !hasValidCheckpoint || end - startPos <= MaxSessionReadBytes
                ? MaxSessionReadBytes : MaxSessionReadBytes * 3 / 4;
            var seekPos = Math.Max(startPos, end - readLimit);
            var lines = new List<string>();
            if (hasValidCheckpoint && seekPos > startPos)
            {
                var count = (int)Math.Min(MaxSessionReadBytes / 4, seekPos - startPos);
                fs.Position = startPos;
                var head = new byte[count];
                fs.ReadExactly(head);
                var boundary = Array.LastIndexOf(head, (byte)'\n') + 1;
                if (boundary > 0)
                {
                    // Internal blank lines break multiline errors, even in a sampled head.
                    lines.AddRange(Encoding.UTF8.GetString(head, 0, boundary - 1).Split('\n')
                        .Select(line => line.TrimEnd('\r')));
                    startPos += boundary;
                }
            }
            var partialLine = false;
            if (seekPos > startPos)
            {
                gap = lines.Count;
                fs.Position = seekPos - 1;
                partialLine = fs.ReadByte() != '\n';
            }
            fs.Position = seekPos;
            var tail = new byte[(int)(end - seekPos)];
            fs.ReadExactly(tail);
            using var sr = new StringReader(Encoding.UTF8.GetString(tail));
            if (partialLine) sr.ReadLine();
            while (sr.ReadLine() is string line) lines.Add(line.TrimStart('\uFEFF'));
            // The manual check can run after several launches have appended to one log.
            // Match the complete consecutive startup header, never an isolated chat line.
            if (!hasValidCheckpoint)
            {
                for (var i = lines.Count - 3; i >= 0; --i)
                {
                    if (!lines[i].StartsWith("Parent cvar in server.dll not allowed (", StringComparison.Ordinal)
                        || !lines[i + 1].StartsWith("Game supporting (", StringComparison.Ordinal)
                        || !lines[i + 1].EndsWith(") split screen players", StringComparison.Ordinal)
                        || !lines[i + 2].StartsWith("maxplayers set to ", StringComparison.Ordinal)) continue;
                    lines.RemoveRange(0, i);
                    gap = -1;
                    return lines;
                }
                // Without a trusted boundary or the complete game header, keep
                // the existing conservative tail instead of reviving old errors.
                if (tail.Length > MaxTailReadBytes)
                {
                    gap = 0;
                    var first = tail.Length - MaxTailReadBytes;
                    using var fallback = new StringReader(Encoding.UTF8.GetString(tail, first, MaxTailReadBytes));
                    if (tail[first - 1] != (byte)'\n') fallback.ReadLine();
                    lines.Clear();
                    while (fallback.ReadLine() is string item) lines.Add(item.TrimStart('\uFEFF'));
                }
            }
            return lines;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsConsistencyFileLine(IReadOnlyList<string> lines, int index, int gap)
    {
        if (index == 0 || index == gap) return false;
        var previous = lines[index - 1];
        if (!previous.TrimEnd().EndsWith(':') || !ConsistencyFileHeader.IsMatch(previous)) return false;
        var path = lines[index].Trim();
        if (path.Length >= 2 && path[0] is '"' or '\'' && path[^1] == path[0]) path = path[1..^1];
        return path.Length is > 0 and <= 520 && !path.Contains("..", StringComparison.Ordinal)
            && ResourcePathRegex.Match(path).Length == path.Length;
    }

    private static IReadOnlyList<string> ExtractKeyErrorLines(IReadOnlyList<string> tail, int gap, LoggedMapChecks maps)
    {
        // 去重并折叠重复刷屏告警，保留最后一次出现顺序与重复次数，避免单条刷屏淹没真正崩溃根因
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        for (var i = 0; i < tail.Count; i++)
        {
            if (i == gap) maps.Reset();
            var line = tail[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            maps.Observe(line);
            if (line.StartsWith("Map:", StringComparison.Ordinal) ||
                line.StartsWith("Host_NewGame on map ", StringComparison.Ordinal) ||
                line.StartsWith("Couldn't find any entities named ", StringComparison.Ordinal) ||
                line.StartsWith(">>> Loading addon script ", StringComparison.Ordinal) ||
                line.StartsWith("VSCRIPT: Running ", StringComparison.Ordinal)) continue;
            var evidence = Evidence(line);
            if (LoggedResourceChecks.CollisionPath(evidence) is null && !ConsistencyFailure.IsMatch(evidence) &&
                !IsConsistencyFileLine(tail, i, gap) &&
                !ErrorKeywords.Any(k => evidence.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;

            var trimmed = line.Trim();
            if (counts.TryGetValue(trimmed, out var count))
            {
                counts[trimmed] = count + 1;
            }
            else
            {
                counts[trimmed] = 1;
                order.Add(trimmed);
            }
        }

        return order
            .Select(line => counts[line] > 1 ? $"{line} (×{counts[line]})" : line)
            .ToList();
    }

    private static string? FindRecentMdmp(string installRoot, DateTimeOffset sinceUtc)
    {
        if (!Directory.Exists(installRoot)) return null;
        try
        {
            return Directory.EnumerateFiles(installRoot, "*.mdmp", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(f => f.LastWriteTimeUtc >= sinceUtc.UtcDateTime)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>通过 Windows 内置 wevtutil 查询最近一次 left4dead2.exe 崩溃事件（Event ID 1000）的故障模块与异常码（使用 /f:xml 规避系统语言与代码页乱码）。</summary>
    private static (string? Module, string? ExceptionCode) TryQueryWindowsCrashEvent(DateTimeOffset sinceUtc)
    {
        try
        {
            var sinceIso = sinceUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.000Z", CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, "wevtutil.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("qe");
            psi.ArgumentList.Add("Application");
            psi.ArgumentList.Add($"/q:*[System[(EventID=1000) and TimeCreated[@SystemTime>='{sinceIso}']]]");
            psi.ArgumentList.Add("/c:10");
            psi.ArgumentList.Add("/rd:true");
            psi.ArgumentList.Add("/f:xml");

            using var proc = Process.Start(psi);
            if (proc is null) return (null, null);

            // 同时排空两个管道，避免阻塞在 ReadToEnd 导致超时保护失效。
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch (InvalidOperationException) { }
                return (null, null);
            }
            if (!Task.WaitAll([stdout, stderr], 1000) || proc.ExitCode != 0) return (null, null);
            var output = stdout.GetAwaiter().GetResult();

            if (string.IsNullOrWhiteSpace(output)) return (null, null);

            return ParseFaultingEventXml(output);
        }
        catch
        {
            // 非 Windows 或事件服务不可用时优雅降级
        }

        return (null, null);
    }

    /// <summary>语言无关地解析 wevtutil /f:xml 输出的 Event ID 1000 事件，精准提取故障模块与异常码。</summary>
    internal static (string? Module, string? ExceptionCode) ParseFaultingEventXml(string rawXml)
    {
        if (string.IsNullOrWhiteSpace(rawXml)) return (null, null);
        try
        {
            var wrapped = $"<Events>{rawXml}</Events>";
            var doc = XDocument.Parse(wrapped);
            foreach (var ev in doc.Descendants().Where(e => e.Name.LocalName == "Event"))
            {
                var dataElements = ev.Descendants().Where(e => e.Name.LocalName == "Data").ToList();
                string? appName = null;
                string? moduleName = null;
                string? exceptionCode = null;

                foreach (var d in dataElements)
                {
                    var nameAttr = d.Attribute("Name")?.Value;
                    var val = d.Value?.Trim();
                    if (string.IsNullOrEmpty(val)) continue;
                    if (string.Equals(nameAttr, "AppName", StringComparison.OrdinalIgnoreCase))
                        appName = val;
                    else if (string.Equals(nameAttr, "ModuleName", StringComparison.OrdinalIgnoreCase))
                        moduleName = val;
                    else if (string.Equals(nameAttr, "ExceptionCode", StringComparison.OrdinalIgnoreCase))
                        exceptionCode = val.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? val : "0x" + val;
                }

                // 兼容某些旧 Windows 仅按顺序给匿名 <Data>（0=AppName, 3=ModuleName, 6=ExceptionCode）
                if (appName is null && dataElements.Count >= 7)
                {
                    appName = dataElements[0].Value?.Trim();
                    moduleName ??= dataElements[3].Value?.Trim();
                    var rawEx = dataElements[6].Value?.Trim();
                    if (!string.IsNullOrEmpty(rawEx))
                    {
                        exceptionCode ??= rawEx.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawEx : "0x" + rawEx;
                    }
                }

                if (!string.Equals(appName, "left4dead2.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return (string.IsNullOrWhiteSpace(moduleName) ? "left4dead2.exe" : moduleName, exceptionCode);
            }
        }
        catch
        {
            // XML 解析异常时回退文本解析
            if (rawXml.Contains("left4dead2.exe", StringComparison.OrdinalIgnoreCase))
            {
                return ParseFaultingEventBlock(rawXml);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// 从 Windows Application Error 事件文本提取故障模块与异常码。
    /// 事件块前面还有进程 time stamp（也是 0xXXXXXXXX），因此异常码必须认准 Exception code 字段。
    /// </summary>
    internal static (string? Module, string? ExceptionCode) ParseFaultingEventBlock(string block)
    {
        string? module = null;
        foreach (Match m in Regex.Matches(block, @"\b([a-zA-Z0-9_\-]+\.dll)\b", RegexOptions.IgnoreCase))
        {
            module = m.Groups[1].Value;
            break;
        }

        var exMatch = Regex.Match(block, @"Exception code:\s*(0x[0-9a-fA-F]{8})", RegexOptions.IgnoreCase);
        if (!exMatch.Success)
        {
            exMatch = Regex.Match(block, @"0x[0-9a-fA-F]{8}");
        }

        return (module, exMatch.Success ? exMatch.Groups[1].Success ? exMatch.Groups[1].Value : exMatch.Value : null);
    }

    private void SaveLatest(CrashDiagnosisReport report)
    {
        try
        {
            Directory.CreateDirectory(_reportsDir);
            var temp = LatestReportPath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, LatestReportPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static void WriteZipText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}
