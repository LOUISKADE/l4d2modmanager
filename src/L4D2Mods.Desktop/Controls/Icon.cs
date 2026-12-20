using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfPath = System.Windows.Shapes.Path;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace L4D2Mods.Desktop.Controls;

/// <summary>
/// 24×24 线性单色矢量图标控件（ADR D7 / §4.5）：
/// 包装 <see cref="Viewbox"/> + 24×24 <see cref="Canvas"/> + <see cref="WpfPath"/>，
/// 默认 <c>Size=16</c>、<c>StrokeThickness=1.5</c>，自动继承父级 <see cref="TextElement.ForegroundProperty"/>
/// 并随主题热切换即时更新，绝不使用 Emoji 字符。
/// </summary>
public class Icon : FrameworkElement
{
    public const double DefaultSize = 16.0;
    public const double DefaultStrokeThickness = 1.5;
    public const double DefaultViewBoxSize = 24.0;

    public static readonly DependencyProperty DataProperty =
        DependencyProperty.Register(
            nameof(Data),
            typeof(Geometry),
            typeof(Icon),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnAppearanceChanged));

    public static readonly DependencyProperty SizeProperty =
        DependencyProperty.Register(
            nameof(Size),
            typeof(double),
            typeof(Icon),
            new FrameworkPropertyMetadata(
                DefaultSize,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty StrokeThicknessProperty =
        DependencyProperty.Register(
            nameof(StrokeThickness),
            typeof(double),
            typeof(Icon),
            new FrameworkPropertyMetadata(DefaultStrokeThickness, FrameworkPropertyMetadataOptions.AffectsRender, OnAppearanceChanged));

    public static readonly DependencyProperty IsFilledProperty =
        DependencyProperty.Register(
            nameof(IsFilled),
            typeof(bool),
            typeof(Icon),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnAppearanceChanged));

    public static readonly DependencyProperty ViewBoxSizeProperty =
        DependencyProperty.Register(
            nameof(ViewBoxSize),
            typeof(double),
            typeof(Icon),
            new FrameworkPropertyMetadata(
                DefaultViewBoxSize,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange,
                OnViewBoxSizeChanged));

    public static readonly DependencyProperty ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner(
            typeof(Icon),
            new FrameworkPropertyMetadata(
                WpfBrushes.Black,
                FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender,
                OnAppearanceChanged));

    private readonly WpfPath _path;
    private readonly Canvas _canvas;
    private readonly Viewbox _viewbox;

    public Icon()
    {
        SnapsToDevicePixels = false;
        UseLayoutRounding = true;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = System.Windows.HorizontalAlignment.Center;

        _path = new WpfPath
        {
            Stretch = Stretch.None,
            StrokeThickness = DefaultStrokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeDashCap = PenLineCap.Round,
        };

        _canvas = new Canvas
        {
            Width = DefaultViewBoxSize,
            Height = DefaultViewBoxSize,
        };
        _canvas.Children.Add(_path);

        _viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = _canvas,
        };

        AddVisualChild(_viewbox);
        AddLogicalChild(_viewbox);
        SyncPathAppearance();
    }

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool IsFilled
    {
        get => (bool)GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public double ViewBoxSize
    {
        get => (double)GetValue(ViewBoxSizeProperty);
        set => SetValue(ViewBoxSizeProperty, value);
    }

    public WpfBrush? Foreground
    {
        get => (WpfBrush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override int VisualChildrenCount => 1;

    protected override IEnumerator LogicalChildren
    {
        get
        {
            yield return _viewbox;
        }
    }

    protected override Visual GetVisualChild(int index)
    {
        if (index != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return _viewbox;
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        var target = double.IsNaN(Size) || double.IsInfinity(Size) || Size <= 0 ? DefaultSize : Size;
        var width = double.IsNaN(Width)
            ? (double.IsInfinity(availableSize.Width) ? target : Math.Min(target, availableSize.Width))
            : (double.IsInfinity(availableSize.Width) ? Width : Math.Min(Width, availableSize.Width));
        var height = double.IsNaN(Height)
            ? (double.IsInfinity(availableSize.Height) ? target : Math.Min(target, availableSize.Height))
            : (double.IsInfinity(availableSize.Height) ? Height : Math.Min(Height, availableSize.Height));

        var constraint = new WpfSize(Math.Max(0, width), Math.Max(0, height));
        _viewbox.Measure(constraint);
        return constraint;
    }

    protected override WpfSize ArrangeOverride(WpfSize finalSize)
    {
        _viewbox.Arrange(new Rect(new WpfPoint(0, 0), finalSize));
        return finalSize;
    }

    private static void OnAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Icon icon)
        {
            icon.SyncPathAppearance();
        }
    }

    private static void OnViewBoxSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Icon icon)
        {
            var box = double.IsNaN(icon.ViewBoxSize) || double.IsInfinity(icon.ViewBoxSize) || icon.ViewBoxSize <= 0
                ? DefaultViewBoxSize
                : icon.ViewBoxSize;
            icon._canvas.Width = box;
            icon._canvas.Height = box;
        }
    }

    private void SyncPathAppearance()
    {
        _path.Data = Data;
        if (IsFilled)
        {
            _path.Fill = Foreground;
            _path.Stroke = null;
            _path.StrokeThickness = 0;
        }
        else
        {
            _path.Fill = null;
            _path.Stroke = Foreground;
            _path.StrokeThickness = double.IsNaN(StrokeThickness) || StrokeThickness < 0
                ? DefaultStrokeThickness
                : StrokeThickness;
        }
    }
}
