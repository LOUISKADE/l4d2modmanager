using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Operations;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record RecoveryItemPresentation
{
    public required RecoveryCandidate Candidate { get; init; }
    public required string KindBadgeText { get; init; }
    public required string StatusBadgeText { get; init; }
    public required string StatusBadgeBg { get; init; }
    public required string StatusBadgeFg { get; init; }
    public required string ActionButtonText { get; init; }
    public required bool CanConfirmAction { get; init; }
    public required bool HasMergedChildConfig { get; init; }
    public required string MergedChildNotice { get; init; }
    public required string DetailText { get; init; }
    public string? DisplaySummary { get; init; }
}

public sealed record StartupRecoveryInspectionOutcome
{
    public required StartupRecoveryReport Report { get; init; }
    public required IReadOnlyList<RecoveryItemPresentation> ActionableItems { get; init; }
    public required bool HasActionableItems { get; init; }
    public required bool ShouldOpenDialog { get; init; }
    public required int AutoRecoverableCount { get; init; }
    public required int ManualAttentionCount { get; init; }
    public required string SummaryHeadline { get; init; }
}

public sealed record RecoveryActionOutcome
{
    public required bool Succeeded { get; init; }
    public required bool ShouldRefreshLibraryAndBaseline { get; init; }
    public required bool ShouldCloseDialog { get; init; }
    public required int RemainingActionableCount { get; init; }
    public required string ToastMessage { get; init; }
    public string? RawMessage { get; init; }
    public required string ToastSeverity { get; init; }
}

/// <summary>
/// B2 启动只读体检与用户确认恢复协调器：
/// - 启动或切换安装目录时仅执行零写盘只读体检，绝不自动回滚；
/// - 无未完成操作（含正常 Completed / RolledBack 历史）时零弹窗、零干扰；
/// - 取消/稍后处理不修改任何磁盘文件，并记住已忽略签名避免同一目录刷新反复骚扰；
/// - 用户确认恢复后按目录核验调用 IOperationRecoveryService.Recover / RecoverAllSafe，成功后指示刷新索引与配置基线；
/// - 同时提供 G5 覆盖补丁 Warnings 的诚实提示文案生成。
/// </summary>
public sealed class StartupRecoveryCoordinator
{
    private readonly IOperationRecoveryService _recoveryService;
    private string? _lastDismissedSignature;

    public StartupRecoveryCoordinator(IOperationRecoveryService recoveryService)
    {
        _recoveryService = recoveryService ?? throw new ArgumentNullException(nameof(recoveryService));
    }

    // Reports and presentation lists are replaced as a whole. Background work
    // uses a private copy so the UI can keep reading the last completed report.
    internal StartupRecoveryCoordinator CopyForOperation() => (StartupRecoveryCoordinator)MemberwiseClone();

    public StartupRecoveryReport? LatestReport { get; private set; }
    public IReadOnlyList<RecoveryItemPresentation> ActionableItems { get; private set; } = Array.Empty<RecoveryItemPresentation>();
    public string? InspectedInstallRoot { get; private set; }
    public bool IsDialogOpen { get; private set; }
    public string SummaryHeadline { get; private set; } = string.Empty;

    public bool HasActionableItems => ActionableItems.Count > 0;
    public int AutoRecoverableCount => ActionableItems.Count(i => i.CanConfirmAction);
    public int ManualAttentionCount => ActionableItems.Count(i => !i.CanConfirmAction);

    public StartupRecoveryInspectionOutcome InspectForInstallation(
        GameInstallation installation,
        bool forceOpenIfActionable = false)
    {
        ArgumentNullException.ThrowIfNull(installation);

        var normalizedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        var switchedInstall = !string.Equals(InspectedInstallRoot, normalizedRoot, StringComparison.Ordinal);
        if (switchedInstall)
        {
            _lastDismissedSignature = null;
        }

        var report = _recoveryService.InspectReadOnly(installation);
        LatestReport = report;
        InspectedInstallRoot = normalizedRoot;

        var presentations = report.ActionableItems
            .Select(DescribeCandidate)
            .ToList();
        ActionableItems = presentations;

        var autoCount = presentations.Count(p => p.CanConfirmAction);
        var manualCount = presentations.Count - autoCount;
        var summary = BuildSummaryHeadline(presentations.Count, autoCount, manualCount);
        SummaryHeadline = summary;

        if (presentations.Count == 0)
        {
            _lastDismissedSignature = null;
            IsDialogOpen = false;
            return new StartupRecoveryInspectionOutcome
            {
                Report = report,
                ActionableItems = presentations,
                HasActionableItems = false,
                ShouldOpenDialog = false,
                AutoRecoverableCount = 0,
                ManualAttentionCount = 0,
                SummaryHeadline = string.Empty,
            };
        }

        var signature = ComputeSignature(normalizedRoot, report.ActionableItems);
        var shouldOpen = forceOpenIfActionable
                         || switchedInstall
                         || !string.Equals(signature, _lastDismissedSignature, StringComparison.Ordinal);
        IsDialogOpen = shouldOpen;

        return new StartupRecoveryInspectionOutcome
        {
            Report = report,
            ActionableItems = presentations,
            HasActionableItems = true,
            ShouldOpenDialog = shouldOpen,
            AutoRecoverableCount = autoCount,
            ManualAttentionCount = manualCount,
            SummaryHeadline = summary,
        };
    }

