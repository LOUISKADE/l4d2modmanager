using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;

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
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.InspectForInstallation(installation, forceOpenIfActionable));

            if (_installation is null || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, installation.InstallRoot))
            {
                return false;
            }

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
        if (_recoveryCoordinator.OpenDialogIfActionable())
        {
            IsStartupRecoveryDialogOpen = true;
        }
    }

    [RelayCommand]
    private void DismissStartupRecoveryDialog()
    {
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

    [RelayCommand]
    private async Task RecoverStartupCandidateAsync(RecoveryCandidateViewModel? item)
    {
        if (item is null || _installation is null || IsBusy || !EnsureAccountCurrent()) return;

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", Loc.Pick($"正在核对并恢复操作 {item.OperationId}…", $"Checking and restoring {item.OperationId}…"));
        try
        {
            var english = Loc.IsEnglish;
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.RecoverCandidate(installation, item.Candidate, requireGameStopped: true, english: english));

            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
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
        if (_installation is null || IsBusy || !HasAutoRecoverableStartupItems || !EnsureAccountCurrent()) return;

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", Loc.Pick("正在核对并恢复可安全处理的项目…", "Checking and restoring eligible items…"));
        try
        {
            var english = Loc.IsEnglish;
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.RecoverAllSafe(installation, requireGameStopped: true, english: english));

            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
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
