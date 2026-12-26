using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Behaviors;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Verification;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private bool _appearanceEventsSubscribed;
    private IReadOnlyList<ThemePresetItemViewModel>? _themePresetItems;
    private readonly object _backgroundPersistGate = new();
    private System.Threading.Timer? _backgroundPersistTimer;
    private bool _hasPendingBackgroundPersist;
    private static readonly TimeSpan BackgroundPersistDebounce = TimeSpan.FromMilliseconds(200);

    // ==================== APPEARANCE, THEME PRESETS & CUSTOM BACKGROUND ====================
    public IReadOnlyList<ThemePresetItemViewModel> ThemePresets
    {
        get
        {
            EnsureAppearanceSubscriptions();
            if (_themePresetItems is null)
            {
                var active = ThemeService.CurrentTheme;
                _themePresetItems = ThemeService.AllPresets
                    .Select(p => new ThemePresetItemViewModel(p, string.Equals(p.Id, active, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            return _themePresetItems;
        }
    }

    public string CurrentTheme
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return ThemeService.CurrentTheme;
        }
    }

    public string CurrentThemeSummary
    {
        get
        {
            EnsureAppearanceSubscriptions();
            var preset = ThemeService.CurrentPreset;
            var enName = string.IsNullOrWhiteSpace(preset.EnglishTitle) ? preset.EnglishTag : preset.EnglishTitle;
            return Loc.IsEnglish
                ? $"{enName} ({(preset.IsDark ? "Dark" : "Light")})"
                : $"{preset.DisplayName} · {preset.EnglishTag}（{preset.PolarityLabel}）";
        }
    }

    public string CurrentPreviewMode
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return PreviewModeService.CurrentMode.ToString();
        }
    }

    public string ReducedMotionStatusText => System.Windows.SystemParameters.ClientAreaAnimation
        ? Loc.Pick("跟随系统（已开启动效）", "System Default (Animations On)")
        : Loc.Pick("跟随系统（已减弱动效）", "System Default (Reduced Motion)");

    // ==================== CUSTOM FONT SCALE (v3.5) ====================
    public int FontScalePercent
    {
        get => FontScaleService.CurrentPercent;
        set
        {
            var normalized = FontScaleService.NormalizePercent(value);
            if (normalized != FontScaleService.CurrentPercent)
            {
                FontScaleService.Apply(normalized, persist: true);
            }
        }
    }

    public string FontScaleText => $"{FontScalePercent}%";

    public string FontScalePresetKey => FontScalePercent.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool IsCustomFontScale => FontScalePercent != FontScaleService.DefaultPercent;

    public string FontScaleSummaryText
    {
        get
        {
            var m = FontScaleService.ComputeMetrics(FontScalePercent);
            return Loc.Pick(
                $"{m.Percent}%（正文 {(int)m.Body}px · 标题 {(int)m.Title}px）",
                $"{m.Percent}% (Body {(int)m.Body}px · Title {(int)m.Title}px)");
        }
    }

    [RelayCommand]
    private void SelectFontScale(string? percentText)
    {
        if (string.IsNullOrWhiteSpace(percentText)
            || !int.TryParse(percentText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var percent))
        {
            return;
        }

        FontScaleService.Apply(percent, persist: true);
    }

    [RelayCommand]
    private void IncreaseFontScale()
    {
        var prev = FontScaleService.CurrentPercent;
        var next = FontScaleService.StepBy(FontScaleService.StepPercent, persist: true);
        if (next != prev)
        {
            ShowToast(Loc.Pick($"界面字体已调整至 {next}%", $"Font scale set to {next}%"), "info");
        }
    }

    [RelayCommand]
    private void DecreaseFontScale()
    {
        var prev = FontScaleService.CurrentPercent;
        var next = FontScaleService.StepBy(-FontScaleService.StepPercent, persist: true);
        if (next != prev)
        {
            ShowToast(Loc.Pick($"界面字体已调整至 {next}%", $"Font scale set to {next}%"), "info");
        }
    }

    [RelayCommand]
    private void ResetFontScale()
    {
        FontScaleService.Reset(persist: true);
        ShowToast(Loc.Pick("界面字体大小已重置为 100% 标准比例。", "Font scale reset to 100% default."), "info");
    }

    // 自定义背景图片（跨全主题通用）
    public System.Windows.Media.ImageSource? CustomBackgroundImageSource
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.ImageSource;
        }
    }

    public bool HasCustomBackground
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.HasBackground;
        }
    }

    public bool HasBrokenSavedBackground
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.HasBrokenSavedBackground;
        }
    }

    public bool CanClearBackground
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.HasBackground || BackgroundService.HasBrokenSavedBackground;
        }
    }

    public string CustomBackgroundFileName
    {
        get
        {
            EnsureAppearanceSubscriptions();
            if (BackgroundService.HasBackground)
            {
                return Loc.Pick(
                    $"当前背景：{BackgroundService.ImageFileName}（高对比壁纸配低遮罩时会降低文字可读性，可按需调高融合遮罩或面板不透明度）",
                    $"Active wallpaper: {BackgroundService.ImageFileName} (raise veil scrim or panel opacity for busy images)");
            }

            if (BackgroundService.HasBrokenSavedBackground)
            {
                return BackgroundService.BrokenSavedBackgroundError;
            }

            return Loc.Pick(
                "未设置背景图片（支持 PNG / JPG / WEBP / BMP，跨全部 16 套主题联动遮罩与面板通透度；极端壁纸配低遮罩时建议适当调高遮罩）",
                "No custom wallpaper set (supports PNG / JPG / WEBP / BMP across all 16 themes with automatic veil scrim)");
        }
    }

    public double BackgroundOpacity
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.ImageOpacity;
        }
        set
        {
            EnsureAppearanceSubscriptions();
            if (BackgroundService.UpdateDisplaySettings(imageOpacity: value, persist: false))
            {
                ScheduleBackgroundPersist();
            }
        }
    }

    public double BackgroundScrimOpacity
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.ScrimOpacity;
        }
        set
        {
            EnsureAppearanceSubscriptions();
            if (BackgroundService.UpdateDisplaySettings(scrimOpacity: value, persist: false))
            {
                ScheduleBackgroundPersist();
            }
        }
    }

    public double BackgroundPanelOpacity
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.PanelOpacity;
        }
        set
        {
            EnsureAppearanceSubscriptions();
            if (BackgroundService.UpdateDisplaySettings(panelOpacity: value, persist: false))
            {
                ScheduleBackgroundPersist();
            }
        }
    }

    public int BackgroundBlurRadius
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.BlurRadius;
        }
        set
        {
            EnsureAppearanceSubscriptions();
            if (BackgroundService.UpdateDisplaySettings(blurRadius: value, persist: false, asyncBlur: true))
            {
                ScheduleBackgroundPersist();
            }
        }
    }

    public string BackgroundStretchKey
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.StretchKey;
        }
    }

    public System.Windows.Media.Stretch BackgroundStretchMode
    {
        get
        {
            EnsureAppearanceSubscriptions();
            return BackgroundService.StretchMode;
        }
    }

    public string BackgroundOpacityText => $"{(int)Math.Round(BackgroundOpacity * 100)}%";
    public string BackgroundScrimOpacityText => $"{(int)Math.Round(BackgroundScrimOpacity * 100)}%";
    public string BackgroundPanelOpacityText => $"{(int)Math.Round(BackgroundPanelOpacity * 100)}%";
    public string BackgroundBlurText => BackgroundBlurRadius <= 0
        ? Loc.Pick("清晰 (0 px)", "Sharp (0 px)")
        : Loc.Pick($"柔化 {BackgroundBlurRadius} px", $"Soft {BackgroundBlurRadius} px");

    [RelayCommand]
    private void SelectTheme(string? themeName)
    {
        if (string.IsNullOrWhiteSpace(themeName))
        {
            return;
        }

        EnsureAppearanceSubscriptions();
        ThemeService.Apply(themeName);
        SyncThemePresetSelection();
        OnPropertyChanged(nameof(CurrentTheme));
        OnPropertyChanged(nameof(CurrentThemeSummary));
    }

    [RelayCommand]
    private void SelectPreviewMode(string? modeName)
    {
        if (string.IsNullOrWhiteSpace(modeName))
        {
            return;
        }

        EnsureAppearanceSubscriptions();
        var mode = PreviewModeService.ParseMode(modeName);
        PreviewModeService.Apply(mode);
        OnPropertyChanged(nameof(CurrentPreviewMode));
    }

    [RelayCommand]
    private void ChooseBackgroundImage()
    {
        EnsureAppearanceSubscriptions();
        var picked = _fileDialogService.PickOpenFile(
            title: "选择自定义背景图片",
            filter: "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        CancelPendingBackgroundPersist();
        var (ok, err) = BackgroundService.SetBackgroundImageFromFile(picked, copyToManagedStore: true, persist: true);
        if (ok)
        {
            ShowToast($"已应用自定义背景图片「{Path.GetFileName(picked)}」，切换任意预设主题时均会联动遮罩与面板通透度。", "success");
        }
        else
        {
            ShowToast(err ?? "无法应用该背景图片。", "error");
        }
    }

    [RelayCommand]
    private void ClearBackgroundImage()
    {
        EnsureAppearanceSubscriptions();
        if (!BackgroundService.HasBackground && !BackgroundService.HasBrokenSavedBackground)
        {
            return;
        }

        CancelPendingBackgroundPersist();
        var wasBrokenOnly = !BackgroundService.HasBackground && BackgroundService.HasBrokenSavedBackground;
        if (BackgroundService.ClearBackground(persist: true))
        {
            ShowToast(wasBrokenOnly ? "已清除失效的背景图片记录。" : "已清除自定义背景图片，恢复纯色主题界面。", "info");
        }
        else
        {
            ShowToast("保存偏好失败，未能清除自定义背景设置（配置目录可能只读）。", "error");
        }
    }

    [RelayCommand]
    private void SelectBackgroundStretch(string? stretchKey)
    {
        if (string.IsNullOrWhiteSpace(stretchKey))
        {
            return;
        }

        EnsureAppearanceSubscriptions();
        CancelPendingBackgroundPersist();
        if (!BackgroundService.UpdateDisplaySettings(stretchKey: stretchKey, persist: true))
        {
            ShowToast("保存背景铺放模式失败（配置目录可能只读）。", "error");
        }
    }

    [RelayCommand]
    private void ResetBackgroundSettings()
    {
        EnsureAppearanceSubscriptions();
        CancelPendingBackgroundPersist();
        if (BackgroundService.ResetDisplaySettings(persist: true))
        {
            ShowToast("已重置自定义背景图片的可见度、遮罩、面板通透度与柔化参数。", "info");
        }
        else
        {
            ShowToast("保存重置后的背景参数失败（配置目录可能只读）。", "error");
        }
    }

    private void ScheduleBackgroundPersist()
    {
        lock (_backgroundPersistGate)
        {
            _hasPendingBackgroundPersist = true;
            if (_backgroundPersistTimer is null)
            {
                _backgroundPersistTimer = new System.Threading.Timer(
                    _ => FlushPendingBackgroundPersist(notifyOnError: true),
                    null,
                    BackgroundPersistDebounce,
                    Timeout.InfiniteTimeSpan);
            }
            else
            {
                _backgroundPersistTimer.Change(BackgroundPersistDebounce, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void CancelPendingBackgroundPersist()
    {
        lock (_backgroundPersistGate)
        {
            _hasPendingBackgroundPersist = false;
            _backgroundPersistTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    internal void FlushPendingBackgroundPersist(bool notifyOnError = false, bool disposeTimer = false)
    {
        bool shouldPersist;
        lock (_backgroundPersistGate)
        {
            shouldPersist = _hasPendingBackgroundPersist;
            _hasPendingBackgroundPersist = false;
            if (disposeTimer)
            {
                _backgroundPersistTimer?.Dispose();
                _backgroundPersistTimer = null;
            }
            else
            {
                _backgroundPersistTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        if (!shouldPersist)
        {
            return;
        }

        var saved = BackgroundService.PersistCurrent();
        if (!saved && notifyOnError)
        {
            DispatchToUi(() => ShowToast("保存背景显示参数失败（配置目录可能只读或被占用）。", "error"));
        }
    }

    private void SyncThemePresetSelection()
    {
        if (_themePresetItems is null)
        {
            return;
        }

        var active = ThemeService.CurrentTheme;
        foreach (var item in _themePresetItems)
        {
            item.IsSelected = string.Equals(item.Id, active, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void NotifyBackgroundPropertiesChanged(BackgroundChangeKind kind)
    {
        if ((kind & BackgroundChangeKind.Image) != 0)
        {
            OnPropertyChanged(nameof(CustomBackgroundImageSource));
            OnPropertyChanged(nameof(HasCustomBackground));
            OnPropertyChanged(nameof(CanClearBackground));
            OnPropertyChanged(nameof(CustomBackgroundFileName));
        }

        if ((kind & BackgroundChangeKind.BrokenState) != 0)
        {
            OnPropertyChanged(nameof(HasBrokenSavedBackground));
            OnPropertyChanged(nameof(CanClearBackground));
            OnPropertyChanged(nameof(CustomBackgroundFileName));
        }

        if ((kind & BackgroundChangeKind.ImageOpacity) != 0)
        {
            OnPropertyChanged(nameof(BackgroundOpacity));
            OnPropertyChanged(nameof(BackgroundOpacityText));
        }

        if ((kind & BackgroundChangeKind.ScrimOpacity) != 0)
        {
            OnPropertyChanged(nameof(BackgroundScrimOpacity));
            OnPropertyChanged(nameof(BackgroundScrimOpacityText));
        }

        if ((kind & BackgroundChangeKind.PanelOpacity) != 0)
        {
            OnPropertyChanged(nameof(BackgroundPanelOpacity));
            OnPropertyChanged(nameof(BackgroundPanelOpacityText));
        }

        if ((kind & BackgroundChangeKind.BlurRadius) != 0)
        {
            OnPropertyChanged(nameof(BackgroundBlurRadius));
            OnPropertyChanged(nameof(BackgroundBlurText));
        }

        if ((kind & BackgroundChangeKind.Stretch) != 0)
        {
            OnPropertyChanged(nameof(BackgroundStretchKey));
            OnPropertyChanged(nameof(BackgroundStretchMode));
        }
    }

    private void EnsureAppearanceSubscriptions()
    {
        if (_appearanceEventsSubscribed)
        {
            return;
        }

        if (ThemeService is null || PreviewModeService is null || BackgroundService is null)
        {
            return;
        }

        _appearanceEventsSubscribed = true;
        ThemeService.ThemeChanged += _ =>
        {
            SyncThemePresetSelection();
            OnPropertyChanged(nameof(CurrentTheme));
            OnPropertyChanged(nameof(CurrentThemeSummary));
        };
        PreviewModeService.ModeChanged += _ => OnPropertyChanged(nameof(CurrentPreviewMode));
        BackgroundService.BackgroundStateChanged += NotifyBackgroundPropertiesChanged;
    }

    // ==================== DATA DIRECTORY & ENVIRONMENT HEALTH ====================
    public string DataRootPathText => AppDataPaths.ResolveRoot().RootDirectory;

    public string DataRootModeText => AppDataPaths.ResolveRoot().Mode switch
    {
        "portable" => Loc.Pick("便携模式 (portable_data)", "Portable Mode (portable_data)"),
        "env-override" => Loc.Pick("环境变量覆盖目录", "Environment Override"),
        _ => Loc.Pick("标准用户目录 (%LOCALAPPDATA%)", "Standard User Data (%LOCALAPPDATA%)"),
    };

    public string? DataRootWarningText => AppDataPaths.ResolveRoot().Warning;
    public bool HasDataRootWarning => !string.IsNullOrWhiteSpace(DataRootWarningText);
    public Tone DataRootHealthTone => HasDataRootWarning ? Tone.Pending : Tone.Ok;
    public string DataRootHealthBadgeText => HasDataRootWarning
        ? Loc.Pick("目录受限", "Restricted")
        : Loc.Pick("可写正常", "Writable");

    private bool HasUnverifiedAccess => _targetGuard.GameDirectoryWriteCapability == WriteCapability.Unknown;

    public Tone WriteCapabilityTone => !HasInstallation || HasUnverifiedAccess
        ? Tone.Neutral
        : (IsGameDirectoryReadOnly ? Tone.Pending : Tone.Ok);

    public string WriteCapabilityBadgeText => !HasInstallation
        ? Loc.Pick("未定位", "Not Found")
        : HasUnverifiedAccess ? Loc.Pick("未测写权限", "Not tested")
        : (IsGameDirectoryReadOnly ? Loc.Pick("只读受限", "Read-Only") : Loc.Pick("可写正常", "Writable"));

    partial void OnHasInstallationChanged(bool value)
    {
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
    }

    partial void OnIsGameDirectoryReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        var path = DataRootPathText;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
            _shellService.RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开数据目录：{ex.Message}", "error");
        }
    }

    // ==================== DIAGNOSTICS, CAPABILITIES & CRASH MONITOR (PCL2-STYLE) ====================
    public ObservableCollection<CapabilityRowViewModel> Capabilities { get; } = new();
    public ObservableCollection<string> DiagnosticLogs { get; } = new();

    [ObservableProperty] private ScanPerformanceTelemetry? _latestScanTelemetry;
    [ObservableProperty] private MemoryBudgetReport? _latestMemoryBudget;
    [ObservableProperty] private bool _launchInDebugMode = false;
    [ObservableProperty] private bool _isCrashDialogOpen;
    [ObservableProperty] private CrashDiagnosisReport? _latestCrashReport;
    [ObservableProperty] private bool _isCrashRawLogExpanded;

    partial void OnLaunchInDebugModeChanged(bool value) => OnLaunchOptionsChanged();

    public string MemoryBudgetHeadline => LatestMemoryBudget?.Headline ?? "尚未完成 32 位引擎内存健康度评估";
    public string MemoryBudgetAdvice => LatestMemoryBudget?.Advice ?? "刷新模组库后自动评估启用体积、超大 4K 贴图与损坏/占位包。";
    public bool HasBrokenOrPlaceholderMods => LatestMemoryBudget is { BrokenOrPlaceholderCount: > 0 };
    public string MemoryBudgetBadgeText => LatestMemoryBudget?.RiskLevel switch
    {
        MemoryRiskLevel.HighRisk => Loc.Pick("内存高风险", "High RAM Risk"),
        MemoryRiskLevel.Caution => Loc.Pick("负载偏高", "Elevated Load"),
        MemoryRiskLevel.Healthy => Loc.Pick("健康可控", "Healthy"),
        _ => Loc.Pick("未体检", "Pending"),
    };

    public Tone MemoryBudgetTone => LatestMemoryBudget?.RiskLevel switch
    {
        MemoryRiskLevel.HighRisk => Tone.Danger,
        MemoryRiskLevel.Caution => Tone.Pending,
        MemoryRiskLevel.Healthy => Tone.Ok,
        _ => Tone.Neutral,
    };

    partial void OnLatestMemoryBudgetChanged(MemoryBudgetReport? value)
    {
        OnPropertyChanged(nameof(MemoryBudgetHeadline));
        OnPropertyChanged(nameof(MemoryBudgetAdvice));
        OnPropertyChanged(nameof(HasBrokenOrPlaceholderMods));
        OnPropertyChanged(nameof(MemoryBudgetBadgeText));
        OnPropertyChanged(nameof(MemoryBudgetTone));
    }

    [RelayCommand]
    private async Task CleanupBrokenPlaceholdersAsync()
    {
        if (IsBusy || LatestMemoryBudget is null || LatestMemoryBudget.BrokenModKeys.Count == 0) return;

        var guard = _targetGuard.ValidateGameMutation("停用损坏或无效占位 MOD");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许写入。", "warning");
            return;
        }

        var targets = _allMods
            .Where(m => LatestMemoryBudget.BrokenModKeys.Contains(m.StableKey) && m.DraftEnabled)
            .ToList();

        if (targets.Count == 0)
        {
            ShowToast("损坏或占位 MOD 当前均未启用，不会影响游戏加载。", "info");
            return;
        }

        foreach (var m in targets)
        {
            m.SetDraftSilent(false);
        }

        RecalculatePending();
        await ApplyDraftAsync();
    }

    public string LatestScanPerformanceSummary => LatestScanTelemetry?.FormatSanitizedSummary() ?? "尚未执行扫描";
    public bool HasLatestCrashReport => LatestCrashReport is not null;
    public bool HasCrashSuspects => LatestCrashReport is not null && LatestCrashReport.SuspectMods.Count > 0;
    public Tone LatestCrashTone => LatestCrashReport is null
        ? Tone.Neutral
        : (LatestCrashReport.IsAbnormalExit ? Tone.Danger : Tone.Ok);

    public string LatestCrashBadgeText => LatestCrashReport is null
        ? Loc.Pick("无记录", "None")
        : (LatestCrashReport.IsAbnormalExit ? Loc.Pick("异常退出", "Abnormal Exit") : Loc.Pick("体检正常", "Healthy"));

    public string LatestCrashCapturedTimeText => LatestCrashReport is null
        ? Loc.Pick("尚未捕获", "Not captured")
        : LatestCrashReport.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string LatestCrashRawLogText
    {
        get
        {
            if (LatestCrashReport is null)
            {
                return string.Empty;
            }

            if (LatestCrashReport.KeyErrorLines.Count > 0)
            {
                return string.Join(Environment.NewLine, LatestCrashReport.KeyErrorLines);
            }

            if (LatestCrashReport.ConsoleLogTail.Count > 0)
            {
                return string.Join(Environment.NewLine, LatestCrashReport.ConsoleLogTail.TakeLast(40));
            }

            return "未捕获到 console.log 报错行（建议保持「诊断模式启动」勾选以记录完整日志）。";
        }
    }

    public string CrashRawLogToggleText => IsCrashRawLogExpanded
        ? Loc.Pick("收起原始日志", "Hide Raw Log")
        : Loc.Pick("展开原始日志", "Show Raw Log");

    public string LatestCrashHeadline => LatestCrashReport is null
        ? Loc.Pick(
            "暂无崩溃或诊断记录（游戏异常退出时会自动弹窗，也可随时点击下方手动扫描）",
            "No crash or diagnostic report yet (auto-captures on abnormal exit, or click Scan Logs below)")
        : $"[{LatestCrashReport.CapturedUtc.ToLocalTime():MM-dd HH:mm}] {LatestCrashReport.PrimaryCauseTitle}" +
          (LatestCrashReport.FaultingModule is not null ? $" · {Loc.Pick("故障模块", "Faulting Module")} {LatestCrashReport.FaultingModule}" : string.Empty);

    partial void OnLatestScanTelemetryChanged(ScanPerformanceTelemetry? value) =>
        OnPropertyChanged(nameof(LatestScanPerformanceSummary));

    partial void OnIsCrashDialogOpenChanged(bool value) =>
        OnPropertyChanged(nameof(IsAnyModalOpen));

    partial void OnIsCrashRawLogExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(CrashRawLogToggleText));

    partial void OnLatestCrashReportChanged(CrashDiagnosisReport? value)
    {
        OnPropertyChanged(nameof(HasLatestCrashReport));
        OnPropertyChanged(nameof(HasCrashSuspects));
        OnPropertyChanged(nameof(LatestCrashHeadline));
        OnPropertyChanged(nameof(LatestCrashTone));
        OnPropertyChanged(nameof(LatestCrashBadgeText));
        OnPropertyChanged(nameof(LatestCrashCapturedTimeText));
        OnPropertyChanged(nameof(LatestCrashRawLogText));
    }

    [RelayCommand]
    private void ToggleCrashRawLog() => IsCrashRawLogExpanded = !IsCrashRawLogExpanded;

    // ==================== STARTUP RECOVERY (B2 READ-ONLY CHECK & CONFIRMED RECOVERY) ====================
    public ObservableCollection<RecoveryCandidateViewModel> StartupRecoveryItems { get; } = new();
    [ObservableProperty] private bool _isStartupRecoveryDialogOpen;
    [ObservableProperty] private string _startupRecoverySummaryText = string.Empty;

    public bool HasPendingStartupRecovery => StartupRecoveryItems.Count > 0;
    public bool HasAutoRecoverableStartupItems => _recoveryCoordinator.AutoRecoverableCount > 0;
    public string StartupRecoveryBadgeText => $"未完成操作 ({StartupRecoveryItems.Count})";

    partial void OnIsStartupRecoveryDialogOpenChanged(bool value) =>
        OnPropertyChanged(nameof(IsAnyModalOpen));

    // ==================== DIAGNOSTICS & EXTERNAL SHELL COMMANDS ====================
    [RelayCommand]
    private async Task ChooseGameFolderAsync()
    {
        var folder = _fileDialogService.PickFolder("选择 Left 4 Dead 2 安装目录（或 left4dead2 子目录）");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await LoadAndIndexAsync(folder);
        }
    }

    [RelayCommand]
    private async Task RunWriteCheckAsync()
    {
        if (_installation is null) return;
        var installation = _installation;
        var (cap, problem) = await Task.Run(() => GameProbe.ProbeWriteCapability(installation.AddonsRoot));
        if (!ReferenceEquals(_installation, installation)) return;
        _targetGuard.UpdateGameDirectoryWriteCapability(installation, cap, problem);
        SyncWriteCapabilityDisplay();
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
        LoadCapabilities();
        ShowToast(cap == WriteCapability.Writable ? "addons 目录读写权限正常。" : $"游戏目录写权限受限：{problem}（只读查看仍可正常使用）",
            cap == WriteCapability.Writable ? "success" : "warning");
    }

    [RelayCommand]
    private void OpenWorkshopPage(string? workshopId)
    {
        if (string.IsNullOrWhiteSpace(workshopId)) return;
        try
        {
            _shellService.OpenUri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}");
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开浏览器：{ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void OpenInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            _shellService.RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开资源管理器：{ex.Message}", "error");
        }
    }

    // ==================== CRASH DIAGNOSIS COMMANDS ====================
    [RelayCommand]
    private async Task RunManualCrashDiagnosisAsync()
    {
        if (_installation is null || IsBusy) return;
        var lease = BeginBusy("crash-diagnosis", "正在分析 console.log、Windows 崩溃事件与本机 VPK 索引…");

        try
        {
            var inst = _installation;
            var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
            var report = await Task.Run(() =>
                _crashAnalyzer.Analyze(inst, exitCode: null, peakWorkingSetMb: 0, peakVirtualMb: 0,
                    DateTimeOffset.UtcNow.AddHours(-2), TimeSpan.Zero, titles));

            LatestCrashReport = report;
            IsCrashDialogOpen = true;
        }
        catch (Exception ex)
        {
            ShowToast($"崩溃诊断异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private void OpenCrashDialog()
    {
        if (LatestCrashReport is not null)
        {
            IsCrashDialogOpen = true;
        }
        else
        {
            ShowToast("目前还没有已保存的诊断报告，请先点击「扫描当前日志」。", "info");
        }
    }

    [RelayCommand]
    private void CloseCrashDialog() => IsCrashDialogOpen = false;

    [RelayCommand]
    private Task ExportLatestCrashReportAsync() => ExportCrashAsync(false);

    [RelayCommand]
    private Task ExportFullCrashReportAsync() => ExportCrashAsync(true);

    private async Task ExportCrashAsync(bool includePrivateDetails)
    {
        if (LatestCrashReport is null)
        {
            if (_installation is not null)
            {
                await RunManualCrashDiagnosisAsync();
            }

            if (LatestCrashReport is null) return;
        }

        var report = LatestCrashReport;
        if (includePrivateDetails)
        {
            var choice = await _dialogService.ConfirmAsync(new ConfirmRequest
            {
                Title = Loc.Pick("导出含原始日志的完整报告？", "Export a report with raw logs?"),
                Message = Loc.Pick("压缩包可能包含电脑用户名、本机路径、Steam 账号、MOD 名称和聊天内容。仅在本机排查时使用，分享前请检查。",
                    "Raw logs can contain usernames, paths, Steam IDs, mod names and chat. Review the files before sharing."),
                PrimaryButtonText = Loc.Pick("导出完整报告", "Export full report"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                DefaultFocus = ConfirmDefaultFocus.Cancel,
                Tone = Tone.Pending,
            });
            if (choice != ConfirmResult.Primary) return;
        }
        var targetPath = _fileDialogService.PickSaveFile(
            title: includePrivateDetails ? Loc.Pick("导出完整报告", "Export full report") : Loc.Pick("导出脱敏报告", "Export redacted report"),
            defaultFileName: includePrivateDetails ? "safehouse-full-private.zip" : "safehouse-diagnostic.zip",
            filter: "诊断报告压缩包 (*.zip)|*.zip");

        if (string.IsNullOrWhiteSpace(targetPath)) return;

        try
        {
            await Task.Run(() => _crashAnalyzer.ExportReportZip(report, targetPath, includePrivateDetails));
            ShowToast(includePrivateDetails
                ? Loc.Pick("已导出含原始日志的报告，分享前请检查隐私。", "Full report saved. Check it for private information before sharing.")
                : Loc.Pick("已导出脱敏报告，不含原始日志和文件路径。", "Redacted report saved without raw logs or file paths."), "success");
        }
        catch (Exception ex)
        {
            ShowToast($"导出报告失败：{ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void CopyCrashSummary()
    {
        if (LatestCrashReport is null) return;
        try
        {
            var text = _crashAnalyzer.FormatPlainTextSummary(LatestCrashReport);
            _shellService.SetClipboardText(text);
            ShowToast(Loc.Pick("已复制脱敏摘要，不含日志、路径及 MOD 名称。", "Redacted summary copied without logs, paths or mod names."), "success");
        }
        catch (Exception ex)
        {
            ShowToast($"复制失败：{ex.Message}", "error");
        }
    }

    // ==================== STARTUP RECOVERY COMMANDS (B2) ====================
    private async Task RunStartupRecoveryInspectionAsync(GameInstallation installation, bool forceOpenIfActionable)
    {
        try
        {
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.InspectForInstallation(installation, forceOpenIfActionable));

            if (_installation is null || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, installation.InstallRoot))
            {
                return;
            }

            SyncStartupRecoveryProperties();
            if (outcome.HasActionableItems)
            {
                DiagnosticLogs.Add($"[recovery] {outcome.SummaryHeadline}");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogs.Add($"[recovery] 启动只读体检异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void SyncStartupRecoveryProperties()
    {
        StartupRecoveryItems.Clear();
        foreach (var item in _recoveryCoordinator.ActionableItems)
        {
            StartupRecoveryItems.Add(new RecoveryCandidateViewModel(item));
        }

        StartupRecoverySummaryText = _recoveryCoordinator.SummaryHeadline;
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
        await RunStartupRecoveryInspectionAsync(_installation, forceOpenIfActionable: true);
        if (!HasPendingStartupRecovery)
        {
            ShowToast("只读体检完成：当前游戏目录没有未完成的操作记录。", "success");
        }
    }

    [RelayCommand]
    private async Task RecoverStartupCandidateAsync(RecoveryCandidateViewModel? item)
    {
        if (item is null || _installation is null || IsBusy) return;

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", $"正在锁内复核摘要并恢复操作 {item.OperationId}…");
        try
        {
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.RecoverCandidate(installation, item.Candidate, requireGameStopped: true));

            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
            }

            ShowToast(outcome.ToastMessage, outcome.ToastSeverity);
        }
        catch (Exception ex)
        {
            ShowToast($"恢复操作异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RecoverAllSafeStartupItemsAsync()
    {
        if (_installation is null || IsBusy || !HasAutoRecoverableStartupItems) return;

        var installation = _installation;
        var lease = BeginBusy("startup-recovery", "正在锁内复核摘要并执行全部可安全恢复项…");
        try
        {
            var outcome = await Task.Run(() =>
                _recoveryCoordinator.RecoverAllSafe(installation, requireGameStopped: true));

            SyncStartupRecoveryProperties();
            EndBusy(ref lease);

            if (outcome.ShouldRefreshLibraryAndBaseline)
            {
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
            }

            ShowToast(outcome.ToastMessage, outcome.ToastSeverity);
        }
        catch (Exception ex)
        {
            ShowToast($"批量恢复异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    // ==================== RUNTIME ENVIRONMENT READINESS (v3.5) ====================
    private void LoadCapabilities()
    {
        EnsureAppearanceSubscriptions();
        Capabilities.Clear();

        // 1. 游戏目录与 addonlist.txt 状态
        if (_installation is null)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("未定位", "Not Found"),
                Usable = false,
                Evidence = "installation",
                CustomBadgeText = Loc.Pick("未定位目录", "Not Detected"),
                CustomBadgeTone = Tone.Pending,
                Note = Loc.Pick(
                    "尚未检测到 Left 4 Dead 2 安装目录；点击上方「更改目录…」手动指定即可使用全部功能。",
                    "Left 4 Dead 2 folder not detected yet; click 'Change Folder…' above to select it manually."),
            });
        }
        else if (HasUnverifiedAccess)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = "unknown",
                Usable = false,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = WriteCapabilityBadgeText,
                CustomBadgeTone = Tone.Neutral,
                Note = Loc.Pick("已找到游戏。扫描不会写入目录，点击「测写权限」可检查 addons 的写入权限。", "Game detected. Scanning is read-only. Use Test Write to check the addons folder."),
            });
        }
        else if (IsGameDirectoryReadOnly)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("只读", "Read-Only"),
                Usable = false,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = Loc.Pick("目录只读", "Read-Only"),
                CustomBadgeTone = Tone.Pending,
                Note = Loc.Pick(
                    "游戏目录当前无写入权限，仅支持只读查看；检查文件夹权限或关闭占用后点击「测写权限」。",
                    "Game folder is currently read-only; check folder permissions and click 'Test Write'."),
            });
        }
        else
        {
            var buildSuffix = string.IsNullOrWhiteSpace(BuildIdText) || BuildIdText == "—"
                ? string.Empty
                : $" · Build {BuildIdText}";
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("正常", "OK"),
                Usable = true,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = Loc.Pick("已就绪", "Ready"),
                CustomBadgeTone = Tone.Ok,
                Note = Loc.Pick(
                    $"已定位游戏目录{buildSuffix}，支持安全快照写入与 UTF-8/BOM 严格防乱码保护。",
                    $"Game folder detected{buildSuffix} with atomic snapshot writes and strict UTF-8/BOM protection."),
            });
        }

        // 2. 分区文件系统与 NTFS 硬链接支持（本地化免热加载插件前置条件）
        var fsFormat = TryGetDriveFormat(_installation?.InstallRoot);
        var isNtfs = string.Equals(fsFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "NTFS",
            Name = Loc.Pick("硬链接免热加载支持", "NTFS Hardlink Support"),
            Status = string.IsNullOrWhiteSpace(fsFormat) ? "—" : fsFormat,
            Usable = isNtfs,
            Evidence = fsFormat ?? "unknown",
            CustomBadgeText = isNtfs
                ? Loc.Pick("支持 (NTFS)", "NTFS Ready")
                : (string.IsNullOrWhiteSpace(fsFormat)
                    ? Loc.Pick("待定位目录", "Pending")
                    : Loc.Pick($"不支持 ({fsFormat})", $"Unsupported ({fsFormat})")),
            CustomBadgeTone = isNtfs ? Tone.Ok : (string.IsNullOrWhiteSpace(fsFormat) ? Tone.Neutral : Tone.Pending),
            Note = isNtfs
                ? Loc.Pick(
                    "游戏分区为 NTFS。建立硬链接失败时会使用副本，需额外磁盘空间。",
                    "Game drive uses NTFS. If linking fails, staging requires space for a copy.")
                : (string.IsNullOrWhiteSpace(fsFormat)
                    ? Loc.Pick("定位游戏目录后自动检测分区是否支持 NTFS 硬链接。", "Automatically checked once the game folder is located.")
                    : Loc.Pick(
                        $"当前分区格式为 {fsFormat}，不支持 NTFS 硬链接；仍可正常使用 VPK 合包加速与冲突混搭。",
                        $"Drive format is {fsFormat} (hardlinks unavailable); VPK bundling and conflict mixing still work normally.")),
        });

        // 3. Steamworks 官方接口运行库与 Steam 客户端状态
        var hasSteamApiDll = File.Exists(Path.Combine(AppContext.BaseDirectory, "steam_api64.dll"))
                             || File.Exists(Path.Combine(AppContext.BaseDirectory, "Native", "win-x64", "steam_api64.dll"));
        var isSteamRunning = false;
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("steam");
            isSteamRunning = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
        }
        catch
        {
            // 忽略受限环境进程枚举异常
        }

        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "STEAM",
            Name = Loc.Pick("Steamworks 工坊接口", "Steamworks Workshop Bridge"),
            Status = hasSteamApiDll
                ? (isSteamRunning ? "online" : "standby")
                : "offline",
            Usable = hasSteamApiDll && isSteamRunning,
            Evidence = hasSteamApiDll ? "steam_api64.dll" : "missing",
            CustomBadgeText = hasSteamApiDll
                ? (isSteamRunning ? Loc.Pick("已检测到", "Detected") : Loc.Pick("待启动 Steam", "Start Steam"))
                : Loc.Pick("仅离线模式", "Offline Only"),
            CustomBadgeTone = hasSteamApiDll ? (isSteamRunning ? Tone.Ok : Tone.Patched) : Tone.Neutral,
            Note = hasSteamApiDll
                ? (isSteamRunning
                    ? Loc.Pick(
                        "已检测到接口文件和 Steam 进程，订阅与退订仍需 Steam 确认账号和连接状态。",
                        "Steam process and library found. Account and connection are checked when used.")
                    : Loc.Pick(
                        "已内置 steam_api64.dll；本地管理随时可用，需要工坊订阅或云端退订时启动 Steam 即可。",
                        "steam_api64.dll bundled; start Steam whenever you need Workshop subscribe or cloud unsubscribe."))
                : Loc.Pick(
                    "当前源码构建未附带 steam_api64.dll；本地扫描、冲突混搭、硬链接/合包与离线分享均不受影响。",
                    "Source build without steam_api64.dll; local scanning, conflict mixing, staging/bundling, and offline sharing work fully."),
        });

        // 4. 索引库与安全运行引擎
        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "ENGINE",
            Name = Loc.Pick("索引缓存与进程检测", "Index & process checks"),
            Status = IsReadOnlyMode ? "read-only" : "active",
            Usable = !IsReadOnlyMode,
            Evidence = "SQLite v4",
            CustomBadgeText = IsReadOnlyMode ? Loc.Pick("只读降级", "Read-Only") : Loc.Pick("运行正常", "Active"),
            CustomBadgeTone = IsReadOnlyMode ? Tone.Pending : Tone.Ok,
            Note = IsReadOnlyMode
                ? Loc.Pick(
                    "当前索引库处于只读降级模式，请检查上方数据目录写入权限。",
                    "Index database is in read-only fallback mode; check data directory write permissions above.")
                : Loc.Pick(
                    $"SQLite v4 热缓存已启用（当前已索引 {TotalModCount} 项 MOD），仅查询游戏进程状态，不注入游戏。",
                    $"SQLite v4 warm cache active ({TotalModCount} indexed mods), read-only process checks without injection."),
        });
    }

    private static string? TryGetDriveFormat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            return new DriveInfo(root).DriveFormat;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "l4d2-pack" : cleaned;
    }
}
