using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Operations;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== STARTUP RECOVERY (B2 READ-ONLY CHECK & CONFIRMED RECOVERY) ====================
    public ObservableCollection<RecoveryCandidateViewModel> StartupRecoveryItems { get; } = new();
    [ObservableProperty] private bool _isStartupRecoveryDialogOpen;
    [ObservableProperty] private string _startupRecoverySummaryText = string.Empty;

    public bool HasPendingStartupRecovery => StartupRecoveryItems.Count > 0;
    public bool HasAutoRecoverableStartupItems => _recoveryCoordinator.AutoRecoverableCount > 0;
    public string StartupRecoveryBadgeText => Loc.Pick($"待核对操作 ({StartupRecoveryItems.Count})", $"Recovery ({StartupRecoveryItems.Count})");

    partial void OnIsStartupRecoveryDialogOpenChanged(bool value) =>
        OnPropertyChanged(nameof(IsAnyModalOpen));

    // ==================== STARTUP RECOVERY COMMANDS (B2) ====================
    private async Task<bool> RunStartupRecoveryInspectionAsync(GameInstallation installation, bool forceOpenIfActionable)
    {
        try
        {
            var pending = _recoveryCoordinator.CopyForOperation();
            var outcome = await Task.Run(() =>
                pending.InspectForInstallation(installation, forceOpenIfActionable));

            if (!ReferenceEquals(_installation, installation))
            {
                return false;
            }

            _recoveryCoordinator = pending;
            SyncStartupRecoveryProperties();
            if (outcome.HasActionableItems)
            {
                DiagnosticLogs.Add($"[recovery] {outcome.SummaryHeadline}");
                foreach (var item in outcome.ActionableItems)
                    DiagnosticLogs.Add($"[recovery] {item.Candidate.OperationId} · {item.Candidate.Summary} · {item.Candidate.Detail}");
            }
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[recovery] 启动只读体检异常：{ex.GetType().Name}: {ex.Message}");
            _recoveryCoordinator.ResetForNoInstallation();
            SyncStartupRecoveryProperties();
            ShowToast(Loc.Pick("未能检查恢复记录，请查看诊断日志后重试。",
                "Recovery check failed. Review the diagnostic log and retry."), "error");
            return false;
        }
    }

    private void RefreshRecoveryText()
    {
        StartupRecoveryItems.Clear();
        foreach (var item in _recoveryCoordinator.ActionableItems)
        {
            StartupRecoveryItems.Add(new RecoveryCandidateViewModel(
                StartupRecoveryCoordinator.DescribeCandidate(item.Candidate, Loc.IsEnglish)));
        }
        StartupRecoverySummaryText = StartupRecoveryCoordinator.BuildSummaryHeadline(StartupRecoveryItems.Count,
            _recoveryCoordinator.AutoRecoverableCount, _recoveryCoordinator.ManualAttentionCount, Loc.IsEnglish);
    }

    private void SyncStartupRecoveryProperties()
    {
        RefreshRecoveryText();
        IsStartupRecoveryDialogOpen = _recoveryCoordinator.IsDialogOpen;
        OnPropertyChanged(nameof(HasPendingStartupRecovery));
        OnPropertyChanged(nameof(HasAutoRecoverableStartupItems));
        OnPropertyChanged(nameof(StartupRecoveryBadgeText));
    }

    [RelayCommand]
    private void OpenStartupRecoveryDialog()
    {
        if (!IsBusy && _recoveryCoordinator.OpenDialogIfActionable())
        {
            IsStartupRecoveryDialogOpen = true;
        }
    }

    [RelayCommand]
    private void DismissStartupRecoveryDialog()
    {
        if (IsBusy) return;
        _recoveryCoordinator.DismissDialog();
        IsStartupRecoveryDialogOpen = false;
    }

    [RelayCommand]
    private async Task InspectStartupRecoveryNowAsync()
    {
        if (_installation is null || IsBusy) return;
        var lease = BeginBusy("inspect-recovery", Loc.Pick("正在检查恢复记录…", "Inspecting recovery records…"));
        try
        {
            var inspected = await RunStartupRecoveryInspectionAsync(_installation, forceOpenIfActionable: true);
            if (inspected && !HasPendingStartupRecovery)
                ShowToast(Loc.Pick("只读体检完成，当前游戏目录没有未完成的操作记录。",
                    "No unfinished operations were found in this library."), "success");
        }
        finally { EndBusy(ref lease); }
    }

    // Recovery precedes ownership confirmation. An active, unchanged session is still required.
    private bool CanRecoverNow()
    {
        if (IsBusy || _installation is null) return false;
        if (!IsAccountCurrent())
        {
            MarkAccountStale();
            ShowToast(AccountNotice, "warning");
            return false;
        }
        if (IsLaunchPending || IsGameRunning || IsReadOnlyMode || _indexFault is not null || IsGameDirectoryReadOnly)
        {
            ShowLocalizedToast("请先退出游戏并确认目录和索引可写，再核对恢复记录。",
                "Exit the game and check write access to the game and index before recovering.", "warning");
            return false;
        }
        FlushWorkspaceBeforeTransition();
        if (!_workspaceAutoSave.HasUnsavedChanges) return true;
        ShowLocalizedToast("请先保存当前草稿，再恢复操作。", "Save pending edits before recovery.", "warning");
        return false;
    }

    private async Task ReviewExternalChangeAsync(GameInstallation game, RecoveryCandidate candidate)
    {
        var decision = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("保留当前清单并归档记录？", "Keep the current list and archive this record?"),
            Message = Loc.Pick("请先核对当前清单、快照及替换备份。归档仅停止此记录的恢复提醒，不覆盖、删除或还原任何游戏文件。确认保留当前版本后再继续。",
                "Check the current list, snapshot and backups first. Archiving dismisses this record without replacing, deleting or restoring any game files."),
            DetailText = candidate.JournalPath,
            PrimaryButtonText = Loc.Pick("保留当前清单并归档", "Keep and archive"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel,
            Tone = Tone.Pending,
        });
        if (decision != ConfirmResult.Primary || !ReferenceEquals(_installation, game) || !CanRecoverNow()) return;
        var lease = BeginBusy("archive-recovery", Loc.Pick("正在核对记录…", "Checking recovery record…"));
        try
        {
            var done = await Task.Run(() => new OperationRecoveryService(_workDirectory).ArchiveReviewedConflict(game, candidate));
            if (!await RunStartupRecoveryInspectionAsync(game, forceOpenIfActionable: true)) return;
            if (done) ShowLocalizedToast("记录已归档，清单和备份未更改。", "Record archived. List and backups preserved.", "success");
            else ShowLocalizedToast("记录或清单已变化，请重新检查。", "Record or list changed. Review it again.", "warning");
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[recovery] {ex.Message}");
            ShowLocalizedToast("无法归档，请检查文件与权限后重试。", "Could not archive. Check files and permissions.", "warning");
        }
        finally { EndBusy(ref lease); }
    }

    [RelayCommand]
    private async Task RecoverStartupCandidateAsync(RecoveryCandidateViewModel? item)
    {
        if (item is null || _installation is null || !CanRecoverNow()) return;
        if (item.Candidate.CanArchive)
        {
            await ReviewExternalChangeAsync(_installation, item.Candidate);
            return;
        }

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", Loc.Pick($"正在核对并恢复操作 {item.OperationId}…", $"Checking and restoring {item.OperationId}…"));
        try
        {
            var english = Loc.IsEnglish;
            var pending = _recoveryCoordinator.CopyForOperation();
            var outcome = await Task.Run(() =>
                pending.RecoverCandidate(installation, item.Candidate, requireGameStopped: true, english: english));

            if (!ReferenceEquals(_installation, installation)) return;
            _recoveryCoordinator = pending;
            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                if (!await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: false)) return;
            }

            if (outcome.RawMessage is { Length: > 0 } raw) DiagnosticLogs.Add($"[recovery] {raw}");
            ShowToast(outcome.ToastMessage, outcome.ToastSeverity);
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[recovery] {ex.GetType().Name}: {ex.Message}");
            ShowToast(Loc.Pick($"恢复操作异常：{ex.Message}", "Recovery failed. Check the diagnostic log before retrying."), "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RecoverAllSafeStartupItemsAsync()
    {
        if (_installation is null || !HasAutoRecoverableStartupItems || !CanRecoverNow()) return;

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", Loc.Pick("正在核对并恢复可安全处理的项目…", "Checking and restoring eligible items…"));
        try
        {
            var english = Loc.IsEnglish;
            var pending = _recoveryCoordinator.CopyForOperation();
            var outcome = await Task.Run(() =>
                pending.RecoverAllSafe(installation, requireGameStopped: true, english: english));

            if (!ReferenceEquals(_installation, installation)) return;
            _recoveryCoordinator = pending;
            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                if (!await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: false)) return;
            }

            if (outcome.RawMessage is { Length: > 0 } raw) DiagnosticLogs.Add($"[recovery] {raw}");
            ShowToast(outcome.ToastMessage, outcome.ToastSeverity);
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[recovery] {ex.GetType().Name}: {ex.Message}");
            ShowToast(Loc.Pick($"批量恢复异常：{ex.Message}", "Recovery failed. Check the diagnostic log before retrying."), "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }
}
