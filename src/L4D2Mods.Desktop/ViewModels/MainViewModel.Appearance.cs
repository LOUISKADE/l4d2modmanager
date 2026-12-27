using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Behaviors;
using L4D2Mods.Desktop.Services;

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

    public bool IsLightPalette => !ThemeService.CurrentPreset.IsDark;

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
            ShowLocalizedToast($"界面字体已调整至 {next}%", $"Font scale set to {next}%", "info");
        }
    }

    [RelayCommand]
    private void DecreaseFontScale()
    {
        var prev = FontScaleService.CurrentPercent;
        var next = FontScaleService.StepBy(-FontScaleService.StepPercent, persist: true);
        if (next != prev)
        {
            ShowLocalizedToast($"界面字体已调整至 {next}%", $"Font scale set to {next}%", "info");
        }
    }

    [RelayCommand]
    private void ResetFontScale()
    {
        FontScaleService.Reset(persist: true);
        ShowLocalizedToast("界面字体大小已重置为 100% 标准比例。", "Font scale reset to 100% default.", "info");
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
            title: Loc.Pick("选择自定义背景图片", "Choose a background image"),
            filter: Loc.Pick("图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*",
                "Image files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All files (*.*)|*.*"));
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        CancelPendingBackgroundPersist();
        var (ok, err) = BackgroundService.SetBackgroundImageFromFile(picked, copyToManagedStore: true, persist: true);
        if (ok)
        {
            ShowLocalizedToast($"已应用自定义背景图片「{Path.GetFileName(picked)}」。", $"Applied background image “{Path.GetFileName(picked)}”.", "success");
        }
        else
        {
            ShowOperationError("无法应用该背景图片", "Could not apply this image.", err);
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
            ShowLocalizedToast(wasBrokenOnly ? "已清除失效的背景图片记录。" : "已清除自定义背景图片，恢复纯色主题界面。",
                wasBrokenOnly ? "Cleared the missing background reference." : "Removed the custom background.");
        }
        else
        {
            ShowLocalizedToast("保存偏好失败，未能清除自定义背景设置（配置目录可能只读）。", "Could not remove the background. Check write access to the settings folder.", "error");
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
            ShowLocalizedToast("保存背景铺放模式失败（配置目录可能只读）。", "Could not save background placement. Check write access to the settings folder.", "error");
        }
    }

    [RelayCommand]
    private void ResetBackgroundSettings()
    {
        EnsureAppearanceSubscriptions();
        CancelPendingBackgroundPersist();
        if (BackgroundService.ResetDisplaySettings(persist: true))
        {
            ShowLocalizedToast("已重置自定义背景图片的可见度、遮罩、面板通透度与柔化参数。", "Reset background opacity, shading, panel opacity and blur.", "info");
        }
        else
        {
            ShowLocalizedToast("保存重置后的背景参数失败（配置目录可能只读）。", "Could not reset the background settings. Check write access to the data folder.", "error");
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
            DispatchToUi(() => ShowLocalizedToast("保存背景显示参数失败（配置目录可能只读或被占用）。", "Could not save the background settings. Check write access to the data folder.", "error"));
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
        if (_appearanceEventsSubscribed || Volatile.Read(ref _shutdownExecuted) != 0)
        {
            return;
        }

        if (ThemeService is null || PreviewModeService is null || BackgroundService is null)
        {
            return;
        }

        _appearanceEventsSubscribed = true;
        ThemeService.ThemeChanged += OnPaletteChanged;
        PreviewModeService.ModeChanged += OnPreviewChanged;
        BackgroundService.BackgroundStateChanged += NotifyBackgroundPropertiesChanged;
    }

    private void OnPaletteChanged(string theme)
    {
        SyncThemePresetSelection();
        OnPropertyChanged(nameof(CurrentTheme));
        OnPropertyChanged(nameof(IsLightPalette));
        OnPropertyChanged(nameof(CurrentThemeSummary));
    }

    private void OnPreviewChanged(PreviewDisplayMode mode) => OnPropertyChanged(nameof(CurrentPreviewMode));

    private void DetachAppearanceSubscriptions()
    {
        if (!_appearanceEventsSubscribed) return;
        ThemeService.ThemeChanged -= OnPaletteChanged;
        PreviewModeService.ModeChanged -= OnPreviewChanged;
        BackgroundService.BackgroundStateChanged -= NotifyBackgroundPropertiesChanged;
        _appearanceEventsSubscribed = false;
    }
}
