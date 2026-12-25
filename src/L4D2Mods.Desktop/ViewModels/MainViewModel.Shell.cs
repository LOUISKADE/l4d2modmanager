using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private void OnBusyCoordinatorStateChanged(bool isBusy, string message)
    {
        IsBusy = isBusy;
        BusyMessage = message;
        OnPropertyChanged(nameof(IsDraftPreviewRunning));
    }

    private BusyLease BeginBusy(string category, string message) =>
        _busyCoordinator.Acquire(category, message);

    private void UpdateBusy(BusyLease lease, string message) =>
        _busyCoordinator.UpdateMessage(lease, message);

    private void EndBusy(ref BusyLease lease)
    {
        if (lease.Token <= 0) return;
        var current = lease;
        lease = default;
        _busyCoordinator.Release(current);
    }

    // ==================== NAVIGATION ====================
    // 首页默认为方案选择（Home），打开即可一键选今天要玩的方案
    [ObservableProperty] private string _activeSection = "Home";

    partial void OnActiveSectionChanged(string value)
    {
        // §6.7：停留冲突页期间保持条目不重排；离开或再次进入冲突页时按最新状态重新归序
        if (string.Equals(value, "Conflicts", StringComparison.OrdinalIgnoreCase) && _allConflicts.Count > 0)
        {
            RebuildConflictSubjects(allowReorder: true);
        }
    }

    [RelayCommand]
    private void Navigate(string section)
    {
        if (!string.IsNullOrWhiteSpace(section))
        {
            ActiveSection = section;
        }
    }

    // ==================== BUSY & TOAST ====================
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyMessage = string.Empty;
    [ObservableProperty] private string _statusLine = "准备就绪";
    [ObservableProperty] private string? _toastMessage;
    [ObservableProperty] private Tone _toastTone = Tone.Ok;

    public bool IsNotBusy => !IsBusy;
    public bool IsDraftPreviewRunning => _busyCoordinator.HasActiveCategory(DraftConflictPreviewCoordinator.PreviewBusyCategory);
    public bool HasToast => !string.IsNullOrWhiteSpace(ToastMessage);

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotBusy));
        OnPropertyChanged(nameof(CanExportNow));
    }

    partial void OnToastMessageChanged(string? value) => OnPropertyChanged(nameof(HasToast));

    [RelayCommand]
    private void DismissToast()
    {
        _lastToastWasFreshDraftPreviewSuccess = false;
        ToastMessage = null;
    }

    public void ShowToast(string message, string severity = "info")
    {
        _lastToastWasFreshDraftPreviewSuccess = false;
        ToastMessage = message;
        ToastTone = severity switch
        {
            "success" => Tone.Ok,
            "warning" => Tone.Pending,
            "error" => Tone.Danger,
            _ => Tone.Patched,
        };
    }

    // ==================== ATTRIBUTION & ANTI-RESALE NOTICE ====================
    public string BrandShortText => AppAttributionGuard.BrandShort;
    public string WatermarkStampText => AppAttributionGuard.WatermarkStamp;
    public string AntiResaleNoticeText => AppAttributionGuard.AntiResaleNotice;

    [RelayCommand]
    private void ShowAttributionNotice()
    {
        ShowToast(AntiResaleNoticeText, "info");
    }

    // ==================== BACKGROUND STATUS PILL (v3.0 B4) ====================
    [ObservableProperty] private string _backgroundStatusText = string.Empty;
    [ObservableProperty] private Tone _backgroundStatusTone = Tone.Neutral;
    [ObservableProperty] private bool _isBackgroundStatusPopoverOpen;

    public bool HasBackgroundIssue => !string.IsNullOrWhiteSpace(BackgroundStatusText) && BackgroundStatusTone == Tone.Danger;

    partial void OnBackgroundStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasBackgroundIssue));
        if (!HasBackgroundIssue)
        {
            IsBackgroundStatusPopoverOpen = false;
        }
    }

    partial void OnBackgroundStatusToneChanged(Tone value)
    {
        OnPropertyChanged(nameof(HasBackgroundIssue));
        if (!HasBackgroundIssue)
        {
            IsBackgroundStatusPopoverOpen = false;
        }
    }

    [RelayCommand]
    private void ToggleBackgroundStatusPopover()
    {
        if (!HasBackgroundIssue)
        {
            IsBackgroundStatusPopoverOpen = false;
            return;
        }

        IsBackgroundStatusPopoverOpen = !IsBackgroundStatusPopoverOpen;
    }

    [RelayCommand]
    private void CloseBackgroundStatusPopover() => IsBackgroundStatusPopoverOpen = false;

    [RelayCommand]
    private async Task RetryBackgroundSyncAsync()
    {
        IsBackgroundStatusPopoverOpen = false;
        if (SyncWorkshopMetadataCommand.CanExecute(null))
        {
            await SyncWorkshopMetadataCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private void DismissBackgroundStatus() => ClearBackgroundStatus();

    private void ReportBackgroundFailure(string message)
    {
        BackgroundStatusText = message;
        BackgroundStatusTone = Tone.Danger;
    }

    private void ClearBackgroundStatus()
    {
        BackgroundStatusText = string.Empty;
        BackgroundStatusTone = Tone.Neutral;
        IsBackgroundStatusPopoverOpen = false;
    }

    // ==================== PENDING DOCK RECEIPT & VISIBILITY ====================
    [ObservableProperty] private bool _isApplyReceiptVisible;
    [ObservableProperty] private string _lastApplySummaryText = string.Empty;
    [ObservableProperty] private DateTimeOffset? _lastAppliedUtc;

    public bool ShouldShowPendingDock =>
        HasPendingChanges
        || IsApplyReceiptVisible
        || HasPendingStartupRecovery
        || HasWorkspaceConcurrencyConflict
        || HasUnassignedLegacyWorkspace;

    public bool CanApplyDraftNow => IsNotBusy && !IsGameRunning && HasPendingChanges;

    public bool HasActivityItems => Activity.Items.Count > 0;

    [RelayCommand]
    private void DismissApplyReceipt() => IsApplyReceiptVisible = false;

    [RelayCommand]
    private void NavigateToActivity(ActivityEntry? entry)
    {
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.TargetSection))
        {
            ActiveSection = entry.TargetSection;
        }
    }

    internal void NotifyDraftAppliedForShell()
    {
        LastAppliedUtc = DateTimeOffset.UtcNow;
        LastApplySummaryText = "已写入 addonlist.txt · 已保存备份快照";
        IsApplyReceiptVisible = true;
    }

    private void OnActivityItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasActivityItems));

    private void OnShellAndHomeDependencyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HasPendingChanges):
                if (HasPendingChanges && IsApplyReceiptVisible)
                {
                    IsApplyReceiptVisible = false;
                }

                OnPropertyChanged(nameof(ShouldShowPendingDock));
                OnPropertyChanged(nameof(CanApplyDraftNow));
                break;

            case nameof(IsApplyReceiptVisible):
            case nameof(HasPendingStartupRecovery):
            case nameof(HasWorkspaceConcurrencyConflict):
            case nameof(HasUnassignedLegacyWorkspace):
                OnPropertyChanged(nameof(ShouldShowPendingDock));
                break;

            case nameof(IsBusy):
            case nameof(IsGameRunning):
                OnPropertyChanged(nameof(CanApplyDraftNow));
                break;

            case nameof(EnabledModCount):
            case nameof(TotalModCount):
            case nameof(ConflictPathCount):
            case nameof(IsVmtFixInstalled):
            case nameof(CoopFastJoinState):
            case nameof(ActiveProfileId):
            case nameof(HasInstallation):
            case nameof(IsReadOnlyMode):
            case nameof(LastAppliedUtc):
                NotifyHomeHeroPropertiesChanged();
                break;
        }
    }

    // ==================== v3.0 SHELL CHILD VIEWMODELS & MODAL HOST ====================
    public ConfirmDialogViewModel Confirm { get; } = new();
    public CommandPaletteViewModel Palette { get; } = new();
    public PendingChangeListViewModel PendingChanges { get; } = new();

    public bool IsConfirmOpen => Confirm.IsOpen;
    public bool IsCommandPaletteOpen => Palette.IsOpen;

    public bool IsAnyModalOpen =>
        IsProfileEditorOpen
        || IsOverrideConfirmOpen
        || IsCrashDialogOpen
        || IsStartupRecoveryDialogOpen
        || IsConfirmOpen
        || IsCommandPaletteOpen;

    private void OnShellChildModalStateChanged()
    {
        OnPropertyChanged(nameof(IsConfirmOpen));
        OnPropertyChanged(nameof(IsCommandPaletteOpen));
        OnPropertyChanged(nameof(IsAnyModalOpen));
    }

    /// <summary>
    /// 统一 Esc 逐层关闭最顶层模态（§6.6）：
    /// 确认框 > 命令面板 > 启动恢复体检 > 覆盖补丁确认 > 方案编辑器 > 崩溃报告。
    /// 返回 true 表示已消费 Esc 并关闭了一层遮罩。
    /// </summary>
    public bool CloseTopModal()
    {
        if (Confirm.IsOpen)
        {
            Confirm.CancelCommand.Execute(null);
            return true;
        }

        if (Palette.IsOpen)
        {
            Palette.Close();
            return true;
        }

        if (IsStartupRecoveryDialogOpen)
        {
            DismissStartupRecoveryDialogCommand.Execute(null);
            return true;
        }

        if (IsOverrideConfirmOpen)
        {
            CancelOverridePatchCommand.Execute(null);
            return true;
        }

        if (IsProfileEditorOpen)
        {
            CloseProfileEditorCommand.Execute(null);
            return true;
        }

        if (IsCrashDialogOpen)
        {
            CloseCrashDialogCommand.Execute(null);
            return true;
        }

        return false;
    }

    [RelayCommand]
    private void ToggleCommandPalette()
    {
        if (Palette.IsOpen)
        {
            Palette.Close();
            return;
        }

        OpenCommandPalette();
    }

    [RelayCommand]
    private void OpenCommandPalette()
    {
        if (IsAnyModalOpen && !Palette.IsOpen)
        {
            return;
        }

        IsBackgroundStatusPopoverOpen = false;

        var entries = new List<PaletteEntry>
        {
            new() { Id = "nav:home", Kind = PaletteItemKind.Page, Title = "前往：方案选择", Subtitle = "首页方案卡与最近活动", SearchKeywords = "home loadout profiles", Execute = () => ActiveSection = "Home" },
            new() { Id = "nav:mods", Kind = PaletteItemKind.Page, Title = "前往：附加内容", Subtitle = "全部本机与工坊 MOD 列表", SearchKeywords = "mods library addons", Execute = () => ActiveSection = "Mods" },
            new() { Id = "nav:conflicts", Kind = PaletteItemKind.Page, Title = "前往：冲突混搭", Subtitle = "对象混搭矩阵与覆盖补丁", SearchKeywords = "conflicts mix patch", Execute = () => ActiveSection = "Conflicts" },
            new() { Id = "nav:share", Kind = PaletteItemKind.Page, Title = "前往：联机分享", Subtitle = "导出离线包与导入朋友清单", SearchKeywords = "share export import pack", Execute = () => ActiveSection = "Profiles" },
            new() { Id = "nav:diag", Kind = PaletteItemKind.Page, Title = "前往：插件与诊断", Subtitle = "外观与隐私设置、安全屋插件舱、崩溃诊断", SearchKeywords = "diagnostics settings theme privacy plugins crash", Execute = () => ActiveSection = "Diagnostics" },
            new() { Id = "act:refresh", Kind = PaletteItemKind.Action, Title = "刷新 MOD 列表与索引", Subtitle = "重新扫描游戏目录并增量索引", ShortcutHint = "F5", SearchKeywords = "refresh reload scan", Execute = () => { if (RefreshAllCommand.CanExecute(null)) RefreshAllCommand.Execute(null); } },
            new() { Id = "act:launch", Kind = PaletteItemKind.Action, Title = "启动 Left 4 Dead 2", Subtitle = "调用 Steam 启动游戏（AppID 550）", ShortcutHint = "F9", Tone = Tone.Ok, SearchKeywords = "launch play game steam", Execute = () => { if (LaunchGameCommand.CanExecute(null)) LaunchGameCommand.Execute(null); } },
            new() { Id = "act:sync", Kind = PaletteItemKind.Action, Title = "同步工坊名称与查更新", Subtitle = "拉取创意工坊真实名称与远端更新时间", SearchKeywords = "workshop sync update", Execute = () => { if (SyncWorkshopMetadataCommand.CanExecute(null)) SyncWorkshopMetadataCommand.Execute(null); } },
            new() { Id = "act:new-profile", Kind = PaletteItemKind.Action, Title = "新建配装方案", Subtitle = "打开自由挑选器创建本地方案", SearchKeywords = "profile new create", Execute = () => OpenNewProfileEditorCommand.Execute(null) },
            new() { Id = "act:choose-bg", Kind = PaletteItemKind.Action, Title = "设置自定义背景图片…", Subtitle = "选择本地图片作为跨全主题自定义背景壁纸", SearchKeywords = "background wallpaper image 背景 壁纸 图片", Execute = () => ChooseBackgroundImageCommand.Execute(null) },
        };

        if (HasCustomBackground)
        {
            entries.Add(new PaletteEntry
            {
                Id = "act:clear-bg",
                Kind = PaletteItemKind.Action,
                Title = "清除自定义背景图片",
                Subtitle = "恢复当前主题纯色表面",
                SearchKeywords = "background clear remove wallpaper 清除 背景 壁纸",
                Execute = () => ClearBackgroundImageCommand.Execute(null),
            });
        }

        foreach (var preset in ThemeService.AllPresets)
        {
            var capturedPreset = preset;
            entries.Add(new PaletteEntry
            {
                Id = $"theme:{capturedPreset.Id}",
                Kind = PaletteItemKind.Action,
                Title = $"切换主题：{capturedPreset.DisplayName}（{capturedPreset.EnglishTag}）",
                Subtitle = $"{capturedPreset.PolarityLabel} · {capturedPreset.Description}",
                SearchKeywords = $"theme style 主题 风格 {capturedPreset.Id} {capturedPreset.DisplayName} {capturedPreset.EnglishTag} {capturedPreset.PolarityLabel}",
                Tone = string.Equals(CurrentTheme, capturedPreset.Id, StringComparison.OrdinalIgnoreCase) ? Tone.Ok : Tone.Neutral,
                Execute = () => SelectThemeCommand.Execute(capturedPreset.Id),
            });
        }

        if (HasPendingChanges)
        {
            entries.Add(new PaletteEntry
            {
                Id = "act:apply",
                Kind = PaletteItemKind.Action,
                Title = "应用待提交草稿更改",
                Subtitle = PendingSummaryText,
                ShortcutHint = "Ctrl+S",
                Tone = Tone.Pending,
                SearchKeywords = "apply save draft",
                Execute = () => { if (ApplyDraftCommand.CanExecute(null)) ApplyDraftCommand.Execute(null); },
            });
        }

        if (CanUndoLastApply)
        {
            entries.Add(new PaletteEntry
            {
                Id = "act:revert",
                Kind = PaletteItemKind.Action,
                Title = "撤销上次写入",
                Subtitle = "从最近一次操作快照恢复 addonlist.txt",
                Tone = Tone.Pending,
                SearchKeywords = "undo revert rollback",
                Execute = () => { if (RevertLastApplyCommand.CanExecute(null)) RevertLastApplyCommand.Execute(null); },
            });
        }

        foreach (var profile in Profiles)
        {
            var capturedProfile = profile;
            entries.Add(new PaletteEntry
            {
                Id = $"profile:{capturedProfile.Id}",
                Kind = PaletteItemKind.Action,
                Title = $"切换方案：{capturedProfile.Name}",
                Subtitle = $"载入草稿（包含 {capturedProfile.EnabledCount} 项启用 MOD）",
                SearchKeywords = $"profile loadout switch {capturedProfile.Role}",
                Tone = Tone.Neutral,
                Execute = () => SwitchProfileToDraftCommand.Execute(capturedProfile),
            });
        }

        foreach (var mod in _allMods)
        {
            var captured = mod;
            entries.Add(new PaletteEntry
            {
                Id = $"mod:{captured.StableKey}",
                Kind = PaletteItemKind.Mod,
                Title = captured.DisplayName,
                Subtitle = $"{captured.StatusLabel} · {captured.EffectSubtitle}",
                SearchKeywords = $"{captured.WorkshopId} {captured.AddonListKey} {captured.StableKey}",
                Tone = captured.StatusTone,
                Execute = () =>
                {
                    ActiveSection = "Mods";
                    SelectedMod = captured;
                },
            });
        }

        Palette.Open(entries);
    }

    // ==================== EXTERNAL FILE WATCH BANNER (C4) ====================
    [ObservableProperty] private bool _hasExternalFileChanges;
    [ObservableProperty] private string _externalFileChangeBannerText = string.Empty;
    [ObservableProperty] private bool _hasExternalWatchSourceWarning;

    public Tone ExternalFileChangeTone => HasExternalWatchSourceWarning ? Tone.Danger : Tone.Pending;

    partial void OnHasExternalWatchSourceWarningChanged(bool value) =>
        OnPropertyChanged(nameof(ExternalFileChangeTone));

    [RelayCommand]
    private void DismissExternalChangeBanner()
    {
        _watchNotification.DismissBanner();
        SyncExternalWatchProperties();
    }

    private void SyncExternalWatchProperties()
    {
        HasExternalFileChanges = _watchNotification.HasPendingNotification;
        ExternalFileChangeBannerText = _watchNotification.BannerText;
        HasExternalWatchSourceWarning = _watchNotification.HasSourceWarning;
    }

    private void OnAddonWatchBatchReady(AddonWatchBatch batch)
    {
        if (Volatile.Read(ref _shutdownExecuted) != 0)
        {
            return;
        }

        // BatchReady 在后台线程触发：严禁在后台线程修改 UI 属性或集合，统一派发回 UI 线程。
        DispatchToUi(() =>
        {
            if (Volatile.Read(ref _shutdownExecuted) != 0)
            {
                return;
            }

            var update = _watchNotification.HandleBatch(batch);
            if (!update.Accepted)
            {
                return;
            }

            SyncExternalWatchProperties();
            if (!string.IsNullOrWhiteSpace(update.SanitizedDiagnosticLine))
            {
                DiagnosticLogs.Add(update.SanitizedDiagnosticLine);
            }
        });
    }

    private async Task SwitchWatcherSafelyAsync(GameInstallation? installation)
    {
        if (Volatile.Read(ref _shutdownExecuted) != 0)
        {
            return;
        }

        try
        {
            if (installation is null)
            {
                await _watchController.StopAsync();
            }
            else
            {
                await _watchController.SwitchInstallationAsync(installation);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[watch] 监听状态切换降级（{ex.GetType().Name}），可继续手动点击刷新。");
        }
    }
}
