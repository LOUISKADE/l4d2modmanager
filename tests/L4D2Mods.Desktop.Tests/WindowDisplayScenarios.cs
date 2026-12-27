using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using Xunit;
using PixelRect = System.Drawing.Rectangle;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(-2520, 0, 2520, 1600, 1.5)]
    [InlineData(1920, -2100, 3840, 2100, 2)]
    [InlineData(-1280, -720, 1280, 680, 1.75)]
    [InlineData(42, 10, 1324, 718, 1.25)]
    public void DisplayLayout_preserves_negative_origins_and_anchors_within_work_area(
        int x, int y, int width, int height, double scale)
    {
        var work = new PixelRect(x, y, width, height);
        var dpi = new DpiScale(scale, scale);
        var factor = WindowDisplayLayout.ContentScale(work, dpi, 780, 520);
        PixelRect Fit(PixelRect r, bool center = false) =>
            WindowDisplayLayout.Fit(r, work, dpi, 780 * factor, 520 * factor, center);

        var centered = Fit(new PixelRect(0, 0, (int)(1380 * scale), (int)(820 * scale)), true);
        Assert.True(work.Contains(centered));
        Assert.InRange(work.Width - centered.Width - 2 * (centered.X - work.X), 0, 1);
        Assert.InRange(work.Height - centered.Height - 2 * (centered.Y - work.Y), 0, 1);
        Assert.Equal(centered, Fit(centered));
        var afterDisconnect = Fit(new PixelRect(4210, -3120, 4100, 2600));
        Assert.Equal(work, afterDisconnect);
        var corner = Fit(new PixelRect(work.Right + 30, work.Bottom + 60, 320, 180));
        Assert.Equal(work.Right, corner.Right);
        Assert.Equal(work.Bottom, corner.Bottom);
        Assert.True(work.Contains(corner));
        Assert.True(corner.Width / (factor * scale) >= 779 && corner.Height / (factor * scale) >= 519);

        Assert.Equal(default, WindowDisplayLayout.MaximizeInsets(work, work, dpi));
        var maximized = PixelRect.FromLTRB(x - 9, y - 12, work.Right + 14, work.Bottom + 8);
        Assert.Equal(new Thickness(9 / scale, 12 / scale, 14 / scale, 8 / scale),
            WindowDisplayLayout.MaximizeInsets(maximized, work, dpi));
    }

    [Fact]
    public void DisplayLayout_native_handle_fits_current_work_area_without_showing_the_window()
    {
        RunOnStaAndWait(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel();
            using var data = scope;
            var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
            {
                Width = 4800, Height = 2800, ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                var hwnd = new WindowInteropHelper(window).EnsureHandle();
                Assert.True(MainWindow.TryMeasureWindow(hwnd, out var fitted, out var work));
                Assert.True(work.Contains(fitted), $"Window {fitted}, work area {work}");
                Assert.True(fitted.Width > 0 && fitted.Height > 0);
                Assert.InRange(Math.Abs(fitted.Left - work.Left - (work.Width - fitted.Width) / 2), 0, 1);
                Assert.InRange(Math.Abs(fitted.Top - work.Top - (work.Height - fitted.Height) / 2), 0, 1);
                Assert.False(window.IsVisible);
                window.ReconcileDisplay(initial: true);
                Assert.True(MainWindow.TryMeasureWindow(hwnd, out var repeated, out _));
                Assert.Equal(fitted, repeated);
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void DisplayLayout_offscreen_window_changes_scale_and_renders_1600p_and_4K()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel();
            using var data = scope;
            var window = NewHiddenWindow(vm);
            var frame = (FrameworkElement)window.Content;
            // The test HWND stays off screen. Arrange its actual WPF content independently
            // so Win32's monitor-size limit cannot truncate a simulated larger display.
            window.Content = null;
            var canvas = new Canvas { Children = { frame } };
            window.Content = canvas;
            var output = Environment.GetEnvironmentVariable("L4D2MODS_DISPLAY_DIR");
            var service = new DpiService();
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                foreach (var (width, height, percent, section) in new[]
                {
                    (1280, 720, 200, "Mods"),
                    (2560, 1600, 150, "Home"),
                    (3840, 2160, 200, "Mods"),
                    (3840, 2160, 100, "Home"),
                    (1920, 1080, 125, "Mods"),
                })
                {
                    double scale = percent / 100d;
                    window.ApplyDisplayScale(new PixelRect(-width, 0, width, height), new DpiScale(scale, scale));
                    service.ApplyScale(scale, window.Resources);
                    double factor = frame.LayoutTransform.Value.M11;
                    var viewport = new Size(width / scale / factor, height / scale / factor);
                    Assert.True(viewport.Width >= 779 && viewport.Height >= 519);
                    Assert.Equal(780 * factor, window.MinWidth, 5);
                    Assert.Equal(520 * factor, window.MinHeight, 5);
                    if (width > 1280) Assert.Equal(1, factor);
                    Assert.Equal(1, ((Thickness)frame.FindResource("Dpi.Hairline")).Left * scale, 5);
                    frame.Width = viewport.Width;
                    frame.Height = viewport.Height;
                    vm.UpdateViewportSize(viewport.Width, viewport.Height);
                    await SelectPage(window, section);
                    if (!string.IsNullOrEmpty(output)) await Task.Delay(270);
                    window.UpdateLayout();
                    Assert.InRange(Math.Abs(frame.ActualWidth - viewport.Width), 0, 1);
                    Assert.InRange(Math.Abs(frame.ActualHeight - viewport.Height), 0, 1);
                    Assert.Equal(section, vm.ActiveSection);
                    Assert.True(window.Left < -1000 && window.Top < -1000);
                    var close = Visuals<Button>(frame).Single(b => b.Content as string == "\uE8BB" && b.IsVisible);
                    var anchor = close.TranslatePoint(new Point(), frame);
                    Assert.True(anchor.X > 0 && anchor.X + close.ActualWidth <= frame.ActualWidth + 1);
                    if (section == "Mods")
                    {
                        var list = Visuals<ListBox>(frame).Single(b => b.Name == "ModListBox" && b.IsVisible);
                        Assert.True(list.ActualHeight > 90 && list.ActualWidth > 300);
                        AssertListRowEdges(list, $"{width}x{height}-{percent}", checkSizes: true);
                    }
                    if (string.IsNullOrEmpty(output)) continue;
                    Directory.CreateDirectory(output);
                    var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                    bitmap.Render(frame);
                    var pixel = new byte[4];
                    foreach (int x in new[] { 4, width - 5 })
                    foreach (int y in new[] { 4, height - 5 })
                    {
                        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                        Assert.True(pixel[3] > 0, $"Blank edge in {width}x{height} at {percent}%: {x},{y}");
                    }
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var image = File.Create(Path.Combine(output, $"{width}x{height}-{percent}-{section}.png"));
                    encoder.Save(image);
                }
            }
            finally { window.Close(); }
        });
    }
}
