using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>Normally a small end-to-end check. Set L4D2MODS_BENCHMARK_CSV to opt in to the 30-run matrix.</summary>
public sealed class LibraryPerformanceScenarios
{
    private sealed class IsolatedScanner(string db) : ILibraryScanCoordinator
    {
        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
            => new LibraryScanCoordinator().ScanAsync(request with { DatabasePath = db }, cancellationToken);
    }

    [Fact]
    public void Library_navigation_filter_scroll_and_warm_scan()
    {
        var csv = Environment.GetEnvironmentVariable("L4D2MODS_BENCHMARK_CSV");
        var full = !string.IsNullOrWhiteSpace(csv);
        if (full)
        {
            if (!csv!.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("A new CSV file is required.");
            using var header = new StreamWriter(new FileStream(csv, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            header.WriteLine("mods,run,load_ms,filter_ms,scroll_ms,warm_ms,index_ms,warm_index_ms,warm_ui_ms,warm_vpk_opens,working_mb,peak_process_mb");
        }

        foreach (var count in full ? new[] { 100, 500, 2000 } : new[] { 30 })
        {
            var root = Directory.CreateTempSubdirectory("l4d2-synthetic-");
            var windows = new List<WeakReference>();
            var models = new List<WeakReference>();
            try
            {
                var game = new GameInstallation
                {
                    SteamLibraryRoot = root.FullName, InstallRoot = root.FullName,
                    InstallDirectoryName = "Synthetic", IsUsable = true,
                    GameDataRoot = Path.Combine(root.FullName, "left4dead2"),
                };
                CreateLibrary(game, count);
                for (int run = 1; run <= (full ? 10 : 1); run++)
                {
                    TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                    var database = Path.Combine(root.FullName, $"scan-{run}.db");
                    StaTestRunner.Run(() =>
                    {
                        var task = RunAsync(game, database, count, run, csv, windows, models);
                        var frame = new DispatcherFrame();
                        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                        Dispatcher.PushFrame(frame);
                        task.GetAwaiter().GetResult();
                    });
                }
                if (full)
                {
                    // Outside timed work, distinguish a high allocation rate from retained windows.
                    for (int pass = 0; pass < 3; pass++)
                    {
                        StaTestRunner.Run(() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle));
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                    }
                    File.AppendAllText(csv! + ".lifetime.txt",
                        $"mods={count} windows={windows.Count(w => w.IsAlive)} models={models.Count(m => m.IsAlive)} managed={GC.GetTotalMemory(true)}\n");
                }
            }
            finally { root.Delete(true); }
        }
    }

    private static void CreateLibrary(GameInstallation game, int count)
    {
        Directory.CreateDirectory(game.WorkshopAddonsRoot);
        var text = new StringBuilder("\"AddonList\"\r\n{\r\n");
        for (var i = 1; i <= count; i++)
        {
            string name = $"modelpack{i:D5}.vpk";
            var entries = new Dictionary<string, byte[]>();
            for (int j = 0; j < 8; j++)
                entries.Add($"materials/models/synthetic/{i:D5}/m{j}.vtf", Encoding.UTF8.GetBytes($"texture {j}"));
            if (i % 6 == 0) entries.Add($"scripts/demo{i}.txt", "demo"u8.ToArray());
            if (i % 25 == 0) entries.Add($"sound/overlap{i/100}.wav", Encoding.UTF8.GetBytes("sound " + i));
            VpkPatchWriter.WriteVpk1(Path.Combine(game.AddonsRoot, name), entries);
            text.AppendLine($"\"{name}\" \"{(i % 7 == 0 ? 0 : 1)}\"");
        }
        File.WriteAllText(game.AddonListPath, text.AppendLine("}").ToString());
    }

    private static T? Find<T>(DependencyObject parent, string? name = null) where T : FrameworkElement
    {
        if (parent is T item && (name is null || item.Name == name)) return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Find<T>(VisualTreeHelper.GetChild(parent, i), name) is { } result) return result;
        return null;
    }

    private static async Task RunAsync(GameInstallation game, string db, int count, int run, string? csv, List<WeakReference> windows, List<WeakReference> models)
    {
        var vm = new MainViewModel(null, detectGame: _ => new GameDetectionResult
        {
            Preferred = game, Candidates = [game], Account = AccountScope.Unknown("fixture"),
            Diagnostics = [], GameRunState = GameRunState.NotRunning,
        }, searchDebounceDelay: TimeSpan.Zero, scanCoordinator: new IsolatedScanner(db),
            workDirectory: Path.Combine(game.InstallRoot, "app"),
            fetchWorkshopMetadata: (_, _) => throw new InvalidOperationException("Unexpected network lookup"));
        vm.ActiveSection = "Mods";
        var window = new MainWindow(vm, false, false)
        {
            Width = 1366, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        windows.Add(new WeakReference(window));
        models.Add(new WeakReference(vm));
        try
        {
            var sw = Stopwatch.StartNew();
            window.Show();
            await vm.LoadAndIndexAsync(game.InstallRoot);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var load = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(count, vm.FilteredMods.Count);
            var first = vm.LatestScanTelemetry!;
            var list = Find<ListBox>(window, "ModListBox")!;
            sw.Restart();
            vm.SearchText = "modelpack00001";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var filter = sw.Elapsed.TotalMilliseconds;
            Assert.Single(vm.FilteredMods);
            vm.SearchText = "";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroller = Find<ScrollViewer>(list)!;
            Assert.True(scroller.ScrollableHeight > 0);
            sw.Restart();
            scroller.ScrollToVerticalOffset(scroller.ScrollableHeight * .68);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = sw.Elapsed.TotalMilliseconds;
            Assert.True(scroller.VerticalOffset > 0);
            sw.Restart();
            await vm.RefreshAllAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var warm = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(count, vm.FilteredMods.Count);
            var last = vm.LatestScanTelemetry!;
            Assert.Equal(count, last.IndexReused);
            using var proc = Process.GetCurrentProcess();
            if (!string.IsNullOrWhiteSpace(csv))
                File.AppendAllText(csv, string.Create(CultureInfo.InvariantCulture,
                    $"{count},{run},{load:F2},{filter:F2},{scroll:F2},{warm:F2},{first.IndexMs:F2},{last.IndexMs:F2},{last.UiCommitMs:F2},{last.PhysicalVpkOpens},{proc.WorkingSet64/1048576d:F2},{proc.PeakWorkingSet64/1048576d:F2}\n"));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Measure queued wheel input until the dispatcher is idle. This includes layout
    /// and UI work, not GPU presentation, and never moves the user's pointer.
    /// </summary>
    [Fact]
    public void Continuous_wheel_scroll_recycles_rows_and_keeps_the_draft()
    {
        var path = System.Environment.GetEnvironmentVariable("L4D2MODS_SCROLL_CSV");
        var detailed = !string.IsNullOrWhiteSpace(path);
        using var output = detailed ? new StreamWriter(new FileStream(path!, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) : null;
        output?.WriteLine("mods,run,step,direction,idle_ms,ui_allocated_kib,realized,offset");
        foreach (var count in detailed ? new[] { 100, 500, 2000 } : new[] { 100 })
        {
            for (var run = 1; run <= (detailed ? 3 : 1); run++)
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                StaTestRunner.Run(() =>
                {
                    var task = MeasureScrollAsync(count, run, output);
                    var frame = new DispatcherFrame();
                    _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                    task.GetAwaiter().GetResult();
                });
                output?.Flush();
            }
        }
    }

    private static async Task MeasureScrollAsync(int count, int run, StreamWriter? output)
    {
        var (vm, scope) = MainViewModel.CreateDemoViewModel(count);
        using var data = scope;
        vm.ActiveSection = "Mods";
        var window = new MainWindow(vm, false, false)
        {
            Width = 1366, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var selected = vm.SelectedMod;
            var pending = vm.PendingChangeCount;
            var list = Find<ListBox>(window, "ModListBox")!;
            var scroller = Find<ScrollViewer>(list)!;
            var panel = Find<VirtualizingStackPanel>(list)!;
            Assert.Equal(count, list.Items.Count);
            Assert.True(scroller.ScrollableHeight > 0);
            Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
            Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(list));
            scroller.ScrollToVerticalOffset(scroller.ScrollableHeight * .35);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var steps = output is null ? 6 : 36;
            var moved = 0;
            for (var i = 0; i < steps * 2; i++)
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                var prior = scroller.VerticalOffset;
                var delta = i < steps ? -120 : 120;
                var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, System.Environment.TickCount, delta)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = scroller,
                };
                var before = GC.GetAllocatedBytesForCurrentThread();
                var tick = Stopwatch.GetTimestamp();
                scroller.RaiseEvent(args);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var elapsed = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var realized = VisualTreeHelper.GetChildrenCount(panel);
                Assert.InRange(realized, 1, count - 1);
                if (Math.Abs(prior - scroller.VerticalOffset) > 0.5) moved++;
                output?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{count},{run},{i+1},{delta},{elapsed:F3},{allocated/1024d:F1},{realized},{scroller.VerticalOffset:F2}"));
            }
            Assert.True(moved >= 2, "Wheel events must move the list in both directions.");
            Assert.Same(selected, vm.SelectedMod);
            Assert.Equal(pending, vm.PendingChangeCount);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void Start_and_long_jumps_preserve_selection_and_limit_realized_rows()
    {
        var target = System.Environment.GetEnvironmentVariable("L4D2MODS_JUMP_CSV");
        var measured = !string.IsNullOrWhiteSpace(target);
        if (measured && !target!.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Set L4D2MODS_JUMP_CSV to a new CSV path.");
        using var output = measured ? new StreamWriter(new FileStream(target!, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) : null;
        output?.WriteLine("run,phase,step,ms,allocated_kib,realized");
        for (var run = 1; run <= (measured ? 3 : 1); run++)
        {
            StaTestRunner.Run(() =>
            {
                var task = MeasureJumpsAsync(output, run);
                var frame = new DispatcherFrame();
                _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
                task.GetAwaiter().GetResult();
            });
            output?.Flush();
        }
    }

    private static async Task MeasureJumpsAsync(StreamWriter? output, int run)
    {
        var (vm, scope) = MainViewModel.CreateDemoViewModel(output is null ? 200 : 2000);
        using var data = scope;
        vm.ActiveSection = "Home";
        var selected = vm.SelectedMod;
        var draft = vm.PendingChangeCount;
        var start = Stopwatch.GetTimestamp();
        var allocation = GC.GetAllocatedBytesForCurrentThread();
        var window = new MainWindow(vm, false, false)
        {
            Width = 1366, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        void Record(string phase, int index, int rows)
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
            output?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{run},{phase},{index},{elapsed:F3},{bytes/1024d:F1},{rows}"));
        }
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Record("home", 0, 0);
            start = Stopwatch.GetTimestamp();
            allocation = GC.GetAllocatedBytesForCurrentThread();
            vm.ActiveSection = "Mods";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var list = Find<ListBox>(window, "ModListBox")!;
            var scroll = Find<ScrollViewer>(list)!;
            var panel = Find<VirtualizingStackPanel>(list)!;
            Record("library", 0, VisualTreeHelper.GetChildrenCount(panel));
            Assert.True(scroll.ScrollableHeight > 0);
            var steps = output is null ? 4 : 18;
            for (var i = 1; i <= steps * 2; i++)
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                var ratio = (i <= steps ? i : steps * 2 - i) / (double)steps;
                var prior = scroll.VerticalOffset;
                start = Stopwatch.GetTimestamp();
                allocation = GC.GetAllocatedBytesForCurrentThread();
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * ratio);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var realized = VisualTreeHelper.GetChildrenCount(panel);
                Record("jump", i, realized);
                Assert.InRange(realized, 1, 70);
                Assert.True(Math.Abs(scroll.VerticalOffset - prior) > 1);
                Assert.Contains(Enumerable.Range(0, realized), index =>
                    VisualTreeHelper.GetChild(panel, index) is ListBoxItem row &&
                    row.DataContext is ModItemViewModel item && ReferenceEquals(item, row.Content) &&
                    row.ActualHeight > 0 && row.TranslatePoint(new Point(), list).Y >= 0 &&
                    row.TranslatePoint(new Point(), list).Y < list.ActualHeight);
            }
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Same(selected, vm.SelectedMod);
            Assert.Equal(draft, vm.PendingChangeCount);
        }
        finally { window.Close(); }
    }
}
