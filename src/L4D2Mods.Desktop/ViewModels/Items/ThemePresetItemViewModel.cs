using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>外观设置页中的单个主题预设卡片视图模型（含结构特征缩略预览令牌）。</summary>
public sealed partial class ThemePresetItemViewModel : ObservableObject
{
    public ThemePresetItemViewModel(ThemePresetInfo preset, bool isSelected)
    {
        Preset = preset;
        _isSelected = isSelected;
    }

    public ThemePresetInfo Preset { get; }

    public string Id => Preset.Id;
    public string DisplayName => Loc.IsEnglish && !string.IsNullOrWhiteSpace(Preset.EnglishTitle)
        ? Preset.EnglishTitle
        : Preset.DisplayName;
    // WPF item peers fall back to the item's text for a templated row.
    public override string ToString() => DisplayName;
    public string EnglishTag => Preset.EnglishTag;
    public string StyleCue => Loc.IsEnglish && !string.IsNullOrWhiteSpace(Preset.StyleCueEn)
        ? Preset.StyleCueEn
        : Preset.StyleCue;
    public string PolarityLabel => Loc.Pick(Preset.PolarityLabel, Preset.IsDark ? "Dark" : "Light");
    public string Description => Loc.IsEnglish ? $"{StyleCue} · {PolarityLabel}" : Preset.Description;

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(EnglishTag));
        OnPropertyChanged(nameof(StyleCue));
        OnPropertyChanged(nameof(PolarityLabel));
        OnPropertyChanged(nameof(Description));
    }
    public SolidColorBrush SwatchBase => Preset.SwatchBase;
    public SolidColorBrush SwatchSurface => Preset.SwatchSurface;
    public SolidColorBrush SwatchTitleBar => Preset.SwatchTitleBar;
    public SolidColorBrush SwatchStroke => Preset.SwatchStroke;
    public SolidColorBrush SwatchBrand => Preset.SwatchBrand;
    public SolidColorBrush SwatchAccent => Preset.SwatchAccent;
    public SolidColorBrush SwatchText => Preset.SwatchText;
    public SolidColorBrush SwatchShadow => Preset.SwatchShadow;
    public CornerRadius SwatchRadius => Preset.SwatchRadius;
    public Thickness SwatchBorderThickness => Preset.SwatchBorderThickness;
    public Thickness SwatchShadowOffset => Preset.SwatchShadowOffset;

    [ObservableProperty]
    private bool _isSelected;
}
