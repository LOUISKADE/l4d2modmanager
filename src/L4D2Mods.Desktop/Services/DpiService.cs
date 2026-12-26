using System.Windows;
using System.Windows.Media;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 DPI 发丝线动态补偿服务（§4.4）：
/// 在 100% / 125% / 150% 及多显示器切换 DPI 时计算 <c>1.0 / dpiScale</c> 并刷新 <c>Dpi.xaml</c>（槽位 3）
/// 中的 <c>Dpi.Hairline*</c> 资源键，确保 150% DPI 下发丝线严格渲染为 1 物理像素而非 2 物理像素。
/// </summary>
public sealed class DpiService
{
    public const int DpiSlot = 3;

    public double CurrentDpiScale { get; private set; } = 1.0;

    public double CurrentHairlineDip => ComputeHairlineDip(CurrentDpiScale);

    public static double ComputeHairlineDip(double dpiScale)
    {
        if (double.IsNaN(dpiScale) || double.IsInfinity(dpiScale) || dpiScale <= 0)
        {
            return 1.0;
        }

        return 1.0 / dpiScale;
    }

    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            ApplyScale(dpi.DpiScaleX);
        }

        void OnDpiChanged(object sender, System.Windows.DpiChangedEventArgs e)
        {
            ApplyScale(e.NewDpi.DpiScaleX);
        }

        void OnClosed(object? sender, EventArgs e)
        {
            window.Loaded -= OnLoaded;
            window.DpiChanged -= OnDpiChanged;
            window.Closed -= OnClosed;
        }

        window.Loaded += OnLoaded;
        window.DpiChanged += OnDpiChanged;
        window.Closed += OnClosed;

        if (window.IsLoaded)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            ApplyScale(dpi.DpiScaleX);
        }
    }

    public void ApplyScale(double dpiScale, ResourceDictionary? targetResources = null)
    {
        var effectiveScale = (double.IsNaN(dpiScale) || double.IsInfinity(dpiScale) || dpiScale <= 0)
            ? 1.0
            : dpiScale;

        var hairline = ComputeHairlineDip(effectiveScale);
        CurrentDpiScale = effectiveScale;

        var root = targetResources ?? System.Windows.Application.Current?.Resources;
        if (root is null)
        {
            return;
        }

        var target = root.MergedDictionaries.Count > DpiSlot
            ? root.MergedDictionaries[DpiSlot]
            : root;

        if (target["Dpi.HairlineValue"] is double existing && existing == hairline
            && target.Contains("Dpi.Hairline") && target.Contains("Dpi.Hairline.Top")
            && target.Contains("Dpi.Hairline.Bottom") && target.Contains("Dpi.Hairline.Left")
            && target.Contains("Dpi.Hairline.Right")) return;

        if (target.IsReadOnly && root.MergedDictionaries.Count > DpiSlot)
        {
            root.MergedDictionaries[DpiSlot] = BuildDpiDictionary(hairline);
            return;
        }

        WriteHairlineTokens(target, hairline);
    }

    public static ResourceDictionary BuildDpiDictionary(double hairlineDip)
    {
        var dict = new ResourceDictionary();
        WriteHairlineTokens(dict, hairlineDip);
        return dict;
    }

    private static void WriteHairlineTokens(ResourceDictionary target, double hairlineDip)
    {
        target["Dpi.HairlineValue"] = hairlineDip;
        target["Dpi.Hairline"] = new Thickness(hairlineDip);
        target["Dpi.Hairline.Top"] = new Thickness(0, hairlineDip, 0, 0);
        target["Dpi.Hairline.Bottom"] = new Thickness(0, 0, 0, hairlineDip);
        target["Dpi.Hairline.Left"] = new Thickness(hairlineDip, 0, 0, 0);
        target["Dpi.Hairline.Right"] = new Thickness(0, 0, hairlineDip, 0);
    }
}
