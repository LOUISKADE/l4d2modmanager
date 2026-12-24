using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>外观设置页中的单个主题预设卡片视图模型。</summary>
public sealed partial class ThemePresetItemViewModel : ObservableObject
{
    public ThemePresetItemViewModel(ThemePresetInfo preset, bool isSelected)
    {
        Preset = preset;
        _isSelected = isSelected;
    }

    public ThemePresetInfo Preset { get; }

    public string Id => Preset.Id;
    public string DisplayName => Preset.DisplayName;
    public string EnglishTag => Preset.EnglishTag;
    public string PolarityLabel => Preset.PolarityLabel;
    public string Description => Preset.Description;
    public SolidColorBrush SwatchBase => Preset.SwatchBase;
    public SolidColorBrush SwatchSurface => Preset.SwatchSurface;
    public SolidColorBrush SwatchBrand => Preset.SwatchBrand;
    public SolidColorBrush SwatchAccent => Preset.SwatchAccent;
    public SolidColorBrush SwatchText => Preset.SwatchText;

    [ObservableProperty]
    private bool _isSelected;
}
