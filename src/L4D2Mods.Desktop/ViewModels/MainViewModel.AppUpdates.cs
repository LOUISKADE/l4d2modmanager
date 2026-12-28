using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private AppUpdatesViewModel? _updates;
    public AppUpdatesViewModel Updates => _updates ??= new(
        _workDirectory, _shellService, CanNotifyAboutUpdates, StartVerifiedUpdateAsync);

    internal event Action? UpdateReadyToExit;
    internal bool CanNotifyAboutUpdates() => !IsBusy && !IsAnyModalOpen && !IsGameRunning &&
        !IsLaunchPending && !IsPatchApplyInProgress && !IsPrefetching && !IsSubscribing &&
        !IsDraftPreviewRunning && !IsVerifyingIndex && Volatile.Read(ref _shutdownExecuted) == 0;

    private async Task StartVerifiedUpdateAsync(string zip, string version)
    {
        await PrepareUpdateAsync();
        if (UpdateReadyToExit is null)
            throw new InvalidOperationException(Loc.Pick("当前窗口无法重启。", "This window cannot restart the app."));
        var lease = BeginBusy("app-update", Loc.Pick("正在准备安装更新…", "Preparing the update…"));
        try { await Task.Run(() => AppUpdateInstaller.Start(zip, version)); }
        finally { EndBusy(ref lease); }
        UpdateReadyToExit.Invoke();
    }

    internal async Task PrepareUpdateAsync()
    {
        EnsureUpdateAllowed();
        if (_installation is { } installation)
        {
            var lease = BeginBusy("app-recovery-check", Loc.Pick("正在核对恢复记录…", "Checking recovery records…"));
            try
            {
                if (!await RunStartupRecoveryInspectionAsync(installation, forceOpenIfActionable: false)
                    || !ReferenceEquals(_installation, installation))
                    throw new InvalidOperationException(Loc.Pick("无法核实恢复记录，请刷新后重试。",
                        "Could not verify recovery records. Refresh and retry."));
            }
            finally { EndBusy(ref lease); }
        }
        EnsureUpdateAllowed();
        FlushWorkspaceBeforeExit();
        if (!_workspaceAutoSave.IsPersistedConfirmed || _workspaceAutoSave.HasUnsavedChanges ||
            (HasPendingChanges && (!HasTrustedSnapshot || _installation is null ||
                _workspaceAutoSave.CurrentBaseline.ContentDigest !=
                    Infrastructure.Profiles.WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot()))))
            throw new InvalidOperationException(Loc.Pick("草稿尚未安全保存，请先检查工作区。", "Save or review the workspace draft before restarting."));
        (Activity as ActivityLogService)?.FlushNow();
    }

    private void EnsureUpdateAllowed()
    {
        if (IsGameRunning || IsLaunchPending)
            throw new InvalidOperationException(Loc.Pick("请先退出游戏，再重启管理器。", "Exit the game before restarting the manager."));
        if (HasPendingStartupRecovery)
            throw new InvalidOperationException(Loc.Pick("请先处理待核对的恢复记录。", "Review pending recovery records first."));
        if (!CanNotifyAboutUpdates())
            throw new InvalidOperationException(Loc.Pick("请完成当前操作并关闭弹窗后重试。", "Finish the current task and close dialogs before restarting."));
    }
}
