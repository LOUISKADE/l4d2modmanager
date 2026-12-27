using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Packing;
using Xunit;
using PixelRect = System.Drawing.Rectangle;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static string? DisplayEvidence => Environment.GetEnvironmentVariable("L4D2MODS_DISPLAY_DIR");

    private static void WriteDisplayResult(string sample)
    {
        if (string.IsNullOrEmpty(DisplayEvidence)) return;
        Directory.CreateDirectory(DisplayEvidence);
        File.AppendAllText(Path.Combine(DisplayEvidence, "display-boundaries.log"), sample + Environment.NewLine);
    }

    private static void AssertListRowEdges(ListBox list, string label, bool checkSizes = false)
    {
        var scroll = Visuals<ScrollViewer>(list).First(s => s.IsVisible);
        var presenter = Visuals<ScrollContentPresenter>(scroll).First(p => p.IsVisible);
        var rows = Visuals<ListBoxItem>(list).Where(r => r.IsVisible &&
            ItemsControl.ItemsControlFromItemContainer(r) == list).ToArray();
        Assert.NotEmpty(rows);
        double rowRight = rows.Max(r => r.TranslatePoint(new Point(r.ActualWidth, 0), presenter).X);
        double maxOverflow = rowRight - scroll.ViewportWidth;
        WriteDisplayResult($"{label} count={rows.Length} offset={presenter.TranslatePoint(default, list).X:F2} viewport={scroll.ViewportWidth:F2} width={rows[0].ActualWidth:F2} overflow={maxOverflow:F2}");
        if (checkSizes)
        {
            double sizeRight = rows.Max(r =>
            {
                var mod = Assert.IsType<ModItemViewModel>(r.Content);
                var text = Visuals<TextBlock>(r).Single(t => t.IsVisible && t.Text == mod.SizeText);
                return text.TranslatePoint(new Point(text.ActualWidth, 0), list).X;
            });
            double over = sizeRight - scroll.ViewportWidth;
            WriteDisplayResult($"{label} rows={rows.Length} viewport={scroll.ViewportWidth:F2} sizeOverflow={over:F2} rowOverflow={maxOverflow:F2}");
            Assert.True(over <= 0, $"{label} size column exceeds viewport by {over:F2} DIP ({rows.Length} rows)");
            var header = Visuals<TextBlock>(Window.GetWindow(list)).Single(t => t.Name == "ModSizeHeader");
            if (header.IsVisible)
            {
                var right = header.TranslatePoint(new Point(header.ActualWidth, 0), list).X;
                WriteDisplayResult($"{label} headerRight={right:F2}, sizeRight={sizeRight:F2}");
                Assert.InRange(Math.Abs(right - sizeRight), 0, 1);
            }
        }
        Assert.True(maxOverflow <= 1, $"{label} row overflow {maxOverflow:F2} DIP");
    }

    // Opt in only from a separate, non-input desktop. Normal test runs never maximize on the user's desktop.
    private static bool PrivateDisplayHost => Environment.GetEnvironmentVariable("L4D2MODS_PRIVATE_DISPLAY_TEST") == "1";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisplayAudit_mod_size_column_survives_restore_and_live_font_change(bool fontChange)
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, data) = MainViewModel.CreateDemoViewModel();
            using var scope = data;
            var window = NewHiddenWindow(vm);
            if (PrivateDisplayHost) window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Width = fontChange ? 1536 : 1380;
            window.Height = fontChange ? 864 : 820;
            var originalFont = vm.FontScalePercent;
            try
            {
                vm.FontScaleService.Apply(100, persist: false);
                window.Show();
                await SelectPage(window, "Mods");
                var list = window.LibraryViewHost.ModListBox;
                AssertListRowEdges(list, "initial", true);
                if (fontChange)
                {
                    vm.FontScaleService.Apply(140, persist: false);
                }
                else
                {
                    if (PrivateDisplayHost) window.WindowState = WindowState.Maximized;
                    else { window.Width = 1706; window.Height = 1066; }
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    AssertListRowEdges(list, "wide", true);
                    if (PrivateDisplayHost) window.WindowState = WindowState.Normal;
                    else { window.Width = 1380; window.Height = 820; }
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                string name = fontChange ? "font-140" : "restored";
                if (!string.IsNullOrEmpty(DisplayEvidence))
                {
                    Directory.CreateDirectory(DisplayEvidence);
                    var frame = (FrameworkElement)window.Content;
                    var image = new RenderTargetBitmap((int)frame.ActualWidth, (int)frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    image.Render(frame);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(DisplayEvidence, $"{name}.png"));
                    png.Save(file);
                }
                AssertListRowEdges(list, name, true);
                await Task.Delay(350, TestContext.Current.CancellationToken);
                AssertListRowEdges(list, name + "-settled", true);
            }
            finally
            {
                vm.FontScaleService.Apply(originalFont, persist: false);
                window.Close();
            }
        });
    }

    [Fact]
    public void DisplayAudit_recycled_mod_rows_fit_after_48_display_and_font_changes()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, data) = MainViewModel.CreateDemoViewModel();
            using var scope = data;
            var window = NewHiddenWindow(vm);
            var frame = (FrameworkElement)window.Content;
            window.Content = null;
            window.Content = new Canvas { Children = { frame } };
            var originalFont = vm.FontScalePercent;
            var dpiService = new DpiService();
            try
            {
                window.Show();
                await SelectPage(window, "Mods");
                var list = window.LibraryViewHost.ModListBox;
                foreach (var font in new[] { 85, 100, 140 })
                {
                    vm.FontScaleService.Apply(font, persist: false);
                    // Reuse the same containers, repeatedly shrinking from a much wider viewport.
                    foreach (var (width, height) in new[] { (3840, 2160), (2560, 1600), (1920, 1080), (1280, 720) })
                    foreach (var percent in new[] { 100, 125, 150, 200 })
                    {
                        var dpi = percent / 100d;
                        window.ApplyDisplayScale(new PixelRect(0, 0, width, height), new DpiScale(dpi, dpi));
                        dpiService.ApplyScale(dpi, window.Resources);
                        var scale = dpi * frame.LayoutTransform.Value.M11;
                        frame.Width = width / scale;
                        frame.Height = height / scale;
                        vm.UpdateViewportSize(frame.Width, frame.Height);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        Assert.InRange(Math.Abs(frame.Width - frame.ActualWidth), 0, 1);
                        Assert.InRange(Math.Abs(frame.Height - frame.ActualHeight), 0, 1);
                        AssertListRowEdges(list, $"matrix-{width}x{height}-{percent}-{font}", true);
                    }
                }
            }
            finally
            {
                vm.FontScaleService.Apply(originalFont, persist: false);
                window.Close();
            }
        });
    }

    [Fact]
    public void DisplayAudit_shared_recycling_lists_follow_their_own_viewport()
    {
        WithCompactWindow(async (window, vm) =>
        {
            async Task Shrink(string label, Func<ListBox> getList)
            {
                window.Width = 1560;
                window.Height = 880;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var list = getList();
                var previousWidth = list.ActualWidth;
                Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
                Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(list));
                window.Width = 1100;
                window.Height = 760;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                // Fixed-width palettes can otherwise keep the same viewport across a normal window resize.
                if (list.ActualWidth >= previousWidth - 1)
                {
                    list.Width = previousWidth * 0.85;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
                Assert.True(list.ActualWidth < previousWidth);
                AssertListRowEdges(list, label);
            }

            await SelectPage(window, "Mods");
            Visuals<ToggleButton>(window).Single(b => b.Name == "ReviewQueue").IsChecked = true;
            await Shrink("queue", () => Visuals<ListBox>(window).Single(b => b.Name == "QueuedUpdates"));
            await SelectPage(window, "Conflicts");
            await Shrink("conflicts", () => Visuals<ListBox>(window.ConflictWorkspace).Single(b => b.IsVisible));
            await SelectPage(window, "Profiles");
            vm.ShareSubTab = "Export";
            await Shrink("export", () => Visuals<ListBox>(window.ShareWorkspace).Single(b => b.IsVisible));
            vm.ShareSubTab = "Import";
            for (int i = 0; i < 30; i++)
            {
                vm.ImportItems.Add(new ImportItemViewModel(new ImportItemPlan
                {
                    Key = $"demo-{i}", Title = $"Demo campaign resources {i}", Reason = "Demo",
                    Action = ImportAction.Reuse, Bytes = 7000000
                }, null, "all"));
            }
            vm.HasLoadedPack = true;
            vm.ResetImportFilterCommand.Execute(null);
            await Shrink("import", () => Visuals<ListBox>(window.ShareWorkspace).Single(b => b.Name == "ImportResults"));
            await SelectPage(window, "Home");
            vm.OpenNewProfileEditorCommand.Execute(null);
            await Shrink("picker", () => Visuals<ListBox>(window.ModalHostView).Single(b => b.IsVisible));
            Assert.True(vm.CloseTopModal());
            vm.OpenCommandPaletteCommand.Execute(null);
            await Shrink("palette", () => Visuals<ListBox>(window.ModalHostView).Single(b => b.Name == "PaletteResultsList"));
            Assert.True(vm.CloseTopModal());
        }, queue: true);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [Fact]
    public void DisplayAudit_intersection_of_body_alone_does_not_make_a_caption_reachable()
    {
        var lower = new PixelRect(0, 0, 2560, 1600);
        var upper = new PixelRect(-1920, -1080, 1920, 1080);
        var dpi = new DpiScale(1.5, 1.5);
        var spanning = new PixelRect(-720, -100, 1600, 1050);
        Assert.True(spanning.IntersectsWith(lower));
        Assert.False(WindowDisplayLayout.CanDragCaption(spanning, lower, dpi, 40));
        Assert.True(WindowDisplayLayout.CanDragCaption(spanning, upper, dpi, 40));
        Assert.False(WindowDisplayLayout.CanDragCaption(new PixelRect(-1520, 100, 1600, 1050), lower, dpi, 40));
        var recovered = WindowDisplayLayout.Fit(spanning, lower, dpi, 780, 520, center: false);
        Assert.True(lower.Contains(recovered));
        Assert.True(WindowDisplayLayout.CanDragCaption(recovered, lower, dpi, 40));
    }

    [Fact]
    public void DisplayAudit_snap_overscan_and_partial_edge_are_preserved()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, data) = MainViewModel.CreateDemoViewModel();
            using var scope = data;
            var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
            {
                ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                var hwnd = new WindowInteropHelper(window).EnsureHandle();
                if (PrivateDisplayHost) window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(MainWindow.TryMeasureWindow(hwnd, out _, out var work));
                var samples = new[]
                {
                    new PixelRect(work.Left - 7, work.Top, work.Width / 2 + 14, work.Height + 7),
                    new PixelRect(work.Right - 600, work.Top + 100, 1200, 800)
                };
                foreach (var sample in samples)
                {
                    Assert.True(SetWindowPos(hwnd, 0, sample.Left, sample.Top, sample.Width, sample.Height, 0x14));
                    Assert.True(MainWindow.TryMeasureWindow(hwnd, out var before, out _));
                    window.ReconcileDisplay(initial: false);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.True(MainWindow.TryMeasureWindow(hwnd, out var after, out _));
                    WriteDisplayResult($"edge {before} -> {after}");
                    Assert.Equal(before, after);
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void DisplayAudit_title_reaches_the_bottom_of_the_visible_caption()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, data) = MainViewModel.CreateDemoViewModel();
            using var scope = data;
            var window = NewHiddenWindow(vm);
            if (PrivateDisplayHost) window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            try
            {
                window.Show();
                if (PrivateDisplayHost) window.WindowState = WindowState.Maximized;
                else window.RootFrameBorder.Margin = new Thickness(6.67);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var title = window.TitleBarHost;
                double bottom = title.TranslatePoint(new Point(0, title.ActualHeight), window).Y;
                double height = WindowChrome.GetWindowChrome(window)!.CaptionHeight;
                WriteDisplayResult($"caption bottom={bottom:F2} draggable={height:F2} gap={bottom - height:F2}");
                Assert.InRange(Math.Abs(bottom - height), 0, 1);
            }
            finally { window.Close(); }
        });
    }
}