    /// <summary>用户点击「取消 / 稍后处理」：绝不改动任何磁盘文件，仅关闭弹窗并记住当前待办签名。</summary>
    public void DismissDialog()
    {
        IsDialogOpen = false;
        if (!string.IsNullOrEmpty(InspectedInstallRoot) && LatestReport is { HasActionableItems: true })
        {
            _lastDismissedSignature = ComputeSignature(InspectedInstallRoot, LatestReport.ActionableItems);
        }
    }

    public bool OpenDialogIfActionable()
    {
        if (!HasActionableItems)
        {
            IsDialogOpen = false;
            return false;
        }

        _lastDismissedSignature = null;
        IsDialogOpen = true;
        return true;
    }

    public void ResetForNoInstallation()
    {
        LatestReport = null;
        ActionableItems = Array.Empty<RecoveryItemPresentation>();
        InspectedInstallRoot = null;
        IsDialogOpen = false;
        SummaryHeadline = string.Empty;
        _lastDismissedSignature = null;
    }

    /// <summary>用户显式确认恢复单个可恢复项；仅在当前目录匹配且项允许自动恢复时执行。</summary>
    public RecoveryActionOutcome RecoverCandidate(
        GameInstallation installation,
        RecoveryCandidate candidate,
        bool requireGameStopped = true, bool english = false)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(candidate);

        var normalizedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        if (string.IsNullOrEmpty(InspectedInstallRoot)
            || !string.Equals(InspectedInstallRoot, normalizedRoot, StringComparison.Ordinal))
        {
            return new RecoveryActionOutcome
            {
                Succeeded = false,
                ShouldRefreshLibraryAndBaseline = false,
                ShouldCloseDialog = false,
                RemainingActionableCount = ActionableItems.Count,
                ToastMessage = english ? "This record belongs to another game folder. Recovery blocked." : "当前游戏目录与待恢复记录所属目录不一致，已阻止跨目录恢复。",
                ToastSeverity = "warning",
            };
        }

        if (!ActionableItems.Any(i => candidate.MatchesReview(i.Candidate)))
            return new RecoveryActionOutcome
            {
                Succeeded = false, ShouldRefreshLibraryAndBaseline = false, ShouldCloseDialog = false,
                RemainingActionableCount = ActionableItems.Count, ToastSeverity = "warning",
                ToastMessage = english ? "The recovery record changed. Check it again before confirming." : "恢复记录已更新，请重新检查后确认。",
            };
        if (!candidate.CanAutoRecover)
        {
            var reason = DescribeCandidate(candidate, english).DetailText;
            return new RecoveryActionOutcome
            {
                Succeeded = false,
                ShouldRefreshLibraryAndBaseline = false,
                ShouldCloseDialog = false,
                RemainingActionableCount = ActionableItems.Count,
                ToastMessage = english ? $"Automatic recovery is unavailable. {reason}" : $"该条目当前不支持自动恢复（已保留现场未改动）：{reason}",
                ToastSeverity = "warning",
            };
        }

        var wasOpen = IsDialogOpen;
        var exec = _recoveryService.Recover(installation, candidate, requireGameStopped);
        var refreshed = InspectForInstallation(installation, forceOpenIfActionable: wasOpen);
        var shouldClose = !refreshed.HasActionableItems;
        IsDialogOpen = !shouldClose && wasOpen;

