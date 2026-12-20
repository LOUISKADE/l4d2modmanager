using System.Windows;
using L4D2Mods.Desktop.Controls;

namespace L4D2Mods.Desktop.Behaviors;

/// <summary>
/// v3.0 缩略图预览显示模式：
/// <list type="bullet">
/// <item><description><see cref="Color"/>：原色高清展示。</description></item>
/// <item><description><see cref="Soft"/>：默认柔和压暗（叠加 <c>Brush.Surface.ImageDim</c>，悬停/选中时 120ms 淡出）。</description></item>
/// <item><description><see cref="Privacy"/>：隐私防社死模式（<c>DecodePixelWidth=8</c> + <c>BitmapScalingMode.Linear</c> 原生糊化，按住 Alt 临时揭示）。</description></item>
/// </list>
/// </summary>
public enum PreviewDisplayMode
{
    Color = 0,
    Soft = 1,
    Privacy = 2,
}

/// <summary>
/// 可视树继承的预览模式与 Alt 临时揭示状态附加属性（ADR D8 / §6.1）。
/// 挂在窗口根部后，所有后代 <see cref="Thumbnail"/> 与挂载 <see cref="ThumbnailLoader"/> 的图像自动响应热切换。
/// </summary>
public static class PreviewMode
{
    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.RegisterAttached(
            "Mode",
            typeof(PreviewDisplayMode),
            typeof(PreviewMode),
            new FrameworkPropertyMetadata(
                PreviewDisplayMode.Soft,
                FrameworkPropertyMetadataOptions.Inherits,
                OnPreviewPropertyChanged));

    public static readonly DependencyProperty IsRevealActiveProperty =
        DependencyProperty.RegisterAttached(
            "IsRevealActive",
            typeof(bool),
            typeof(PreviewMode),
            new FrameworkPropertyMetadata(
                false,
                FrameworkPropertyMetadataOptions.Inherits,
                OnPreviewPropertyChanged));

    public static PreviewDisplayMode GetMode(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (PreviewDisplayMode)obj.GetValue(ModeProperty);
    }

    public static void SetMode(DependencyObject obj, PreviewDisplayMode value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(ModeProperty, value);
    }

    public static bool GetIsRevealActive(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (bool)obj.GetValue(IsRevealActiveProperty);
    }

    public static void SetIsRevealActive(DependencyObject obj, bool value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(IsRevealActiveProperty, value);
    }

    /// <summary>
    /// 当前元素是否处于隐私马赛克糊化状态（Privacy 模式且未按住 Alt 揭示）。
    /// </summary>
    public static bool IsPrivacyMosaicActive(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return GetMode(obj) == PreviewDisplayMode.Privacy && !GetIsRevealActive(obj);
    }

    private static void OnPreviewPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ThumbnailLoader.OnPreviewStateChanged(d);

        if (d is Thumbnail thumbnail)
        {
            thumbnail.OnPreviewStateChanged();
        }
    }
}
