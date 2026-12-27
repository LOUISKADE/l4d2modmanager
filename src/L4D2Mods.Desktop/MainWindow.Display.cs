using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;

namespace L4D2Mods.Desktop;

// Keep coordinates in physical desktop pixels. Negative origins are valid on left and upper monitors.
// Only sizes and insets cross the WPF device-independent pixel boundary.
internal static class WindowDisplayLayout
{
    internal static double ContentScale(Rectangle work, DpiScale dpi, double minWidth, double minHeight) =>
        Math.Min(1, Math.Min(work.Width / (minWidth * dpi.DpiScaleX), work.Height / (minHeight * dpi.DpiScaleY)));

    internal static Rectangle Fit(Rectangle bounds, Rectangle work, DpiScale dpi,
        double minWidth, double minHeight, bool center)
    {
        static int FitSize(int requested, int available, double minimum, double scale, bool initial)
        {
            int minPixels = Math.Min(available, (int)Math.Ceiling(minimum * scale));
            int padding = initial ? (int)Math.Round(24 * scale) : 0;
            return Math.Clamp(requested, minPixels, Math.Max(minPixels, available - padding));
        }

        int width = FitSize(bounds.Width, work.Width, minWidth, dpi.DpiScaleX, center);
        int height = FitSize(bounds.Height, work.Height, minHeight, dpi.DpiScaleY, center);
        int x = center ? work.Left + (work.Width - width) / 2 : Math.Clamp(bounds.Left, work.Left, work.Right - width);
        int y = center ? work.Top + (work.Height - height) / 2 : Math.Clamp(bounds.Top, work.Top, work.Bottom - height);
        return new Rectangle(x, y, width, height);
    }

    internal static Thickness MaximizeInsets(Rectangle client, Rectangle work, DpiScale dpi) =>
        new(Math.Max(0, work.Left - client.Left) / dpi.DpiScaleX,
            Math.Max(0, work.Top - client.Top) / dpi.DpiScaleY,
            Math.Max(0, client.Right - work.Right) / dpi.DpiScaleX,
            Math.Max(0, client.Bottom - work.Bottom) / dpi.DpiScaleY);

    // A snapped window may intentionally extend past rcWork. Only recover a lost drag target.
    internal static bool CanDragCaption(Rectangle bounds, Rectangle work, DpiScale dpi, double captionHeight)
    {
        int px(double dip) => (int)Math.Ceiling(dip * dpi.DpiScaleX);
        int py(double dip) => (int)Math.Ceiling(dip * dpi.DpiScaleY);
        var caption = Rectangle.FromLTRB(bounds.Left + px(6), bounds.Top + py(6),
            bounds.Right - px(144), bounds.Top + py(captionHeight));
        var visible = Rectangle.Intersect(caption, work);
        return visible.Width >= px(48) && visible.Height >= py(Math.Min(12, captionHeight / 2));
    }
}

public partial class MainWindow
{
    private HwndSource? _displaySource;
    private Rectangle _lastWorkArea;
    private WindowState _restoreState = WindowState.Normal;
    private double _baseMinWidth, _baseMinHeight;
    private bool _moving, _displayCheckQueued, _displayChanged;

    private void AttachDisplayTracking()
    {
        _baseMinWidth = MinWidth;
        _baseMinHeight = MinHeight;
        SourceInitialized += (_, _) =>
        {
            // Explicit, non-interactive off-screen hosts control their own geometry.
            if (WindowStartupLocation == WindowStartupLocation.Manual && !ShowActivated && !ShowInTaskbar) return;
            _displaySource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _displaySource?.AddHook(OnDisplayMessage);
            // Size the HWND before the first visible frame. Avoid measuring an unarranged maximized client.
            if (WindowState == WindowState.Normal) ReconcileDisplay(initial: true);
        };
        DpiChanged += (_, _) => ScheduleDisplayCheck();
        LocationChanged += (_, _) => ScheduleDisplayCheck(force: false);
        TitleBarHost.SizeChanged += (_, _) => SyncScaledCaption();
        RootFrameBorder.SizeChanged += (_, _) => SyncScaledCaption();
        Closed += (_, _) =>
        {
            if (_displaySource is { IsDisposed: false }) _displaySource.RemoveHook(OnDisplayMessage);
            _displaySource = null;
        };
    }

