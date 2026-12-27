using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using L4D2Mods.Desktop.Behaviors;
using WpfImage = System.Windows.Controls.Image;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace L4D2Mods.Desktop.Controls;

/// <summary>
/// v3.0 异步缩略图容器控件（ADR D8 / §6.1）：
/// <list type="bullet">
/// <item><description>内部挂载 <see cref="ThumbnailLoader"/> 实现异步字节预算 LRU 解码与 DPI 自动分档。</description></item>
/// <item><description><see cref="PreviewDisplayMode.Soft"/> 模式下叠加 <c>Brush.Surface.ImageDim</c> 压暗遮罩，悬停/选中时以 120ms <c>Opacity</c> 淡出。</description></item>
/// <item><description><see cref="PreviewDisplayMode.Privacy"/> 模式下由 <see cref="ThumbnailLoader"/> 以 8px + <see cref="BitmapScalingMode.Linear"/> 原生糊化，按住 Alt 临时揭示。</description></item>
/// <item><description>无图或加载中展示统一沉降占位面，全链路 0 <c>Effect</c>。</description></item>
/// </list>
/// </summary>
public class Thumbnail : FrameworkElement
{
    private static readonly Geometry PlaceholderGeometry = CreateFrozenGeometry(
        "M 3,5 H 21 V 19 H 3 Z M 3,16 L 8,11 L 12,15 L 15,12 L 21,18 M 14,9 A 1.5,1.5 0 1 0 17,9 A 1.5,1.5 0 1 0 14,9 Z");

    private static readonly Geometry PrivacyEyeOffGeometry = CreateFrozenGeometry(
        "M 3,3 L 21,21 M 10.6,6.1 A 9.8,9.8 0 0 1 12,6 C 17,6 21,12 21,12 A 15,15 0 0 1 18.4,15.2 M 6.6,6.6 C 4.4,8 3,12 3,12 C 3,12 7,18 12,18 A 8.6,8.6 0 0 0 16.3,16.8");

    private static readonly DependencyPropertyKey HasImagePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(HasImage),
            typeof(bool),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty HasImageProperty = HasImagePropertyKey.DependencyProperty;

    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(
            nameof(Source),
            typeof(string),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty BucketWidthProperty =
        DependencyProperty.Register(
            nameof(BucketWidth),
            typeof(int),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(0, OnBucketWidthChanged));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(CornerRadius),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(new CornerRadius(3), OnCornerRadiusChanged));

    public static readonly DependencyProperty StretchProperty =
        DependencyProperty.Register(
            nameof(Stretch),
            typeof(Stretch),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(Stretch.UniformToFill, OnStretchChanged));

    public static readonly DependencyProperty IsRevealedProperty =
        DependencyProperty.Register(
            nameof(IsRevealed),
            typeof(bool),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(false, OnOverlayTriggerChanged));

    public static readonly DependencyProperty AlwaysFullProperty =
        DependencyProperty.Register(
            nameof(AlwaysFull),
            typeof(bool),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(false, OnOverlayTriggerChanged));

    public static readonly DependencyProperty ShowPrivacyHintProperty =
        DependencyProperty.Register(
            nameof(ShowPrivacyHint),
            typeof(bool),
            typeof(Thumbnail),
            new FrameworkPropertyMetadata(false, OnOverlayTriggerChanged));

