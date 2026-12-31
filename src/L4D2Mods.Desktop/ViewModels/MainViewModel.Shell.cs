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
    // Store display variants when the operation finishes. Never try to translate a rendered line,
    // which may legitimately contain a Chinese mod name, path or original error message.
    private readonly record struct UiMessage(string Chinese, string English)
    {
        public string Text => Loc.Pick(Chinese, English);
    }

    private UiMessage _status = new("准备就绪", "Ready");
    private UiMessage? _localizedToast;
    public string StatusLine => _status.Text;

    private void SetStatus(string chinese, string english)
    {
        _status = new(chinese, english);
        OnPropertyChanged(nameof(StatusLine));
    }

    private void ShowStatusToast(string severity = "info") =>
        ShowLocalizedToast(_status.Chinese, _status.English, severity);

    private void ShowLocalizedToast(string chinese, string english, string severity = "info")
    {
        ShowToast(Loc.Pick(chinese, english), severity);
        _localizedToast = new UiMessage(chinese, english);
    }

    private async Task<ConfirmResult> ConfirmLocalizedAsync(Func<ConfirmRequest> buildRequest, CancellationToken cancellationToken = default)
    {
        var openedFor = _accountStore;
        var choice = await ShowLocalizedConfirmationAsync(buildRequest, cancellationToken);
        if (choice == ConfirmResult.Cancel || openedFor is null) return choice;
        if (!ReferenceEquals(openedFor, _accountStore)) return ConfirmResult.Cancel;
        if (IsAccountCurrent()) return choice;
        MarkAccountStale();
        ShowToast(AccountNotice, "warning");
        return ConfirmResult.Cancel;
    }

    private async Task<ConfirmResult> ShowLocalizedConfirmationAsync(Func<ConfirmRequest> buildRequest, CancellationToken cancellationToken = default)
    {
        void RefreshPrompt(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(CurrentLanguage) && Confirm.IsOpen)
                Confirm.RefreshLabels(buildRequest());
        }

        PropertyChanged += RefreshPrompt;
        try { return await _dialogService.ConfirmAsync(buildRequest(), cancellationToken); }
        finally { PropertyChanged -= RefreshPrompt; }
    }
    [ObservableProperty] private string? _toastMessage;
    [ObservableProperty] private Tone _toastTone = Tone.Ok;

    public bool IsNotBusy => !IsBusy;
    public bool IsDraftPreviewRunning => _busyCoordinator.HasActiveCategory(DraftConflictPreviewCoordinator.PreviewBusyCategory);
    public bool HasToast => !string.IsNullOrWhiteSpace(ToastMessage);

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditAccountDraft));
        OnPropertyChanged(nameof(IsNotBusy));
        OnPropertyChanged(nameof(CanChangeVisibleMods));
        if (!HasInstallation) OnPropertyChanged(nameof(HeroProfileTitle));
        OnPropertyChanged(nameof(CanExportNow));
    }

    partial void OnToastMessageChanged(string? value) => OnPropertyChanged(nameof(HasToast));

    [RelayCommand]
    private void DismissToast()
    {
        _gameNotice = GameNotice.None;
        _lastToastWasFreshDraftPreviewSuccess = false;
        _localizedToast = null;
        ToastMessage = null;
    }

    public void ShowToast(string message, string severity = "info")
    {
        _gameNotice = GameNotice.None;
        _lastToastWasFreshDraftPreviewSuccess = false;
        _localizedToast = null;
        ToastMessage = message;
        ToastTone = severity switch
        {
            "success" => Tone.Ok,
            "warning" => Tone.Pending,
            "error" => Tone.Danger,
            _ => Tone.Patched,
        };
    }

    // ==================== ATTRIBUTION, VERSION & RESPONSIVE VIEWPORT (v3.5) ====================
    public string BrandShortText => AppAttributionGuard.BrandShort;
    public string WatermarkStampText => AppAttributionGuard.CurrentWatermarkStamp;
    public string AntiResaleNoticeText => AppAttributionGuard.CurrentAntiResaleNotice;
    public string AppVersionFull => AppVersionInfo.FullVersion;
    public string AppVersionTag => AppVersionInfo.DisplayTag;
    public string TitleBarSubText => Loc.Pick("安全屋", "Safehouse");
    public string WindowTitle => Loc.Pick(
        $"LEFT 4 DEAD 2 · 安全屋 MOD 管理器 {AppVersionTag}",
        $"LEFT 4 DEAD 2 · Safehouse Mod Manager {AppVersionTag}");
    public string AttributionVersionBadgeText => Loc.Pick(
        $"{AppVersionTag} 正版免费",
        $"{AppVersionTag} Free & Open Source");

    private double _viewportWidth = 1380.0;
    private double _viewportHeight = 820.0;

    public double ViewportWidth => _viewportWidth;
    public double ViewportHeight => _viewportHeight;

    private double EffectiveViewportWidth => _viewportWidth / Math.Max(0.85, FontScaleService.CurrentScale);

    public bool IsCompactWindow => _viewportWidth < 1120.0 || EffectiveViewportWidth < 1040.0;
    public bool IsUltraCompactWindow => _viewportWidth < 940.0 || EffectiveViewportWidth < 880.0;
    public bool UseCompactWorkspace => IsCompactWindow || _viewportHeight < 650;
    public double WorkspaceListMaxHeight => UseCompactWorkspace
        ? Math.Clamp(Math.Round(_viewportHeight * 0.56), 250, 620)
        : double.PositiveInfinity;
    public bool IsShortWindow => _viewportHeight < 660;
    public bool ShowLibraryControls => !IsCompactWindow || !ShowLibraryInspector;
    public bool ShowNavSummary => HasTrustedSnapshot && !IsShortWindow;
    public bool StackModBadges => IsCompactWindow || (_viewportWidth < 1350 && IsLibraryDrawerOpen) || FontScalePercent > 110;
    public bool CanLaunchGame => HasInstallation && !IsBusy && !IsGameRunning && !IsLaunchPending &&
        !NeedsAccountReview && !HasAddonListProblem && _indexFault is null;
    public bool ShowAccountReviewLockInDock => NeedsAccountReview && !IsGameRunning && !IsLaunchPending;

    private string? GameActionBlockReason()
    {
        if (!HasInstallation) return Loc.Pick("请先选择游戏目录。", "Select a game folder first.");
        if (IsGameRunning) return Loc.Pick("游戏正在运行，请先退出游戏。", "Exit the game before continuing.");
        if (IsLaunchPending) return Loc.Pick("正在等待游戏启动。", "Waiting for the game to start.");
        if (IsBusy) return Loc.Pick("请等待当前任务完成。", "Wait for the current task to finish.");
        if (_indexFault is not null) return DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null).Text;
        if (NeedsAccountReview) return Loc.Pick($"请先点击顶部「{ReviewAccountLabel}」确认账号与清单。",
            $"Click '{ReviewAccountLabel}' above to check the account and list.");
        return HasAddonListProblem ? AddonListProblemNotice : null;
    }

    public string LaunchGameToolTip => GameActionBlockReason() ?? Loc.Pick("启动 Left 4 Dead 2（F9）。", "Launch Left 4 Dead 2 (F9).");
    public string ApplyDraftToolTip => GameActionBlockReason() ?? Loc.Pick(
        "将当前草稿写入 addonlist.txt（Ctrl+S）。", "Apply pending draft changes to addonlist.txt (Ctrl+S).");
    public bool IsDiagnosticsSingleColumn => _viewportWidth < 1140.0 || EffectiveViewportWidth < 1060.0;
    public bool IsShareStacked => _viewportWidth < 980.0 || EffectiveViewportWidth < 920.0;
    public bool IsBackgroundPanelStacked => _viewportWidth < 1040.0 || EffectiveViewportWidth < 960.0;

    public double TitleBarHeight => FontScaleService.ComputeMetrics(FontScaleService.CurrentPercent).TitleBar;

    public System.Windows.GridLength NavRailWidth
    {
        get
        {
            var basePx = IsUltraCompactWindow
                ? 184.0
                : (IsCompactWindow ? 208.0 : 232.0);
            var px = IsUltraCompactWindow ? basePx : Math.Round(basePx * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.12));
            return new System.Windows.GridLength(px);
        }
    }

    public bool StackHomeMetrics => _viewportWidth < 1120 ||
        _viewportWidth - NavRailWidth.Value - 96 < 4 * 172 * FontScaleService.CurrentScale;
    private double HomeContentWidth => Math.Min(_viewportWidth - NavRailWidth.Value - 96, 1436);
    public bool ShowHomeHorizon => HomeContentWidth >= 520 * FontScaleService.CurrentScale;
    public double HorizonWidth => Math.Clamp(Math.Round(HomeContentWidth * (StackHomeMetrics ? 0.36 : 0.44)), 214, 540);
    public int HomeMetricsColumns => StackHomeMetrics ? 2 : 4;

    public int ProfileCardColumns
    {
        get
        {
            // Keep card gutters aligned with the hero, allowing for the scroll bar.
            var available = Math.Clamp(_viewportWidth - NavRailWidth.Value - 64, 460, 1480);
            var minCard = 300 * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.16);
            var fit = Math.Max(1, (int)(available / (minCard + 14)));
            return Math.Min(fit, Math.Clamp(ProfileCards.Count, 2, 4));
        }
    }

    public double ThemeCardWidth => Math.Round(214.0 * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.24));

    public double LibraryDrawerWidth
    {
        get
        {
            var stageWidth = Math.Max(520.0, _viewportWidth - NavRailWidth.Value - 48.0);
            return Math.Round(Math.Clamp(stageWidth * 0.36, 268.0, 420.0));
        }
    }

    public System.Windows.GridLength ConflictRailWidth
    {
        get
        {
            var stageWidth = Math.Max(520.0, _viewportWidth - NavRailWidth.Value - 40.0);
            var px = Math.Round(Math.Clamp(stageWidth * 0.28, 240.0, 344.0));
            return new System.Windows.GridLength(px);
        }
    }

    public System.Windows.GridLength ConflictMatrixCategoryWidth =>
        new(Math.Round(124.0 * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.25)));

    /// <summary>冲突混搭矩阵单列定宽：随可用舞台宽度与字号平滑缩放（192–248px），在横向 ScrollViewer 内防止无限撑开并保证长标题优雅换行。</summary>
    public double ConflictMatrixColumnWidth
    {
        get
        {
            var matrixArea = Math.Max(420.0, _viewportWidth - NavRailWidth.Value - ConflictRailWidth.Value - ConflictMatrixCategoryWidth.Value - 72.0);
            var idealFor3 = Math.Floor(matrixArea / 3.0);
            var minW = Math.Round(190.0 * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.15));
            var maxW = Math.Round(248.0 * Math.Clamp(FontScaleService.CurrentScale, 1.0, 1.15));
            return Math.Clamp(idealFor3, minW, maxW);
        }
    }

    public System.Windows.GridLength ShareSidePanelWidth
    {
        get
        {
            var stageWidth = Math.Max(520.0, _viewportWidth - NavRailWidth.Value - 64.0);
            var px = Math.Round(Math.Clamp(stageWidth * 0.38, 300.0, 430.0));
            return new System.Windows.GridLength(px);
        }
    }

    public void UpdateViewportSize(double width, double height)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }

        var nextWidth = Math.Round(width);
        var nextHeight = double.IsFinite(height) && height > 0 ? Math.Round(height) : _viewportHeight;
        if (Math.Abs(nextWidth - _viewportWidth) < 1.0 && Math.Abs(nextHeight - _viewportHeight) < 1.0)
        {
            return;
        }

        _viewportWidth = nextWidth;
        _viewportHeight = nextHeight;
        NotifyResponsiveLayoutProperties();
    }

    private bool _drawerCompact;
    private bool _wideDrawerOpen = true;
    private void NotifyResponsiveLayoutProperties()
    {
        if (IsCompactWindow != _drawerCompact)
        {
            _drawerCompact = IsCompactWindow;
            if (_drawerCompact) _wideDrawerOpen = IsLibraryDrawerOpen;
            IsLibraryDrawerOpen = !_drawerCompact && _wideDrawerOpen;
        }
        OnPropertyChanged(nameof(UseCompactWorkspace));
        OnPropertyChanged(nameof(WorkspaceListMaxHeight));
        OnPropertyChanged(nameof(IsShortWindow));
        OnPropertyChanged(nameof(ShowNavSummary));
        OnPropertyChanged(nameof(StackModBadges));
        OnPropertyChanged(nameof(ViewportWidth));
        OnPropertyChanged(nameof(ViewportHeight));
        OnPropertyChanged(nameof(IsCompactWindow));
        OnPropertyChanged(nameof(IsUltraCompactWindow));
        OnPropertyChanged(nameof(IsDiagnosticsSingleColumn));
        OnPropertyChanged(nameof(IsShareStacked));
        OnPropertyChanged(nameof(IsBackgroundPanelStacked));
        OnPropertyChanged(nameof(TitleBarHeight));
        OnPropertyChanged(nameof(NavRailWidth));
        OnPropertyChanged(nameof(ShowLibraryControls));
        OnPropertyChanged(nameof(ShowHomeHorizon));
        OnPropertyChanged(nameof(HorizonWidth));
        OnPropertyChanged(nameof(StackHomeMetrics));
        OnPropertyChanged(nameof(HomeMetricsColumns));
        OnPropertyChanged(nameof(ProfileCardColumns));
        OnPropertyChanged(nameof(ThemeCardWidth));
        OnPropertyChanged(nameof(LibraryDrawerWidth));
        OnPropertyChanged(nameof(ConflictRailWidth));
        OnPropertyChanged(nameof(ConflictMatrixCategoryWidth));
        OnPropertyChanged(nameof(ConflictMatrixColumnWidth));
        OnPropertyChanged(nameof(UseStackedMixChoices));
        OnPropertyChanged(nameof(ShareSidePanelWidth));
    }

    private void OnFontScaleChanged(int percent)
    {
        DispatchToUi(() =>
        {
            OnPropertyChanged(nameof(FontScalePercent));
            OnPropertyChanged(nameof(FontScaleText));
            OnPropertyChanged(nameof(FontScaleSummaryText));
            OnPropertyChanged(nameof(FontScalePresetKey));
            OnPropertyChanged(nameof(IsCustomFontScale));
            NotifyResponsiveLayoutProperties();
        });
    }

    // ==================== LIVE LANGUAGE SWITCHING (zh-CN / en-US) ====================
    public string CurrentLanguage => LocalizationService.CurrentLanguage;
    public bool IsEnglishUi => LocalizationService.IsEnglish;
    public string OpenConflictsCompactText => Loc.Pick($"{ConflictPathCount} 待处理", $"{ConflictPathCount} open");
    public string RemoteUpdatesBadgeText => Loc.Pick($"{RemoteUpdateCount} 项可更新", $"{RemoteUpdateCount} updates");

    private void ViewFilteredLibrary(string status, string scope = "All")
    {
        ClearFilters();
        StatusFilter = status;
        ScopeFilter = scope;
        if (IsCompactWindow) IsLibraryDrawerOpen = false;
        ActiveSection = "Mods";
    }

    [RelayCommand] private void ViewEnabledMods() => ViewFilteredLibrary("Enabled");
    [RelayCommand] private void ViewLobbyMods() => ViewFilteredLibrary("Enabled", "all");
    [RelayCommand] private void ViewProblemMods() => ViewFilteredLibrary("Broken");

    [RelayCommand]
    private void ViewOpenConflicts()
    {
        ConflictSearchText = string.Empty;
        ConflictSubjectFilter = "Open";
        _conflictSearchDebouncer.FlushNow();
        ActiveSection = "Conflicts";
    }

    [RelayCommand]
    private void ViewWorkshopUpdates()
    {
        ClearFilters();
        OnlyHasUpdate = true;
        if (IsCompactWindow) IsLibraryDrawerOpen = false;
        ActiveSection = "Mods";
    }

    [RelayCommand]
    private void SelectLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        LocalizationService.Apply(language, persist: true);
    }

    [RelayCommand]
    private void ToggleLanguage()
    {
        LocalizationService.ToggleLanguage(persist: true);
    }

    private void OnLanguageChanged(string language)
    {
        DispatchToUi(RefreshLocalizedBindings);
    }

    private void RefreshLocalizedBindings()
    {
        OnPropertyChanged(nameof(CurrentLanguage));
        if (Palette.IsOpen) OpenCommandPalette();
        _updates?.Refresh();
        RefreshWorkshopLabels();
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(LastApplySummaryText));
        OnPropertyChanged(nameof(ProfileEditorTitle));
        OnPropertyChanged(nameof(ExportPackName));
        OnPropertyChanged(nameof(PendingProfileBannerText));
        RefreshWorkspacePersistenceProperties();
        if (HasToast && _localizedToast is { } toast) ToastMessage = toast.Text;
        OnPropertyChanged(nameof(LocalizedOverridePreview));
        if (_recoveryCoordinator.ActionableItems.Count > 0) RefreshRecoveryText();
        NotifyLibraryZeroState();
        OnPropertyChanged(nameof(DisplayGameStatus));
        OnPropertyChanged(nameof(IsEnglishUi));
        OnPropertyChanged(nameof(ExtraFilterSummary));
        OnPropertyChanged(nameof(LastImportReceipt));
        RefreshImportPreviewText();
        OnPropertyChanged(nameof(TitleBarSubText));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(StartupRecoveryBadgeText));
        OnPropertyChanged(nameof(AttributionVersionBadgeText));
        OnPropertyChanged(nameof(FontScaleSummaryText));
        RefreshDiagnosticContextText();
        LoadCapabilities();
        OnPropertyChanged(nameof(WatermarkStampText));
        OnPropertyChanged(nameof(AntiResaleNoticeText));
        OnPropertyChanged(nameof(CurrentThemeSummary));
        OnPropertyChanged(nameof(ReducedMotionStatusText));
        OnPropertyChanged(nameof(CustomBackgroundFileName));
        OnPropertyChanged(nameof(BackgroundBlurText));
        OnPropertyChanged(nameof(DataRootModeText));
        OnPropertyChanged(nameof(DataRootHealthBadgeText));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
        OnPropertyChanged(nameof(MemoryBudgetBadgeText));
        OnPropertyChanged(nameof(LatestCrashBadgeText));
        OnPropertyChanged(nameof(LatestCrashHeadline));
        OnPropertyChanged(nameof(CrashRawLogToggleText));
        NotifyPluginStatus();
        OnPropertyChanged(nameof(LaunchArgsSummary));
        OnPropertyChanged(nameof(MemoryBudgetHeadline));
        OnPropertyChanged(nameof(MemoryBudgetAdvice));
        OnPropertyChanged(nameof(LatestScanPerformanceSummary));
        OnPropertyChanged(nameof(LatestCrashRawLogText));
        OnPropertyChanged(nameof(LatestCrashCapturedTimeText));
        OnPropertyChanged(nameof(DisplayedCrashReport));
        OnPropertyChanged(nameof(CrashPhysicalMemory));
        OnPropertyChanged(nameof(CrashVirtualMemory));
        OnPropertyChanged(nameof(CrashFaultModule));
        OnPropertyChanged(nameof(CrashAdvice));
        OnPropertyChanged(nameof(DataRootWarningText));
        OnPropertyChanged(nameof(VmtFixFilesToggleText));
        OnPropertyChanged(nameof(CoopFastJoinFilesToggleText));
        OnPropertyChanged(nameof(EffectiveLaunchArgsPreview));
        OnPropertyChanged(nameof(PendingSummaryText));
        OnPropertyChanged(nameof(ExportButtonLabel));
        OnPropertyChanged(nameof(ExportRiskSummaryText));
        OnPropertyChanged(nameof(SelectedSubjectIgnoreButtonText));
        OnPropertyChanged(nameof(SelectedSubjectCampaignFamilyButtonText));
        OnPropertyChanged(nameof(BenignCollapseText));
        OnPropertyChanged(nameof(ClearOverridePatchButtonLabel));
        OnPropertyChanged(nameof(OpenConflictsCompactText));
        OnPropertyChanged(nameof(RemoteUpdatesBadgeText));
        NotifyHomeHeroPropertiesChanged();

        GameRunStatusText = IsGameRunning ? Loc.Get("Status.GameRunning") : Loc.Get("Status.GameNotRunning");
        RefreshZombieProcessStatusText();
        NotifyWorkshopListReview();
        OnPropertyChanged(nameof(LegacyPatchNotice));
        OnPropertyChanged(nameof(RepairLegacyPatchLabel));

        if (_themePresetItems is not null)
        {
            foreach (var item in _themePresetItems)
            {
                item.RefreshLocalizedLabels();
            }
        }

        foreach (var mod in _allMods)
        {
            mod.RefreshLocalizedLabels();
        }

        PendingChanges.Refresh(_allMods, RevertSingleModDraft, HasPendingProfile ? PendingProfileBannerText : null);
        RefreshConflictBannerPresentation();

        if (_allConflicts.Count > 0)
        {
            RebuildConflictSubjects(allowReorder: false);
        }

        RebuildProfileCards();
    }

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
    private bool _lastApplyWasReorder;
    public string LastApplySummaryText => LastAppliedUtc is null ? string.Empty
        : _lastApplyWasReorder ? Loc.Pick("加载顺序已更改，可撤销。", "Load order changed. Undo is available.")
        : Loc.Pick("配置已应用，已保留备份", "Changes applied. Backup saved.");
    [ObservableProperty] private DateTimeOffset? _lastAppliedUtc;

    public bool ShouldShowPendingDock =>
        HasPendingChanges
        || IsApplyReceiptVisible
        || HasPendingStartupRecovery
        || ShowWorkspaceReload
        || HasUnassignedLegacyWorkspace;

    public bool CanApplyDraftNow => HasPendingChanges && CanLaunchGame;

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

    internal void NotifyDraftAppliedForShell() => ShowApplyReceipt(reordered: false);

    private void ShowApplyReceipt(bool reordered)
    {
        _lastApplyWasReorder = reordered;
        LastAppliedUtc = DateTimeOffset.UtcNow;
        OnPropertyChanged(nameof(LastApplySummaryText));
        IsApplyReceiptVisible = true;
    }

    private void OnActivityItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasActivityItems));

    private void OnShellAndHomeDependencyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsLibraryDrawerOpen):
                OnPropertyChanged(nameof(ShowLibraryInspector));
                OnPropertyChanged(nameof(ShowLibraryControls));
                OnPropertyChanged(nameof(StackModBadges));
                break;
            case nameof(PendingChangeCount):
            case nameof(HasPendingChanges):
                NotifyHomeHeroPropertiesChanged();
                if (HasPendingChanges && IsApplyReceiptVisible)
                {
                    IsApplyReceiptVisible = false;
                }

                OnPropertyChanged(nameof(ShouldShowPendingDock));
                OnPropertyChanged(nameof(CanApplyDraftNow));
                break;

            case nameof(IsApplyReceiptVisible):
            case nameof(HasPendingStartupRecovery):
            case nameof(ShowWorkspaceReload):
            case nameof(HasUnassignedLegacyWorkspace):
                OnPropertyChanged(nameof(ShouldShowPendingDock));
                break;

            case nameof(IsBusy):
            case nameof(IsLaunchPending):
            case nameof(IsGameRunning):
                OnPropertyChanged(nameof(CanLaunchGame));
                OnPropertyChanged(nameof(CanApplyDraftNow));
                OnPropertyChanged(nameof(ShowAccountReviewLockInDock));
                OnPropertyChanged(nameof(LaunchGameToolTip));
                OnPropertyChanged(nameof(ApplyDraftToolTip));
                break;

            case nameof(ConflictPathCount):
                OnPropertyChanged(nameof(OpenConflictsCompactText));
                NotifyHomeHeroPropertiesChanged();
                break;

            case nameof(RemoteUpdateCount):
                OnPropertyChanged(nameof(RemoteUpdatesBadgeText));
                break;

            case nameof(TotalSizeText):
                OnPropertyChanged(nameof(LibrarySizeText));
                break;
            case nameof(HasTrustedSnapshot):
            case nameof(HasInstallation):
            case nameof(TotalModCount):
                if (e.PropertyName != nameof(TotalModCount)) NotifyAccountContext();
                NotifyLibraryZeroState();
                OnPropertyChanged(nameof(ShowNavSummary));
                OnPropertyChanged(nameof(CanLaunchGame));
                NotifyHomeHeroPropertiesChanged();
                break;
            case nameof(BrokenModCount):
            case nameof(EnabledModCount):
            case nameof(IsVmtFixInstalled):
            case nameof(CoopFastJoinState):
            case nameof(ActiveProfileId):
                OnPropertyChanged(nameof(CanLaunchGame));
                NotifyHomeHeroPropertiesChanged();
                break;
            case nameof(IsReadOnlyMode):
                NotifyAccountContext();
                NotifyWorkshopListReview();
                OnPropertyChanged(nameof(CanRepairLegacyPatch));
                OnPropertyChanged(nameof(LegacyPatchNotice));
                NotifyHomeHeroPropertiesChanged();
                break;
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
            if (IsBusy) return false;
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
            new() { Id = "nav:home", Kind = PaletteItemKind.Page, Title = Loc.Pick("前往：方案选择", "Go to: Loadouts"), Subtitle = Loc.Pick("首页方案卡与最近活动", "Home loadout cards and recent activity"), SearchKeywords = "home loadout profiles 方案", Execute = () => ActiveSection = "Home" },
            new() { Id = "nav:mods", Kind = PaletteItemKind.Page, Title = Loc.Pick("前往：附加内容", "Go to: Mod Library"), Subtitle = Loc.Pick("全部本机与工坊 MOD 列表", "All local & Steam Workshop mods"), SearchKeywords = "mods library addons 附加内容", Execute = () => ActiveSection = "Mods" },
            new() { Id = "nav:conflicts", Kind = PaletteItemKind.Page, Title = Loc.Pick("前往：冲突混搭", "Go to: Conflict Matrix"), Subtitle = Loc.Pick("对象混搭矩阵与覆盖补丁", "Asset conflict matrix and override patches"), SearchKeywords = "conflicts mix patch 冲突 混搭", Execute = () => ActiveSection = "Conflicts" },
            new() { Id = "nav:share", Kind = PaletteItemKind.Page, Title = Loc.Pick("前往：联机分享", "Go to: Co-op Share"), Subtitle = Loc.Pick("导出离线包与导入朋友清单", "Export offline packs or import manifests"), SearchKeywords = "share export import pack 分享 联机", Execute = () => ActiveSection = "Profiles" },
            new() { Id = "nav:diag", Kind = PaletteItemKind.Page, Title = Loc.Pick("前往：插件与诊断", "Go to: Plugins & Diagnostics"), Subtitle = Loc.Pick("外观语言与隐私设置、安全屋插件舱、崩溃诊断", "Themes, language, plugins, health, crash logs"), SearchKeywords = "diagnostics settings theme language privacy plugins crash 诊断 主题 语言", Execute = () => ActiveSection = "Diagnostics" },
            new() { Id = "act:lang", Kind = PaletteItemKind.Action, Title = Loc.Pick("切换界面语言：English (英文)", "Switch Interface Language: 简体中文 (Chinese)"), Subtitle = Loc.Pick("实时热切换为英文界面，零闪烁生效", "Live hot-swap UI back to Simplified Chinese"), SearchKeywords = "language english chinese en zh 语言 英文 中文", Tone = Tone.Patched, Execute = () => ToggleLanguageCommand.Execute(null) },
            new() { Id = "act:font-inc", Kind = PaletteItemKind.Action, Title = Loc.Pick("增大界面字体 (+5%)", "Increase Font Size (+5%)"), Subtitle = Loc.Pick($"当前字号缩放 {FontScaleSummaryText}", $"Current font scale: {FontScaleSummaryText}"), ShortcutHint = "Ctrl++", SearchKeywords = "font size scale larger zoom 字体 放大 字号", Execute = () => IncreaseFontScaleCommand.Execute(null) },
            new() { Id = "act:font-dec", Kind = PaletteItemKind.Action, Title = Loc.Pick("减小界面字体 (-5%)", "Decrease Font Size (-5%)"), Subtitle = Loc.Pick($"当前字号缩放 {FontScaleSummaryText}", $"Current font scale: {FontScaleSummaryText}"), ShortcutHint = "Ctrl+-", SearchKeywords = "font size scale smaller zoom 字体 缩小 字号", Execute = () => DecreaseFontScaleCommand.Execute(null) },
            new() { Id = "act:font-reset", Kind = PaletteItemKind.Action, Title = Loc.Pick("重置界面字体大小 (100%)", "Reset Font Size (100%)"), Subtitle = Loc.Pick("恢复默认 100% 字体比例", "Restore default 100% typography scale"), ShortcutHint = "Ctrl+0", SearchKeywords = "font size reset default 字体 重置 字号", Execute = () => ResetFontScaleCommand.Execute(null) },
            new() { Id = "act:refresh", Kind = PaletteItemKind.Action, Title = Loc.Pick("刷新 MOD 列表与索引", "Refresh Mod Library & Index"), Subtitle = Loc.Pick("重新扫描游戏目录并增量索引", "Rescan game folder and update SQLite index"), ShortcutHint = "F5", SearchKeywords = "refresh reload scan 刷新", Execute = () => { if (RefreshAllCommand.CanExecute(null)) RefreshAllCommand.Execute(null); } },
            new() { Id = "act:launch", Kind = PaletteItemKind.Action, Title = Loc.Pick("启动 Left 4 Dead 2", "Launch Left 4 Dead 2"), Subtitle = Loc.Pick("调用 Steam 启动游戏（AppID 550）", "Launch via Steam (AppID 550)"), ShortcutHint = "F9", Tone = Tone.Ok, SearchKeywords = "launch play game steam 启动 游戏", Execute = () => { if (LaunchGameCommand.CanExecute(null)) LaunchGameCommand.Execute(null); } },
            new() { Id = "act:sync", Kind = PaletteItemKind.Action, Title = Loc.Pick("同步工坊名称与查更新", "Sync Workshop Names & Check Updates"), Subtitle = Loc.Pick("拉取创意工坊真实名称与远端更新时间", "Fetch titles and check remote Workshop updates"), SearchKeywords = "workshop sync update 工坊 同步", Execute = () => { if (SyncWorkshopMetadataCommand.CanExecute(null)) SyncWorkshopMetadataCommand.Execute(null); } },
            new() { Id = "act:new-profile", Kind = PaletteItemKind.Action, Title = Loc.Pick("新建配装方案", "New Loadout Profile"), Subtitle = Loc.Pick("打开自由挑选器创建本地方案", "Create a new saved loadout"), SearchKeywords = "profile new create 方案 新建", Execute = () => OpenNewProfileEditorCommand.Execute(null) },
            new() { Id = "act:choose-bg", Kind = PaletteItemKind.Action, Title = Loc.Pick("设置自定义背景图片…", "Choose Custom Wallpaper…"), Subtitle = Loc.Pick("选择本地图片作为跨全主题自定义背景壁纸", "Choose a local image for all 16 themes"), SearchKeywords = "background wallpaper image 背景 壁纸 图片", Execute = () => ChooseBackgroundImageCommand.Execute(null) },
        };

        if (HasCustomBackground)
        {
            entries.Add(new PaletteEntry
            {
                Id = "act:clear-bg",
                Kind = PaletteItemKind.Action,
                Title = Loc.Pick("清除自定义背景图片", "Remove custom wallpaper"),
                Subtitle = Loc.Pick("恢复当前主题纯色表面", "Restore the default theme background"),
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
                Title = Loc.Pick($"切换主题：{capturedPreset.DisplayName}（{capturedPreset.EnglishTag}）", $"Theme · {capturedPreset.EnglishTitle ?? capturedPreset.EnglishTag}"),
                Subtitle = Loc.Pick($"{capturedPreset.PolarityLabel} · {capturedPreset.Description}",
                    $"{(capturedPreset.IsDark ? "Dark" : "Light")} · {capturedPreset.StyleCueEn}"),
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
                Title = Loc.Pick("应用待提交草稿更改", "Apply draft changes"),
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
                Title = Loc.Pick("撤销上次写入", "Undo the last configuration change"),
                Subtitle = Loc.Pick("从最近一次操作快照恢复 addonlist.txt", "Restore addonlist.txt from the latest snapshot"),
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
                Title = Loc.Pick($"切换方案：{capturedProfile.Name}", $"Loadout · {capturedProfile.Name}"),
                Subtitle = Loc.Pick($"载入草稿（包含 {capturedProfile.EnabledCount} 项启用 MOD）", $"Load into draft · {capturedProfile.EnabledCount} enabled"),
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
                    // The palette searches the whole catalog, even if the library currently
                    // has no visible rows. Resolve against the latest snapshot after a refresh.
                    var target = _allMods.FirstOrDefault(m => m.StableKey == captured.StableKey);
                    if (target is null)
                    {
                        ShowToast(Loc.Pick("该 MOD 已从列表移除，请重新搜索。", "This mod is no longer available. Search again."), "warning");
                        return;
                    }
                    _modSearchDebouncer.FlushNow();
                    if (!FilteredMods.Contains(target)) ResetFiltersFor(target);
                    ActiveSection = "Mods";
                    SelectedMod = target;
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

    // One refresh scans both the list and the library. Give the more specific
    // notice the action when a VPK change or a source warning is also visible.
    private bool GameMayRewriteList => IsGameRunning || IsLaunchPending;
    public bool CanRefreshFromNotice => !GameMayRewriteList;
    public bool ShowExternalRefresh => CanRefreshFromNotice && !HasWorkshopListNotice;

    partial void OnHasExternalWatchSourceWarningChanged(bool value) =>
        OnPropertyChanged(nameof(ExternalFileChangeTone));

    [RelayCommand]
    private void DismissExternalChangeBanner()
    {
        // Dismissing a VPK alert must not acknowledge a list change that the
        // player has not seen yet, or one covered by the dedicated notice.
        _watchNotification.DismissBanner(keepListChange: GameMayRewriteList || HasWorkshopListNotice);
        SyncExternalWatchProperties();
    }

    private void SyncExternalWatchProperties()
    {
        ExternalFileChangeBannerText = _watchNotification.FormatBanner(
            Loc.IsEnglish, gameActive: GameMayRewriteList, listNoticeVisible: HasWorkshopListNotice);
        HasExternalFileChanges = ExternalFileChangeBannerText.Length > 0;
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

            // A previously proposed repair is no longer current after a new list
            // write. Keep its warning visible, but require a fresh preview.
            if (_watchNotification.HasAddonListChange && HasWorkshopListNotice && !_listReviewNeedsRefresh)
            {
                _listReviewNeedsRefresh = true;
                NotifyWorkshopListReview();
            }
            else SyncExternalWatchProperties();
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
