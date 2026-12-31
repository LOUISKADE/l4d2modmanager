using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.Coordinators;

public enum WorkspacePersistenceStatus
{
    Clean = 0,
    PendingSave = 1,
    Saved = 2,
    ConcurrencyConflict = 3,
    Failed = 4,
    CorruptedDiskBlocked = 5,
}

/// <summary>
/// A3 工作区自动保存状态机：
/// - 结合 verifier-bench 实测（1,000 MOD 单次 P95 = 6.26 ms），采用简洁同步写入 + 严格正确性守卫；
/// - 按规范化 InstallRoot 严格隔离，跨安装不串写；
/// - 维护单调变更序号 + 乐观并发基线，冲突时保留本地草稿并提示重新加载，绝不静默覆盖；
/// - 诚实区分「待保存」「已自动保存」「保存失败（仅本次运行有效）」「工作区冲突」与「损坏锁定」；
/// - 区分切目录/刷新/真正退出前刷盘与最小化到托盘（最小化不视为退出）。
/// </summary>
public sealed class WorkspaceAutoSaveCoordinator
{
    private readonly IWorkspaceStateStore _store;

    public WorkspaceAutoSaveCoordinator(IWorkspaceStateStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public string? CurrentInstallRoot { get; private set; }
    public WorkspaceBaseline CurrentBaseline { get; private set; } = WorkspaceBaseline.Empty;
    public long DirtySequence { get; private set; }
    public long LastSavedSequence { get; private set; }
    public WorkspacePersistenceStatus Status { get; private set; } = WorkspacePersistenceStatus.Clean;
    public string? LastErrorMessage { get; private set; }
    public bool IsCorruptedDiskLock { get; private set; }

    public WorkspaceStateSnapshot? UnsavedSnapshot { get; private set; }
    public WorkspaceStateSnapshot? LatestConflictDiskSnapshot { get; private set; }
    public WorkspaceBaseline? LatestConflictDiskBaseline { get; private set; }
    public IReadOnlyList<string> ConflictingDraftKeys { get; private set; } = Array.Empty<string>();

    public bool HasUnassignedLegacyState { get; private set; }
    public WorkspaceStateSnapshot? UnassignedLegacySnapshot { get; private set; }

    public bool HasConcurrencyConflict => Status == WorkspacePersistenceStatus.ConcurrencyConflict;
    public bool HasUnsavedChanges => DirtySequence > LastSavedSequence || Status is WorkspacePersistenceStatus.PendingSave or WorkspacePersistenceStatus.Failed or WorkspacePersistenceStatus.ConcurrencyConflict;
    public bool IsPersistedConfirmed => Status is WorkspacePersistenceStatus.Saved or WorkspacePersistenceStatus.Clean;

    public WorkspaceLoadResult LoadForInstallation(string installRoot, bool allowAutoAttributeLegacy)
    {
        var load = _store.LoadForInstallation(installRoot, allowAutoAttributeLegacy);

        CurrentInstallRoot = load.NormalizedInstallRoot;
        CurrentBaseline = load.Baseline;
        UnsavedSnapshot = null;
        DirtySequence = 0;
        LastSavedSequence = 0;
        LatestConflictDiskSnapshot = null;
        LatestConflictDiskBaseline = null;
        ConflictingDraftKeys = Array.Empty<string>();
        IsCorruptedDiskLock = load.IsAllCorrupted || load.IsUnsupportedVersion;
        LastErrorMessage = load.ErrorMessage;
        HasUnassignedLegacyState = load.HasUnassignedLegacyState;
        UnassignedLegacySnapshot = load.LegacySnapshot;
        Status = IsCorruptedDiskLock
            ? WorkspacePersistenceStatus.CorruptedDiskBlocked
            : WorkspacePersistenceStatus.Clean;

        return load;
    }

    public void ResetForNoInstallation()
    {
        CurrentInstallRoot = null;
        CurrentBaseline = WorkspaceBaseline.Empty;
        UnsavedSnapshot = null;
        DirtySequence = 0;
        LastSavedSequence = 0;
        Status = WorkspacePersistenceStatus.Clean;
        LastErrorMessage = null;
        IsCorruptedDiskLock = false;
        LatestConflictDiskSnapshot = null;
        LatestConflictDiskBaseline = null;
        ConflictingDraftKeys = Array.Empty<string>();
        HasUnassignedLegacyState = false;
        UnassignedLegacySnapshot = null;
    }

    public void MarkDirtyPending(WorkspaceStateSnapshot? snapshot = null)
    {
        if (snapshot is not null) UnsavedSnapshot = snapshot;
        DirtySequence++;
        if (Status != WorkspacePersistenceStatus.ConcurrencyConflict)
        {
            Status = WorkspacePersistenceStatus.PendingSave;
        }
    }

    public WorkspaceSaveResult SaveForInstallation(
        string installRoot,
        WorkspaceStateSnapshot snapshot,
        bool explicitUserAction,
        WorkspaceSaveMode mode = WorkspaceSaveMode.RejectOnConflict,
        bool retainOnFailure = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var normalizedTarget = GameInstallation.NormalizeInstallRoot(installRoot);
        if (string.IsNullOrEmpty(CurrentInstallRoot)
            || !string.Equals(CurrentInstallRoot, normalizedTarget, StringComparison.Ordinal)
            || (snapshot.InstallRoot is { Length: > 0 } root &&
                !string.Equals(GameInstallation.NormalizeInstallRoot(root), normalizedTarget, StringComparison.Ordinal)))
        {
            DirtySequence++;
            Status = WorkspacePersistenceStatus.Failed;
            LastErrorMessage = "工作区安装目录不匹配，已阻止跨目录保存。";
            return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.Failed, ErrorMessage = LastErrorMessage };
        }

        // Keep the last accepted edit available if a later checkbox event is rejected
        // after a save failure. Restoring only the disk baseline would lose that edit.
        // A proposed profile has not replaced the user's accepted edits yet.
        if (retainOnFailure) UnsavedSnapshot = snapshot;
        var targetSequence = ++DirtySequence;
        var isEmptySnapshot = snapshot.DraftOverrides.Count == 0 && snapshot.IgnoredConflictKeys.Count == 0;
        if (IsCorruptedDiskLock && (!explicitUserAction || isEmptySnapshot))
        {
            Status = WorkspacePersistenceStatus.CorruptedDiskBlocked;
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.CorruptedDiskBlocked,
                ErrorMessage = LastErrorMessage ?? "磁盘工作区文件及备份均损坏，已保留原文件未覆盖。",
            };
        }

