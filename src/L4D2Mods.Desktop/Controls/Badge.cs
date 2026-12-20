using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using L4D2Mods.Desktop.ViewModels;
using WpfBrush = System.Windows.Media.Brush;
using WpfControl = System.Windows.Controls.Control;

namespace L4D2Mods.Desktop.Controls;

/// <summary>
/// v3.0 语义徽标控件（§4.6）：
/// 通过 <see cref="Tone"/> 自动映射 <c>Brush.Signal.{Tone}</c> / <c>.Fg</c> / <c>.Soft</c> / <c>.Line</c>，
/// 支持文本、矢量图标与语义状态圆点，全面取代 v2 的十六进制色值绑定。
/// </summary>
public class Badge : WpfControl
{
    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(
            nameof(Tone),
            typeof(Tone),
            typeof(Badge),
            new FrameworkPropertyMetadata(Tone.Neutral, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(
            nameof(Text),
            typeof(string),
            typeof(Badge),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty IconDataProperty =
        DependencyProperty.Register(
            nameof(IconData),
            typeof(Geometry),
            typeof(Badge),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ShowDotProperty =
        DependencyProperty.Register(
            nameof(ShowDot),
            typeof(bool),
            typeof(Badge),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(CornerRadius),
            typeof(Badge),
            new FrameworkPropertyMetadata(new CornerRadius(3), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(
            nameof(IconSize),
            typeof(double),
            typeof(Badge),
            new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty DotBrushProperty =
        DependencyProperty.Register(
            nameof(DotBrush),
            typeof(WpfBrush),
            typeof(Badge),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    static Badge()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(Badge),
            new FrameworkPropertyMetadata(typeof(Badge)));
    }

    public Tone Tone
    {
        get => (Tone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public Geometry? IconData
    {
        get => (Geometry?)GetValue(IconDataProperty);
        set => SetValue(IconDataProperty, value);
    }

    public bool ShowDot
    {
        get => (bool)GetValue(ShowDotProperty);
        set => SetValue(ShowDotProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public WpfBrush? DotBrush
    {
        get => (WpfBrush?)GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new BadgeAutomationPeer(this);

    private sealed class BadgeAutomationPeer(Badge owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetClassNameCore() => nameof(Badge);

        protected override string GetNameCore()
        {
            var baseName = base.GetNameCore();
            if (!string.IsNullOrEmpty(baseName))
            {
                return baseName;
            }

            return ((Badge)Owner).Text ?? string.Empty;
        }
    }
}
