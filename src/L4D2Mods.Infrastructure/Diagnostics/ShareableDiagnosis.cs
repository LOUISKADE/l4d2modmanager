using System.Globalization;

namespace L4D2Mods.Infrastructure.Diagnostics;

/// <summary>
/// Strict projection. Do not add fields from a raw diagnosis without an explicit disclosure review.
/// Even the title, report id and advice may be imported from an old or hand-edited report.
/// </summary>
internal sealed record ShareableDiagnosis(bool Abnormal, int? ExitCode, int DurationSeconds,
    int WorkingSetMb, int VirtualMb, string Category, string Module, int EnabledCount, int SuspectCount,
    int ErrorLineCount, bool HasDump, bool IsConsoleSampled)
{
    private static readonly string[] KnownModules =
    [
        "tier0.dll", "studiorender.dll", "materialsystem.dll", "shaderapidx9.dll",
        "vscript.dll", "server.dll", "client.dll", "engine.dll", "left4dead2.exe", "ntdll.dll",
    ];

    private static int Rounded(double value) =>
        !double.IsFinite(value) ? 0 : (int)Math.Round(Math.Clamp(value, 0, int.MaxValue));

    internal static ShareableDiagnosis From(CrashDiagnosisReport report)
    {
        var module = KnownModules.FirstOrDefault(m => string.Equals(report.FaultingModule, m, StringComparison.OrdinalIgnoreCase))
            ?? "unknown";
        var errors = report.KeyErrorLines ?? [];
        var workingSet = Rounded(report.PeakWorkingSetMb);
        var virtualMb = Rounded(report.PeakVirtualMemoryMb);
        var hasDump = !string.IsNullOrWhiteSpace(report.LatestMdmpPath);
        // Recompute the category, never copy generated advice or arbitrary text from the local file.
        // Classify with the same readings as the UI. Integer rounding is for display only.
        var category = CrashAnalyzer.DiagnoseRootCause(report.ExitCode, report.PeakWorkingSetMb, report.PeakVirtualMemoryMb,
            module == "unknown" ? null : module, null, errors, [], hasDump ? "present" : null, report.IsAbnormalExit).Title;
        return new ShareableDiagnosis(report.IsAbnormalExit, report.ExitCode, Rounded(report.RunDurationSeconds),
            workingSet, virtualMb, category, module, report.EnabledModNames?.Count ?? 0,
            report.SuspectMods?.Count ?? 0, errors.Count, hasDump, report.IsConsoleSampled);
    }

    internal string AsText() =>
        $"""
        安全屋 · 脱敏诊断摘要
        初步分类　{Category}
        退出状态　{(Abnormal ? "异常" : "正常或手动检查")}
        退出代码　{(ExitCode.HasValue ? ExitCode.Value.ToString("X8", CultureInfo.InvariantCulture) : "未记录")}
        运行时长　{DurationSeconds} 秒
        内存峰值　物理 {WorkingSetMb} MB，虚拟 {VirtualMb} MB
        故障模块　{Module}
        MOD 数量　已启用 {EnabledCount}，可能相关 {SuspectCount}
        关键报错　{ErrorLineCount} 行{(IsConsoleSampled ? "（日志取样，非全量）" : "")}
        转储文件　{(HasDump ? "有" : "未检测到")}

        已省略个人路径、账号、时间戳、MOD 名称与原始日志。完整细节可在本机查看。
        """;
}