        if (exec.Success)
        {
            var msg = !string.IsNullOrWhiteSpace(exec.Message)
                ? exec.Message!
                : exec.RequiresRefresh
                    ? $"已完成操作 {candidate.OperationId} 的安全恢复，正在刷新索引与配置基线。"
                    : $"已清理操作 {candidate.OperationId} 的残留日志与临时文件。";
            return new RecoveryActionOutcome
            {
                Succeeded = true,
                ShouldRefreshLibraryAndBaseline = exec.RequiresRefresh || exec.ChangedTargetFiles,
                ShouldCloseDialog = shouldClose,
                RemainingActionableCount = refreshed.ActionableItems.Count,
                ToastMessage = english
                    ? candidate.Status == RecoveryItemStatus.CleanupOnly
                        ? $"Cleaned up temporary files for {candidate.OperationId}."
                        : $"Restored the previous state for {candidate.OperationId}."
                    : msg,
                RawMessage = exec.Message,
                ToastSeverity = "success",
            };
        }

        var severity = exec.FinalStatus is RecoveryItemStatus.ExternalModified or RecoveryItemStatus.ActiveInOtherProcess
            ? "warning"
            : "error";
        var failMsg = !string.IsNullOrWhiteSpace(exec.Message)
            ? exec.Message!
            : $"恢复操作 {candidate.OperationId} 未完成（状态：{exec.FinalStatus}），已保留磁盘现场。";