    private nint OnDisplayMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int displayChange = 0x007E, settingChange = 0x001A, setWorkArea = 0x002F;
        const int enterSizeMove = 0x0231, exitSizeMove = 0x0232;
        switch (message)
        {
            case enterSizeMove:
                _moving = true;
                break;
            case exitSizeMove:
                _moving = false;
                ScheduleDisplayCheck(force: false);
                break;
            case displayChange:
            case settingChange when wParam == setWorkArea:
                ScheduleDisplayCheck();
                break;
        }
        return 0;
    }

    // Allow WPF to finish its native DPI resize. Never reposition a window under the user's pointer.
    private void ScheduleDisplayCheck(bool force = true)
    {
        if (_displaySource is null || !IsLoaded) return;
        _displayChanged |= force;
        if (_moving || _displayCheckQueued) return;
        _displayCheckQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _displayCheckQueued = false;
            if (!_moving) ReconcileDisplay(initial: false);
        }, DispatcherPriority.Loaded);
    }

    internal static bool TryMeasureWindow(nint hwnd, out Rectangle bounds, out Rectangle work)
    {
        bounds = work = default;
        if (hwnd == 0 || !GetWindowRect(hwnd, out var rect)) return false;
        work = Screen.FromHandle(hwnd).WorkingArea;
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return work.Width > 0 && work.Height > 0;
    }

    internal void ReconcileDisplay(bool initial)
    {
        if (_displaySource is not { IsDisposed: false } source || WindowState == WindowState.Minimized) return;
        var hwnd = source.Handle;
        if (!TryMeasureWindow(hwnd, out var bounds, out var work)) return;
        var refreshScale = initial || _displayChanged || _lastWorkArea != work;
        _displayChanged = false;
        _lastWorkArea = work;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (refreshScale) ApplyDisplayScale(work, dpi);

        if (WindowState == WindowState.Maximized)
        {
            // WindowChrome can leave asymmetric non-client overhang. Measure the client, not the primary monitor.
            var start = PointToScreen(default);
            var end = PointToScreen(new System.Windows.Point(ActualWidth, ActualHeight));
            var client = Rectangle.FromLTRB((int)Math.Round(start.X), (int)Math.Round(start.Y),
                (int)Math.Round(end.X), (int)Math.Round(end.Y));
            if (client.IntersectsWith(work))
                RootFrameBorder.Margin = WindowDisplayLayout.MaximizeInsets(client, work, dpi);
            SyncScaledCaption();
            return;
        }

        if (!initial)
        {
            double caption = _vm.TitleBarHeight * RootFrameBorder.LayoutTransform.Value.M22;
            if (work.Contains(bounds) || WindowDisplayLayout.CanDragCaption(bounds, work, dpi, caption)) return;
            if (Screen.AllScreens.Any(s => WindowDisplayLayout.CanDragCaption(bounds, s.WorkingArea, dpi, caption))) return;
        }

        var target = WindowDisplayLayout.Fit(bounds, work, dpi, MinWidth, MinHeight,
            initial && WindowStartupLocation == WindowStartupLocation.CenterScreen);
        if (bounds != target)
        {
            const uint noZOrder = 0x0004, noActivate = 0x0010;
            SetWindowPos(hwnd, 0, target.X, target.Y, target.Width, target.Height, noZOrder | noActivate);
        }
    }

    // A small or high-scaling screen can have less space than the minimum supported logical layout.
    internal void ApplyDisplayScale(Rectangle work, DpiScale dpi)
    {
        double factor = WindowDisplayLayout.ContentScale(work, dpi, _baseMinWidth, _baseMinHeight);
        MinWidth = _baseMinWidth * factor;
        MinHeight = _baseMinHeight * factor;
        RootFrameBorder.LayoutTransform = factor < 1 ? new ScaleTransform(factor, factor) : Transform.Identity;
        SyncScaledCaption();
    }

    private void SyncScaledCaption()
    {
        if (WindowChrome.GetWindowChrome(this) is not { IsFrozen: false } chrome) return;
        double factor = RootFrameBorder.LayoutTransform.Value.M22;
        double title = TitleBarHost.ActualHeight > 0 ? TitleBarHost.ActualHeight : _vm.TitleBarHeight;
        double bottom = RootFrameBorder.Margin.Top + (RootFrameBorder.BorderThickness.Top + title) * factor;
        if (Math.Abs(chrome.CaptionHeight - bottom) > 0.01)
            chrome.SetCurrentValue(WindowChrome.CaptionHeightProperty, bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect bounds);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