        var expectedBaseline = CurrentBaseline;

        // 写入落盘前诚实处于「待保存」态
        Status = WorkspacePersistenceStatus.PendingSave;

        WorkspaceSaveResult result;
        try
        {
            result = _store.TrySaveForInstallation(
                normalizedTarget,
                snapshot with { InstallRoot = normalizedTarget },
                expectedBaseline,
                mode: mode,
                allowOverwriteCorrupted: explicitUserAction && !isEmptySnapshot);
        }
        catch (Exception ex)
        {
            result = new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = $"{ex.GetType().Name}: {ex.Message}",
            };
        }

        // 若保存期间已切目录或产生更新的脏序号，旧回调绝不能覆盖新状态或错误确认新版本已保存
        if (!string.Equals(CurrentInstallRoot, normalizedTarget, StringComparison.Ordinal))
        {
            return result;
        }

        if (result.Succeeded)
        {
            if (result.NewBaseline is not null)
            {
                CurrentBaseline = result.NewBaseline;
            }

            if (expectedBaseline.IsLegacyMigration)
            {
                HasUnassignedLegacyState = false;
                UnassignedLegacySnapshot = null;
            }

            IsCorruptedDiskLock = false;
            LastErrorMessage = null;
            LatestConflictDiskSnapshot = null;
            LatestConflictDiskBaseline = null;
            ConflictingDraftKeys = Array.Empty<string>();

            if (DirtySequence == targetSequence)
            {
                UnsavedSnapshot = null;
                LastSavedSequence = targetSequence;
                Status = WorkspacePersistenceStatus.Saved;
            }
            else
            {
                // 写期间又产生了更新的草稿，保持 PendingSave，不虚报已保存
                Status = WorkspacePersistenceStatus.PendingSave;
            }

            return result;
        }

        if (DirtySequence != targetSequence)
        {
            return result;
        }

        switch (result.Status)
        {
            case WorkspaceSaveStatus.ConcurrencyConflict:
                // 保留本地草稿不静默覆盖，记录磁盘最新快照供提示重新加载
                LatestConflictDiskSnapshot = result.CurrentOnDisk;
                LatestConflictDiskBaseline = result.CurrentOnDiskBaseline;
                ConflictingDraftKeys = result.ConflictingDraftKeys;
                LastErrorMessage = result.ErrorMessage ?? "检测到另一个实例已修改工作区，已保留本地草稿并停止覆盖，请重新加载。";
                Status = WorkspacePersistenceStatus.ConcurrencyConflict;
                break;

            case WorkspaceSaveStatus.CorruptedDiskBlocked:
                IsCorruptedDiskLock = true;
                LastErrorMessage = result.ErrorMessage ?? "磁盘工作区文件及备份均损坏，已阻止覆盖。";
                Status = WorkspacePersistenceStatus.CorruptedDiskBlocked;
                break;

            default:
                LastErrorMessage = result.ErrorMessage ?? "保存工作区状态失败。";
                Status = WorkspacePersistenceStatus.Failed;
                break;
        }

        return result;
    }

    /// <summary>
    /// 切目录前、刷新重载前或真正退出前调用：
    /// 仅对「待保存 / 曾瞬时失败」的脏状态重试落盘；
    /// 并发冲突与损坏锁定状态下绝不强行覆盖磁盘！
    /// 最小化到托盘不应调用本方法作为退出处理。
    /// </summary>
    public WorkspaceSaveResult? FlushPendingBeforeTransition(
        Func<WorkspaceStateSnapshot?> buildCurrentSnapshot,
        bool explicitUserAction = true)
    {
        ArgumentNullException.ThrowIfNull(buildCurrentSnapshot);

        if (string.IsNullOrEmpty(CurrentInstallRoot))
        {
            return null;
        }

        if (Status is WorkspacePersistenceStatus.Clean
            or WorkspacePersistenceStatus.Saved
            or WorkspacePersistenceStatus.ConcurrencyConflict
            or WorkspacePersistenceStatus.CorruptedDiskBlocked)
        {
            return null;
        }

        var snapshot = buildCurrentSnapshot();
        if (snapshot is null)
        {
            return null;
        }

        return SaveForInstallation(CurrentInstallRoot, snapshot, explicitUserAction);
    }

    public WorkspaceSaveResult ImportLegacyToCurrent(WorkspaceMigrationReview? confirmedReview = null)
    {
        if (string.IsNullOrEmpty(CurrentInstallRoot))
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = "当前未定位游戏目录，无法导入旧版工作区进度。",
            };
        }

        var result = _store.MigrateLegacyToInstallation(CurrentInstallRoot,
            overwriteExisting: confirmedReview is not null, confirmedReview: confirmedReview);
        // An unanswered prompt is not a failed workspace save. Cancel must preserve autosave.
        if (confirmedReview is null && result.MigrationReview is not null) return result;
        if (result.Succeeded)
        {
            if (result.NewBaseline is not null)
            {
                CurrentBaseline = result.NewBaseline;
            }

            HasUnassignedLegacyState = false;
            UnassignedLegacySnapshot = null;
            IsCorruptedDiskLock = false;
            LastErrorMessage = null;
            LatestConflictDiskSnapshot = null;
            LatestConflictDiskBaseline = null;
            ConflictingDraftKeys = Array.Empty<string>();
            UnsavedSnapshot = null;
            LastSavedSequence = DirtySequence;
            Status = WorkspacePersistenceStatus.Saved;
        }
        else if (result.Status == WorkspaceSaveStatus.ConcurrencyConflict)
        {
            LatestConflictDiskSnapshot = result.CurrentOnDisk;
            LatestConflictDiskBaseline = result.CurrentOnDiskBaseline;
            ConflictingDraftKeys = result.ConflictingDraftKeys;
            LastErrorMessage = result.ErrorMessage;
            Status = WorkspacePersistenceStatus.ConcurrencyConflict;
        }
        else
        {
            LastErrorMessage = result.ErrorMessage;
            Status = result.Status == WorkspaceSaveStatus.CorruptedDiskBlocked
                ? WorkspacePersistenceStatus.CorruptedDiskBlocked
                : WorkspacePersistenceStatus.Failed;
        }

        return result;
    }

    public WorkspaceSaveResult DismissLegacyState()
    {
        var result = _store.DismissLegacyState();
        if (result.Succeeded)
        {
            HasUnassignedLegacyState = false;
            UnassignedLegacySnapshot = null;
        }
        else
        {
            LastErrorMessage = result.ErrorMessage;
        }

        return result;
    }

    public string GetShortPersistenceLabel(bool english = false) => english ? Status switch
    {
        WorkspacePersistenceStatus.Saved => "Draft saved",
        WorkspacePersistenceStatus.PendingSave => "Draft awaiting save",
        WorkspacePersistenceStatus.ConcurrencyConflict => "Another window updated this workspace. Reload to review your local draft.",
        WorkspacePersistenceStatus.CorruptedDiskBlocked => "Workspace unreadable. Changes kept for this session only.",
        WorkspacePersistenceStatus.Failed => "Save failed. Changes kept for this session only.",
        _ => string.Empty,
    } : Status switch
    {
        WorkspacePersistenceStatus.Saved => "草稿已自动保存",
        WorkspacePersistenceStatus.PendingSave => "草稿待保存",
        WorkspacePersistenceStatus.ConcurrencyConflict => "工作区冲突（已保留本地草稿，请重新加载）",
        WorkspacePersistenceStatus.CorruptedDiskBlocked => "工作区无法读取，未覆盖（仅本次运行有效）",
        WorkspacePersistenceStatus.Failed => "草稿保存失败（仅本次运行有效）",
        _ => string.Empty,
    };

    public (string Message, string Severity) FormatActionOutcome(
        string actionDescription,
        string successSeverity = "info",
        string? savedExtraNote = null,
        bool english = false)
    {
        ArgumentNullException.ThrowIfNull(actionDescription);
        if (english)
        {
            var action = actionDescription.TrimEnd('.', ' ') + ". ";
            return Status switch
            {
                WorkspacePersistenceStatus.Saved => (
                    action + "Draft saved." + (string.IsNullOrWhiteSpace(savedExtraNote) ? "" : " " + savedExtraNote),
                    successSeverity),
                WorkspacePersistenceStatus.PendingSave => (action + "Draft awaiting save.", "warning"),
                WorkspacePersistenceStatus.ConcurrencyConflict => (action +
                    "Another window changed the workspace. Your edits are local to this session. Review them before reloading.", "warning"),
                WorkspacePersistenceStatus.CorruptedDiskBlocked => (action +
                    "Could not read the workspace or its backups. Files were preserved. Edits are local to this session.", "error"),
                WorkspacePersistenceStatus.Failed => (action +
                    "Could not save the draft. Changes are local to this session. Check the diagnostic log.", "error"),
                _ => (action + "Draft awaiting save.", "info"),
            };
        }

        return Status switch
        {
            WorkspacePersistenceStatus.Saved => (
                string.IsNullOrWhiteSpace(savedExtraNote)
                    ? $"{actionDescription}（草稿已自动保存）。"
                    : $"{actionDescription}（草稿已自动保存，{savedExtraNote}）。",
                successSeverity),
            WorkspacePersistenceStatus.PendingSave => (
                $"{actionDescription}（草稿待保存）。",
                "warning"),
            WorkspacePersistenceStatus.ConcurrencyConflict => (
                $"{actionDescription}，但检测到其他窗口已修改工作区，已保留本地草稿未覆盖磁盘，请重新加载（仅本次运行有效）。",
                "warning"),
            WorkspacePersistenceStatus.CorruptedDiskBlocked => (
                $"{actionDescription}，但工作区无法读取，已保留原文件未覆盖（仅本次运行有效）：{LastErrorMessage}",
                "error"),
            WorkspacePersistenceStatus.Failed => (
                $"{actionDescription}，但草稿保存失败（仅本次运行有效）：{LastErrorMessage}",
                "error"),
            _ => (
                $"{actionDescription}（草稿待保存）。",
                "info"),
        };
    }
}