    private sealed class TrackedImage(Action<BitmapSource?> onSourceChanged) : WpfImage
    {
        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == SourceProperty)
            {
                onSourceChanged(Source as BitmapSource);
            }
        }
    }

    private readonly Border _rootBorder;
    private readonly Grid _clipHost;
    private readonly Grid _placeholder;
    private readonly TrackedImage _image;
    private readonly Border _dimOverlay;
    private readonly Border _privacyHint;
    private double _lastDimTargetOpacity = double.NaN;

    public Thumbnail()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        var placeholderIcon = new Icon
        {
            Data = PlaceholderGeometry,
            Size = 18,
            StrokeThickness = 1.5,
            Opacity = 0.45,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        placeholderIcon.SetResourceReference(Icon.ForegroundProperty, "Brush.Text.Tertiary");

        _placeholder = new Grid
        {
            IsHitTestVisible = false,
        };
        _placeholder.Children.Add(placeholderIcon);

        _image = new TrackedImage(OnImageSourceApplied)
        {
            Stretch = Stretch.UniformToFill,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };

        _dimOverlay = new Border
        {
            Opacity = 0,
            IsHitTestVisible = false,
        };
        _dimOverlay.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ImageDim");

        var hintIcon = new Icon
        {
            Data = PrivacyEyeOffGeometry,
            Size = 12,
            StrokeThickness = 1.5,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        hintIcon.SetResourceReference(Icon.ForegroundProperty, "Brush.Text.Primary");

        var hintText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        hintText.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        hintText.SetResourceReference(TextBlock.TextProperty, "Str.Thumbnail.PrivacyHint");
        hintText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");

        var hintPanel = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        hintPanel.Children.Add(hintIcon);
        hintPanel.Children.Add(hintText);

        _privacyHint = new Border
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(3),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = hintPanel,
        };
        _privacyHint.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Sunken");

        _clipHost = new Grid
        {
            ClipToBounds = true,
        };
        _clipHost.Children.Add(_placeholder);
        _clipHost.Children.Add(_image);
        _clipHost.Children.Add(_dimOverlay);
        _clipHost.Children.Add(_privacyHint);
        _clipHost.SizeChanged += (_, _) => UpdateClip();

        _rootBorder = new Border
        {
            CornerRadius = CornerRadius,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Child = _clipHost,
        };
        _rootBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Sunken");
        _rootBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Stroke.Subtle");
        _rootBorder.SetResourceReference(Border.BorderThicknessProperty, "Dpi.Hairline");

        AddVisualChild(_rootBorder);
        AddLogicalChild(_rootBorder);

        SizeChanged += (_, _) => UpdateBucketWidth();
        Loaded += (_, _) =>
        {
            UpdateBucketWidth();
            UpdateOverlayState(animate: false);
        };

        UpdateBucketWidth();
        UpdateOverlayState(animate: false);
    }

    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>
    /// 指定解码目标宽（向上归档到 128/256/512）；默认 0 表示按控件实际宽度 × 当前 DPI 自动选档。
    /// </summary>
    public int BucketWidth
    {
        get => (int)GetValue(BucketWidthProperty);
        set => SetValue(BucketWidthProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <summary>
    /// 供外层行/卡片绑定（如选中或父容器悬停）以在 <see cref="PreviewDisplayMode.Soft"/> 模式下临时淡出压暗遮罩。
    /// </summary>
    public bool IsRevealed
    {
        get => (bool)GetValue(IsRevealedProperty);
        set => SetValue(IsRevealedProperty, value);
    }

    /// <summary>
    /// 为 <see langword="true"/> 时在 <see cref="PreviewDisplayMode.Soft"/> 模式下不叠加压暗遮罩（如详情抽屉大图）。
    /// </summary>
    public bool AlwaysFull
    {
        get => (bool)GetValue(AlwaysFullProperty);
        set => SetValue(AlwaysFullProperty, value);
    }

    /// <summary>
    /// 为 <see langword="true"/> 时在隐私未揭示状态下于右下角显示“隐私模式 · 按住 Alt 查看”角标。
    /// </summary>
    public bool ShowPrivacyHint
    {
        get => (bool)GetValue(ShowPrivacyHintProperty);
        set => SetValue(ShowPrivacyHintProperty, value);
    }

    public bool HasImage
    {
        get => (bool)GetValue(HasImageProperty);
        private set => SetValue(HasImagePropertyKey, value);
    }

    internal WpfImage InnerImage => _image;

    internal double DimOverlayOpacity => _dimOverlay.Opacity;

    protected override int VisualChildrenCount => 1;

    protected override IEnumerator LogicalChildren
    {
        get
        {
            yield return _rootBorder;
        }
    }

    protected override Visual GetVisualChild(int index)
    {
        if (index != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return _rootBorder;
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        _rootBorder.Measure(availableSize);
        return _rootBorder.DesiredSize;
    }

    protected override WpfSize ArrangeOverride(WpfSize finalSize)
    {
        _rootBorder.Arrange(new Rect(new WpfPoint(0, 0), finalSize));
        UpdateClip();
        return finalSize;
    }

    protected override void OnMouseEnter(WpfMouseEventArgs e)
    {
        base.OnMouseEnter(e);
        UpdateOverlayState(animate: true);
    }

    protected override void OnMouseLeave(WpfMouseEventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateOverlayState(animate: true);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateBucketWidth();
    }

    internal void OnPreviewStateChanged()
    {
        UpdateOverlayState(animate: IsLoaded);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Thumbnail thumbnail)
        {
            thumbnail.UpdateBucketWidth();
            ThumbnailLoader.SetSource(thumbnail._image, e.NewValue as string);
        }
    }

    private static void OnBucketWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Thumbnail thumbnail)
        {
            thumbnail.UpdateBucketWidth();
        }
    }

    private static void OnCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Thumbnail thumbnail)
        {
            thumbnail._rootBorder.CornerRadius = thumbnail.CornerRadius;
            thumbnail.UpdateClip();
        }
    }

    private static void OnStretchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Thumbnail thumbnail)
        {
            thumbnail._image.Stretch = thumbnail.Stretch;
        }
    }

    private static void OnOverlayTriggerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Thumbnail thumbnail)
        {
            thumbnail.UpdateOverlayState(animate: thumbnail.IsLoaded);
        }
    }

    private void OnImageSourceApplied(BitmapSource? bitmap)
    {
        HasImage = bitmap is not null;
        _placeholder.Visibility = HasImage ? Visibility.Collapsed : Visibility.Visible;
        UpdateOverlayState(animate: false);
    }

    private void UpdateBucketWidth()
    {
        int targetBucket;
        if (BucketWidth > 0)
        {
            targetBucket = ThumbnailLoader.NormalizeBucketWidth(BucketWidth);
        }
        else
        {
            var dipWidth = ActualWidth > 0
                ? ActualWidth
                : (!double.IsNaN(Width) && Width > 0 ? Width : ThumbnailLoader.SmallBucketWidth);

            var dpiScale = 1.0;
            try
            {
                dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            }
            catch
            {
                dpiScale = 1.0;
            }

            targetBucket = ThumbnailLoader.SelectBucketWidth(dipWidth, dpiScale);
        }

        if (ThumbnailLoader.GetBucketWidth(_image) != targetBucket)
        {
            ThumbnailLoader.SetBucketWidth(_image, targetBucket);
        }
    }

    private void UpdateClip()
    {
        var width = _clipHost.ActualWidth;
        var height = _clipHost.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            _clipHost.Clip = null;
            return;
        }

        var radius = Math.Max(0, CornerRadius.TopLeft - 1.0);
        if (radius <= 0)
        {
            _clipHost.Clip = null;
            return;
        }

        var geometry = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        geometry.Freeze();
        _clipHost.Clip = geometry;
    }

    private void UpdateOverlayState(bool animate)
    {
        var mode = PreviewMode.GetMode(this);
        var isRevealActive = PreviewMode.GetIsRevealActive(this);

        var shouldDim = HasImage
            && mode == PreviewDisplayMode.Soft
            && !AlwaysFull
            && !IsRevealed
            && !IsMouseOver;

        var targetOpacity = shouldDim ? 1.0 : 0.0;
        var showHint = ShowPrivacyHint
            && HasImage
            && mode == PreviewDisplayMode.Privacy
            && !isRevealActive;
        var nextHintVisibility = showHint ? Visibility.Visible : Visibility.Collapsed;
        if (_privacyHint.Visibility != nextHintVisibility)
        {
            _privacyHint.Visibility = nextHintVisibility;
            _privacyHint.InvalidateMeasure();
            _clipHost.InvalidateMeasure();
            _clipHost.InvalidateArrange();
            _rootBorder.InvalidateArrange();
            InvalidateArrange();
        }

        if (!double.IsNaN(_lastDimTargetOpacity) && Math.Abs(_lastDimTargetOpacity - targetOpacity) < 0.001)
        {
            return;
        }

        _lastDimTargetOpacity = targetOpacity;
        var duration = ResolveFastDuration();
        if (!animate || !SystemParameters.ClientAreaAnimation || !duration.HasTimeSpan || duration.TimeSpan <= TimeSpan.Zero)
        {
            _dimOverlay.BeginAnimation(OpacityProperty, null);
            _dimOverlay.Opacity = targetOpacity;
            return;
        }

        var animation = new DoubleAnimation(targetOpacity, duration)
        {
            EasingFunction = TryFindResource("Ease.Out") as IEasingFunction,
            FillBehavior = FillBehavior.HoldEnd,
        };
        _dimOverlay.BeginAnimation(OpacityProperty, animation);
    }

    private Duration ResolveFastDuration()
    {
        var resource = TryFindResource("Motion.Fast");
        return resource switch
        {
            Duration d => d,
            TimeSpan ts => new Duration(ts),
            _ => new Duration(TimeSpan.FromMilliseconds(120)),
        };
    }

    private static Geometry CreateFrozenGeometry(string pathData)
    {
        var geometry = Geometry.Parse(pathData);
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        return geometry;
    }
}
