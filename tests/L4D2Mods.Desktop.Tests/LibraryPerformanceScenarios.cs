using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
}