        return new RecoveryActionOutcome
        {
            Succeeded = false,
            ShouldRefreshLibraryAndBaseline = exec.RequiresRefresh || exec.ChangedTargetFiles,
            ShouldCloseDialog = shouldClose,
            RemainingActionableCount = refreshed.ActionableItems.Count,
            ToastMessage = english
                ? $"Recovery incomplete for {candidate.OperationId}. Review the record and check the log before retrying."
                : failMsg,
            RawMessage = exec.Message,
            ToastSeverity = severity,
        };
    }

    /// <summary>用户显式确认一键恢复全部安全可自动恢复项（自动跳过外部改动/损坏/他进程持锁项）。</summary>
    public RecoveryActionOutcome RecoverAllSafe(
        GameInstallation installation,
        bool requireGameStopped = true, bool english = false)
    {
        ArgumentNullException.ThrowIfNull(installation);

        var normalizedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        if (string.IsNullOrEmpty(InspectedInstallRoot)
            || !string.Equals(InspectedInstallRoot, normalizedRoot, StringComparison.Ordinal))
        {
            return new RecoveryActionOutcome
            {
                Succeeded = false,
                ShouldRefreshLibraryAndBaseline = false,
                ShouldCloseDialog = false,
                RemainingActionableCount = ActionableItems.Count,
                ToastMessage = english ? "This record belongs to another game folder. Recovery blocked." : "当前游戏目录与待恢复记录所属目录不一致，已阻止跨目录恢复。",
                ToastSeverity = "warning",
            };
        }

        var wasOpen = IsDialogOpen;
        // Only the operations visible at confirmation are in scope. Newly discovered
        // records and operations whose stage changed stay for the next review.
        var reviewed = ActionableItems.Where(i => i.CanConfirmAction).Select(i => i.Candidate).ToArray();
        var batch = _recoveryService.RecoverAllSafe(installation, requireGameStopped, reviewed);
        var refreshed = InspectForInstallation(installation, forceOpenIfActionable: wasOpen);
        var shouldClose = !refreshed.HasActionableItems;
        IsDialogOpen = !shouldClose && wasOpen;

        if (batch.Attempted == 0)
        {
            return new RecoveryActionOutcome
            {
                Succeeded = false,
                ShouldRefreshLibraryAndBaseline = false,
                ShouldCloseDialog = shouldClose,
                RemainingActionableCount = refreshed.ActionableItems.Count,
                ToastMessage = english
                    ? batch.SkippedManual > 0 ? $"Nothing to restore automatically. Review {batch.SkippedManual} records." : "No unfinished operations."
                    : batch.SkippedManual > 0
                    ? $"没有可自动恢复的条目（{batch.SkippedManual} 项需要重新核对或等待其他进程释放锁，已保留现场）。"
                    : "当前没有待恢复的未完成操作。",
                ToastSeverity = "info",
            };
        }

        var parts = new List<string> { $"已安全恢复/清理 {batch.Succeeded} 项" };
        if (batch.Failed > 0) parts.Add($"失败 {batch.Failed} 项");
        if (batch.SkippedManual > 0) parts.Add($"保留 {batch.SkippedManual} 项待核对记录未改动");
        var message = string.Join("，", parts) + "。";

        return new RecoveryActionOutcome
        {
            Succeeded = batch.Succeeded > 0 && batch.Failed == 0,
            ShouldRefreshLibraryAndBaseline = batch.RequiresRefresh,
            ShouldCloseDialog = shouldClose,
            RemainingActionableCount = refreshed.ActionableItems.Count,
            ToastMessage = english
                ? $"Recovered or cleaned up {batch.Succeeded} · Failed {batch.Failed} · Skipped {batch.SkippedManual}."
                : message,
            ToastSeverity = batch.Failed > 0 ? "warning" : (batch.SkippedManual > 0 ? "info" : "success"),
        };
    }

    public static RecoveryItemPresentation DescribeCandidate(RecoveryCandidate candidate) =>
        DescribeCandidate(candidate, english: false);

    public static RecoveryItemPresentation DescribeCandidate(RecoveryCandidate candidate, bool english)
    {
        string Pick(string zh, string en) => english ? en : zh;
        ArgumentNullException.ThrowIfNull(candidate);

        var kindBadge = candidate.Kind switch
        {
            RecoveryItemKind.OverridePatchTransaction => Pick("覆盖补丁事务", "Override patch"),
            RecoveryItemKind.LibraryTransaction => Pick("库文件与配置", "Library files and settings"),
            RecoveryItemKind.InspectionFailure => Pick("读取恢复记录", "Recovery check"),
            RecoveryItemKind.LibraryPreparation => Pick("准备阶段", "Preparation"),
            _ => Pick("addonlist 配置", "addonlist settings"),
        };

        var (statusLabel, bg, fg, actionLabel) = candidate.Status switch
        {
            RecoveryItemStatus.Recoverable => (Pick("可安全恢复", "Ready to restore"), "#332610", "#FBBF24", Pick("确认恢复至操作前", "Restore previous state")),
            RecoveryItemStatus.CleanupOnly => (Pick("仅清理残留", "Cleanup only"), "#0E293D", "#7DD3FC", Pick("确认收口并清理", "Clean up temporary files")),
            RecoveryItemStatus.ExternalModified => (Pick("外部已改动 · 需人工核对", "External changes · review needed"), "#351618", "#FCA5A5", Pick("禁止自动覆盖", "Overwrite blocked")),
            RecoveryItemStatus.IncompleteOrCorrupted => (Pick("信息不完整 / 日志损坏", "Incomplete or damaged record"), "#351618", "#FCA5A5", Pick("无法自动恢复", "Manual review required")),
            RecoveryItemStatus.ActiveInOtherProcess => (Pick("其他实例处理中", "In use by another instance"), "#2A1842", "#DDD6FE", Pick("等待持锁方完成", "Wait for the other instance")),
            RecoveryItemStatus.Completed => (Pick("已完成", "Completed"), "#112E1D", "#4ADE80", Pick("无需操作", "No action needed")),
            RecoveryItemStatus.RolledBack => (Pick("已回滚", "Rolled back"), "#1E293B", "#94A3B8", Pick("无需操作", "No action needed")),
            _ => (candidate.Status.ToString(), "#1E293B", "#94A3B8", Pick("无法操作", "Unavailable")),
        };

        var hasMergedChild = !string.IsNullOrWhiteSpace(candidate.ChildConfigOperationId)
                             || !string.IsNullOrWhiteSpace(candidate.ChildConfigJournalPath);
        var childId = candidate.ChildConfigOperationId ?? System.IO.Path.GetFileNameWithoutExtension(candidate.ChildConfigJournalPath);
        var childNotice = hasMergedChild
            ? Pick($"配置操作 {childId} 将一并恢复，无需重复撤销。", $"Settings change {childId} will be restored in the same step.")
            : string.Empty;

        // Recovery records are written by the infrastructure in the original language.
        // Keep those records intact and explain their operation and safety state separately.
        var summary = candidate.Summary;
        if (english && HasChineseText(summary))
        {
            summary = candidate.Kind switch
            {
                RecoveryItemKind.OverridePatchTransaction => "Override patch update",
                RecoveryItemKind.LibraryPreparation => "Interrupted preparation. The game configuration was not committed.",
                RecoveryItemKind.InspectionFailure => "Could not read all recovery records",
                RecoveryItemKind.LibraryTransaction => summary switch
                {
                    "本地工坊代理" => "Local Workshop staging",
                    "外观与音效合包" => "Cosmetic and audio bundles",
                    "材质着色器修复" => "VMT shader fix",
                    "退订后的本地清理（不改变 Steam 订阅）" => "Local cleanup after unsubscribing. Steam subscriptions stay unchanged.",
                    "联机包导入" => "Mod pack import",
                    _ => "Library operation",
                },
                _ => "addonlist.txt configuration change",
            };
        }

        static bool HasChineseText(string text) => text.Any(c => c is >= '一' and <= '龥');
        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(candidate.Detail))
        {
            var detail = candidate.Detail!;
            if (english && HasChineseText(detail))
            {
                detail = (candidate.Kind, candidate.Status) switch
                {
                    (RecoveryItemKind.InspectionFailure, _) => "Check access to the data folder, then inspect recovery records again.",
                    (RecoveryItemKind.LibraryPreparation, RecoveryItemStatus.CleanupOnly) =>
                        "Only verified temporary files and preparation records will be removed. Original mods and settings stay untouched.",
                    (RecoveryItemKind.LibraryPreparation, RecoveryItemStatus.ExternalModified) =>
                        "A temporary file is incomplete or changed. Review or move it before inspecting again.",
                    (_, RecoveryItemStatus.ExternalModified) => "Files changed outside the manager. Back them up and review the differences before continuing.",
                    (_, RecoveryItemStatus.ActiveInOtherProcess) => "Wait for the other operation to finish and inspect again.",
                    (_, RecoveryItemStatus.IncompleteOrCorrupted) => "The record or its backup could not be verified. Check the diagnostic log before making changes.",
                    (_, RecoveryItemStatus.CleanupOnly) => "Clean up remaining temporary files and close the record. No rollback is needed.",
                    (_, RecoveryItemStatus.Recoverable) => "Restore the previous version after checking that files still match the reviewed operation.",
                    _ => statusLabel,
                };
            }
            detailParts.Add(detail);
        }

        if (!string.IsNullOrWhiteSpace(candidate.LockOwner))
        {
            detailParts.Add(Pick($"锁持有者：{candidate.LockOwner}", $"Locked by {candidate.LockOwner}"));
        }

        if (candidate.ExternalModifiedFiles.Count > 0)
        {
            detailParts.Add(Pick($"外部改动文件：{string.Join("、", candidate.ExternalModifiedFiles)}",
                $"Changed files — {string.Join(", ", candidate.ExternalModifiedFiles)}"));
        }

        if (detailParts.Count == 0)
        {
            detailParts.Add(Pick($"阶段：{candidate.Stage ?? "未知"}", $"Stage — {candidate.Stage ?? "unknown"}"));
        }

        return new RecoveryItemPresentation
        {
            Candidate = candidate,
            KindBadgeText = kindBadge,
            StatusBadgeText = statusLabel,
            StatusBadgeBg = bg,
            StatusBadgeFg = fg,
            ActionButtonText = actionLabel,
            CanConfirmAction = candidate.CanAutoRecover,
            HasMergedChildConfig = hasMergedChild,
            MergedChildNotice = childNotice,
            DisplaySummary = summary,
            DetailText = string.Join(english ? " · " : " ｜ ", detailParts),
        };
    }

    /// <summary>G5：格式化覆盖补丁应用成功提示，若有历史失效源 VPK 复用提醒，必须诚实以 warning 展示。</summary>
    public static (string Message, string Severity) FormatOverrideApplyToast(
        OverrideApplyResult result,
        string winnerDisplayName)
    {
        ArgumentNullException.ThrowIfNull(result);

        var baseMsg =
            $"无损覆盖补丁已生效（共 {result.TotalBundledFiles} 个文件，已写入 addons\\{ConflictOverrideService.PatchFileName}）：「{winnerDisplayName}」已优先覆盖此冲突，当前已标记为「已补丁兼容」";

        if (result.Warnings.Count > 0)
        {
            var warningSummary = string.Join("；", result.Warnings);
            return ($"{baseMsg}。注意（{result.Warnings.Count} 条历史规则提醒）：{warningSummary}", "warning");
        }

        return ($"{baseMsg}。", "success");
    }

    internal static string BuildSummaryHeadline(int total, int autoRecoverable, int manualOnly, bool english = false)
    {
        if (total == 0) return string.Empty;

        if (english)
            return $"Ready for recovery or cleanup — {autoRecoverable}. Needs review — {manualOnly}. No files were changed during this check.";
        var parts = new List<string> { $"发现 {total} 项未完成的操作，检查时未修改文件。" };
        if (autoRecoverable > 0) parts.Add($"可恢复或清理 {autoRecoverable} 项");
        if (manualOnly > 0) parts.Add($"需核对或等待其他程序完成 {manualOnly} 项");
        return string.Join(" · ", parts);
    }

    private static string ComputeSignature(string normalizedRoot, IReadOnlyList<RecoveryCandidate> items)
    {
        var entries = items
            .OrderBy(i => i.OperationId, StringComparer.Ordinal)
            .Select(i => $"{i.Kind}:{i.OperationId}:{i.Status}:{i.Stage}:{i.ChildConfigOperationId}");
        return normalizedRoot + "||" + string.Join("|", entries);
    }
}
