using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static ReleaseInfo MakeRelease(string version = "9.5.1", string notes = "Fix startup", long size = 4096) =>
        new(version, notes, DateTimeOffset.UtcNow,
            new Uri($"https://github.com/LOUISKADE/l4d2modmanager/releases/tag/v{version}"),
            new Uri($"https://github.com/LOUISKADE/l4d2modmanager/releases/download/v{version}/{UpdateTarget.Current.FileName(version)}"),
            size, null);

    private static DownloadedPackage WriteDummyZip(string directory, string version = "9.5.1", long? exactSize = 4096)
    {
        var downloadFolder = Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(downloadFolder);
        var path = Path.Combine(downloadFolder, UpdateTarget.Current.FileName(version));
        using (var fs = File.Create(path))
        {
            var payload = exactSize is { } s ? new byte[s] : "dummy-update-bytes"u8.ToArray();
            fs.Write(payload);
        }
        var sha = UpdateSwap.Digest(path);
        return new DownloadedPackage(path, Sha256: sha);
    }

    [Fact]
    public async Task Single_source_check_never_polls_second_repo_and_blocks_download_when_install_dir_read_only()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-single-feed-");
        try
        {
            var checks = 0;
            var downloads = 0;
            var release = MakeRelease();
            var ops = new UpdateOperations(
                (_, _) => { checks++; return Task.FromResult<ReleaseInfo?>(release); },
                (_, _, _, _) => { downloads++; throw new InvalidOperationException("Must not download"); },
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => false);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.Equal(1, checks);
                Assert.Single(vm.Components);
                Assert.True(vm.HasRelease);
                Assert.False(vm.CanInstallInPlace);
                Assert.False(vm.CanDownload);
                Assert.False(vm.CanRestart);
                Assert.Contains("管理员权限", vm.Status);
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.Equal(0, downloads);
                Assert.Contains("v1.0.0", vm.LauncherStatus);
                Assert.DoesNotContain("自动同步", vm.LauncherStatus);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Update_preferences_preserve_edition_isolation_and_read_prior_dual_json()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-prefs-compat-");
        try
        {
            var other = UpdateTarget.Current.IsCompatibility ? "win-x64" : "win-x64-compat";
            var prefsFile = Path.Combine(root.FullName, "app-updates.json");
            File.WriteAllText(prefsFile, JsonSerializer.Serialize(new
            {
                Automatic = true,
                DesktopId = other,
                Skipped = "8.0.0",
                Launcher = new { Skipped = "1.0.1", Reminded = "1.0.1" },
            }));
            var release = new ReleaseInfo("9.0.0", "", DateTimeOffset.UtcNow,
                new Uri(UpdateTarget.Current.LatestPage), null, 0, null);
            var ops = new UpdateOperations((_, _) => Task.FromResult<ReleaseInfo?>(release),
                (_, _, _, _) => throw new InvalidOperationException(),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => true);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                vm.SkipCommand.Execute(vm.Desktop);
                var saved = JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(prefsFile))!;
                Assert.Equal(other, saved.DesktopId);
                Assert.Equal("8.0.0", saved.Skipped);
                Assert.Equal("9.0.0", saved.Alternate!.Skipped);
                Assert.Equal("1.0.1", saved.Launcher!.Skipped);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_preferences_without_desktop_id_inherit_skip_and_enforce_exact_four_hour_cooldown()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-prefs-legacy-");
        try
        {
            var now = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
            var prefsFile = Path.Combine(root.FullName, "app-updates.json");
            File.WriteAllText(prefsFile, JsonSerializer.Serialize(new
            {
                Automatic = true,
                Attempt = now,
                Skipped = "9.5.1",
            }));
            var calls = 0;
            var release = MakeRelease("9.5.1");
            var ops = new UpdateOperations(
                (_, _) => { calls++; return Task.FromResult<ReleaseInfo?>(release); },
                (_, _, _, _) => throw new InvalidOperationException(),
                (_, _, _) => Task.CompletedTask,
                () => now);
            var w1 = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"), () => true);
            var w2 = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"), () => true);
            try
            {
                // 3h59m59s -> still within cooldown, no automatic check.
                now = now.AddHours(4).AddSeconds(-1);
                await w1.TickAsync();
                Assert.Equal(0, calls);

                // Exactly 4h00m00s -> first window reserves check; second window sees reservation and skips.
                now = now.AddSeconds(1);
                await Task.WhenAll(w1.TickAsync(), w2.TickAsync());
                Assert.Equal(1, calls);
                Assert.True(w1.Desktop.Skipped);
                Assert.False(w1.Desktop.Notified);
            }
            finally { w1.Shutdown(); w2.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Download_temp_directory_failure_ends_operation_cleanly_F6()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-f6-");
        try
        {
            var ended = 0;
            var ops = new UpdateOperations(
                (_, _) => Task.FromResult<ReleaseInfo?>(MakeRelease()),
                (_, _, _, _) => throw new InvalidOperationException("Must not download"),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => true,
                createTempDirectory: () => throw new IOException("TEMP unavailable"));
            vm.OperationEnded += () => ended++;
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.True(vm.CanDownload);
                ended = 0;
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.False(vm.IsWorking);
                Assert.False(vm.IsTransferring);
                Assert.True(vm.CanCheck);
                Assert.Equal(1, ended);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_recheck_revokes_restart_until_matching_offer_returns_and_invalid_stays_blocked_F7()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-f7-");
        try
        {
            var release = MakeRelease("9.5.1");
            Func<Task<ReleaseInfo?>> checkBehavior = () => Task.FromResult<ReleaseInfo?>(release);
            var handoffs = 0;
            var ops = new UpdateOperations(
                (_, _) => checkBehavior(),
                (_, dir, _, _) => Task.FromResult(WriteDummyZip(dir)),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => { handoffs++; return Task.CompletedTask; }, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => true);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.True(vm.Desktop.IsVerified);
                Assert.True(vm.CanRestart);

                // Timeout -> Offline: archive preserved, restart revoked, failure status shown.
                checkBehavior = () => Task.FromException<ReleaseInfo?>(new TimeoutException());
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.True(vm.Desktop.IsVerified);
                Assert.False(vm.CanRestart);
                Assert.DoesNotContain("签名已验证", vm.Status);
                await vm.RestartCommand.ExecuteAsync(null);
                Assert.Equal(0, handoffs);

                // 429 -> Limited: still blocked.
                checkBehavior = () => Task.FromException<ReleaseInfo?>(new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests));
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.True(vm.Desktop.IsVerified);
                Assert.False(vm.CanRestart);
                Assert.Contains("限速", vm.Status);

                // Matching release returns -> CanRestart restored without re-download.
                checkBehavior = () => Task.FromResult<ReleaseInfo?>(release);
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.True(vm.Desktop.IsVerified);
                Assert.True(vm.CanRestart);

                // Invalid metadata followed by timeout -> remains blocked.
                checkBehavior = () => Task.FromException<ReleaseInfo?>(new InvalidOperationException("bad payload"));
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.False(vm.CanRestart);
                checkBehavior = () => Task.FromException<ReleaseInfo?>(new TimeoutException());
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.False(vm.CanRestart);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Live_writability_recheck_blocks_download_and_restart_after_permissions_change_F10()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-f10-");
        try
        {
            var writable = true;
            var downloads = 0;
            var handoffs = 0;
            var ops = new UpdateOperations(
                (_, _) => Task.FromResult<ReleaseInfo?>(MakeRelease()),
                (_, dir, _, _) => { downloads++; return Task.FromResult(WriteDummyZip(dir)); },
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => { handoffs++; return Task.CompletedTask; }, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => writable);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                Assert.True(vm.CanDownload);

                writable = false;
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.Equal(0, downloads);
                Assert.False(vm.CanInstallInPlace);

                writable = true;
                await vm.CheckCommand.ExecuteAsync(null);
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.Equal(1, downloads);
                Assert.True(vm.CanRestart);

                writable = false;
                await vm.RestartCommand.ExecuteAsync(null);
                Assert.Equal(0, handoffs);
                Assert.False(vm.CanInstallInPlace);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    public async Task Closing_or_canceling_after_final_write_cleans_owned_file(string action)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-final-write-");
        string? written = null;
        try
        {
            AppUpdatesViewModel? vm = null;
            var ops = new UpdateOperations(
                (_, _) => Task.FromResult<ReleaseInfo?>(MakeRelease()),
                (_, dir, _, _) =>
                {
                    var pkg = WriteDummyZip(dir);
                    written = pkg.Path;
                    if (action == "close") vm!.Shutdown();
                    else vm!.CancelCommand.Execute(null);
                    return Task.FromResult(pkg);
                },
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"), () => true);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                await vm.DownloadCommand.ExecuteAsync(null);
                Assert.NotNull(written);
                Assert.False(File.Exists(written));
                Assert.False(vm.Desktop.IsVerified);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Identical_bytes_replaced_archive_with_new_file_id_blocks_restart()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-file-id-");
        try
        {
            var handoffs = 0;
            var ops = new UpdateOperations(
                (_, _) => Task.FromResult<ReleaseInfo?>(MakeRelease()),
                (_, dir, _, _) => Task.FromResult(WriteDummyZip(dir)),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => { handoffs++; return Task.CompletedTask; }, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"), () => true);
            try
            {
                await vm.CheckCommand.ExecuteAsync(null);
                await vm.DownloadCommand.ExecuteAsync(null);
                var archivePath = vm.Desktop.Archive!.FilePath;
                var tempCopy = archivePath + ".clone";
                File.Copy(archivePath, tempCopy);
                File.Delete(archivePath);
                File.Move(tempCopy, archivePath);

                await vm.RestartCommand.ExecuteAsync(null);
                Assert.Equal(0, handoffs);
                Assert.False(vm.CanRestart);
                Assert.False(vm.Desktop.IsVerified);
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Platform_unreadable_preferences_require_explicit_reset_and_preserve_originals()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-bad-settings-");
        try
        {
            var prefs = Path.Combine(root.FullName, "app-updates.json");
            File.WriteAllText(prefs, "{broken");
            File.WriteAllText(prefs + ".bak", "{other-broken");
            var checks = 0;
            var ops = new UpdateOperations((_, _) => { checks++; return Task.FromResult<ReleaseInfo?>(null); },
                (_, _, _, _) => throw new InvalidOperationException(), (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var vm = new AppUpdatesViewModel(root.FullName, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops, canInstallInPlace: () => true);
            try
            {
                Assert.False(vm.IsAutomatic);
                Assert.True(vm.HasNote);
                await vm.TickAsync();
                Assert.Equal(0, checks);
                Assert.Equal("{broken", File.ReadAllText(prefs));
                Assert.Empty(Directory.GetFiles(root.FullName, "*.unreadable-*"));
                vm.IsAutomatic = true;
                Assert.True(vm.IsAutomatic);
                Assert.False(vm.HasNote);
                Assert.True(JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(prefs))!.Automatic);
                Assert.Equal("{broken", File.ReadAllText(Assert.Single(Directory.GetFiles(root.FullName, "*.unreadable-*"))));
                Assert.Equal("{other-broken", File.ReadAllText(prefs + ".bak"));
            }
            finally { vm.Shutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Corrupt_primary_preferences_never_overwrite_valid_backup_F11()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-f11-");
        try
        {
            var prefsFile = Path.Combine(root.FullName, "app-updates.json");
            var bakFile = prefsFile + ".bak";
            var goodJson = JsonSerializer.Serialize(new UpdatePreferences(Automatic: false));
            File.WriteAllText(bakFile, goodJson);
            File.WriteAllText(prefsFile, "{corrupt-json");

            AppDataPaths.AtomicWriteWithBackup(
                prefsFile,
                JsonSerializer.Serialize(new UpdatePreferences(Automatic: true)),
                maxRollingBackups: 1,
                validateExisting: s => JsonSerializer.Deserialize<UpdatePreferences>(s) is not null);

            Assert.Equal(goodJson, File.ReadAllText(bakFile));

            // Also verify failing overwrite (read-only corrupt primary) preserves valid .bak and recovers Automatic=false.
            File.WriteAllText(prefsFile, "{still-corrupt");
            File.SetAttributes(prefsFile, FileAttributes.ReadOnly);
            try
            {
                Assert.ThrowsAny<Exception>(() => AppDataPaths.AtomicWriteWithBackup(
                    prefsFile,
                    JsonSerializer.Serialize(new UpdatePreferences(Automatic: true)),
                    maxRollingBackups: 1,
                    validateExisting: s => JsonSerializer.Deserialize<UpdatePreferences>(s) is not null));
            }
            finally
            {
                File.SetAttributes(prefsFile, FileAttributes.Normal);
            }

            Assert.Equal(goodJson, File.ReadAllText(bakFile));
            var recovered = AppDataPaths.LoadJsonWithBackupFallback(prefsFile, s => JsonSerializer.Deserialize<UpdatePreferences>(s));
            Assert.NotNull(recovered.Value);
            Assert.False(recovered.Value!.Automatic);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void UpdateBoot_live_signal_allows_startup_busy_close_and_absent_signal_blocks_F5() =>
        WithDraftLibrary((env, _) =>
        {
            var app = Application.Current as App;
            Assert.NotNull(app);
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            window.Show();
            vm.IsBusy = true;

            var signalName = @"Local\Safehouse.Update.Test." + Guid.NewGuid().ToString("N");
            var closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                // Absent signal: must clear pending and block close while busy.
                app.StartupState.PendingUpdateSignal = signalName;
                window.Close();
                Assert.False(closed);
                Assert.Null(app.StartupState.PendingUpdateSignal);

                // Live unsignaled event during startup (InitialLoadSucceeded == null): allows close.
                using var liveEvent = new EventWaitHandle(false, EventResetMode.ManualReset, signalName);
                app.StartupState.PendingUpdateSignal = signalName;
                Assert.False(app.StartupState.IsPendingUpdateHelperAlive());
                Assert.Null(app.StartupState.PendingUpdateSignal);
                app.StartupState.BeginUpdateWait(signalName, Environment.ProcessId);
                window.Close();
                Assert.True(closed);
            }
            finally
            {
                app.StartupState.PendingUpdateSignal = null;
                vm.IsBusy = false;
            }
            return Task.CompletedTask;
        });

    [Fact]
    public void Platform_live_helper_keeps_busy_startup_close_enabled_through_timeout_and_grace() =>
        WithDraftLibrary((env, _) =>
        {
            var app = Assert.IsType<App>(Application.Current);
            var previous = app.MainWindow;
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            var id = Guid.NewGuid().ToString("N");
            var signal = @"Local\Safehouse.Update." + id + ".health";
            using var live = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
            Action? tick = null;
            var closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                app.MainWindow = window;
                window.Show();
                vm.IsBusy = true;
                AppUpdateInstaller.ObserveStart(
                    [AppUpdateInstaller.BootCommand, id, new string('A', 64), Environment.ProcessId.ToString()],
                    app, callback => tick = callback);
                Assert.NotNull(tick);
                for (var second = 1; second <= 315; second++) tick();
                Assert.Equal(signal, app.StartupState.PendingUpdateSignal);
                Assert.False(AppUpdateInstaller.WaitForConfirmation(
                    _ => closed, () => false, window.Close, TimeSpan.Zero));
                Assert.True(closed);
                live.Set();
                tick();
                Assert.Null(app.StartupState.PendingUpdateSignal);
            }
            finally
            {
                app.StartupState.PendingUpdateSignal = null;
                app.MainWindow = previous;
                vm.IsBusy = false;
                if (!closed) window.Close();
            }
            return Task.CompletedTask;
        });

    [Fact]
    public void ObserveStart_clears_pending_signal_when_helper_event_is_absent_F5() =>
        WithDraftLibrary(async (env, _) =>
        {
            var app = Application.Current as App;
            Assert.NotNull(app);
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            window.Show();
            const System.Reflection.BindingFlags AnyInstance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            typeof(MainWindow).GetProperty(nameof(MainWindow.InitialLoadSucceeded), AnyInstance)!.SetValue(window, true);
            typeof(App.WindowStartup).GetProperty(nameof(App.WindowStartup.FirstFrameObserved), AnyInstance)!.SetValue(app.StartupState, true);
            var missingId = Guid.NewGuid().ToString("N");
            var fakeHash = new string('A', 64);
            var previousMain = app.MainWindow;
            app.MainWindow = window;
            try
            {
                AppUpdateInstaller.ObserveStart(
                    [AppUpdateInstaller.BootCommand, missingId, fakeHash, Environment.ProcessId.ToString()], app);
                Assert.NotNull(app.StartupState.PendingUpdateSignal);

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (app.StartupState.PendingUpdateSignal is not null && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(150);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }

                Assert.Null(app.StartupState.PendingUpdateSignal);
                vm.IsBusy = true;
                var closed = false;
                window.Closed += (_, _) => closed = true;
                window.Close();
                Assert.False(closed);
            }
            finally
            {
                app.StartupState.PendingUpdateSignal = null;
                app.MainWindow = previousMain;
                vm.IsBusy = false;
                window.Close();
            }
        });

    [Fact]
    public void WaitForConfirmation_accepts_late_health_during_close_grace_window_F5()
    {
        var closeRequested = false;
        var healthy = false;
        var polls = 0;
        var result = AppUpdateInstaller.WaitForConfirmation(
            waitForExit: _ => false,
            healthy: () =>
            {
                if (closeRequested && ++polls >= 2) healthy = true;
                return healthy;
            },
            requestClose: () => closeRequested = true,
            timeout: TimeSpan.FromMilliseconds(50));
        Assert.True(result);
        Assert.True(closeRequested);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("available")]
    [InlineData("offline")]
    [InlineData("readonly")]
    [InlineData("missing-launcher")]
    public void Single_panel_compact_layout_in_both_languages_multi_state(string scenario) =>
        WithDraftLibrary(async (env, _) =>
        {
            var release = MakeRelease("3.6.1", "Improve stability.");
            var ops = new UpdateOperations(
                (_, _) => scenario == "offline"
                    ? Task.FromException<ReleaseInfo?>(new TimeoutException())
                    : Task.FromResult<ReleaseInfo?>(scenario == "current" ? null : release),
                (_, _, _, _) => throw new InvalidOperationException(),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var launcher = scenario == "missing-launcher"
                ? (AppUpdateInstaller.LauncherPresence.Missing, (string?)null)
                : (AppUpdateInstaller.LauncherPresence.Present, "1.0.0");
            var updates = new AppUpdatesViewModel(env.RootDir, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops, () => launcher,
                canInstallInPlace: () => scenario != "readonly");
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            var scale = vm.FontScalePercent;
            try
            {
                window.Width = 780;
                window.Height = 520;
                vm.FontScaleService.Apply(140, false);
                window.Show();
                await SelectPage(window, "Diagnostics");
                var panel = window.SettingsWorkspace.UpdateSection;
                panel.DataContext = updates;
                window.SettingsWorkspace.GoToUpdates();
                await updates.CheckCommand.ExecuteAsync(null);
                foreach (var language in new[] { "zh-CN", "en-US" })
                {
                    await Language(vm, language);
                    updates.Refresh();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    panel.UpdateLayout();
                    var texts = Visuals<TextBlock>(panel).Where(t => t.IsVisible).ToArray();
                    Assert.Contains(texts, t => t.Text == updates.Status && AutomationProperties.GetAutomationId(t) == "UpdateStatus");
                    Assert.Contains(texts, t => t.Text == updates.LauncherStatus && AutomationProperties.GetAutomationId(t) == "UpdateLauncherStatus");
                    var downloadBtn = Visuals<Button>(panel).Single(b => AutomationProperties.GetAutomationId(b) == "UpdateDownload");
                    Assert.Equal(updates.CanDownload, downloadBtn.IsVisible && downloadBtn.IsEnabled);
                    if (updates.HasRelease)
                        Assert.Contains(texts, t => t.Text == updates.Notes);
                    foreach (var child in Visuals<FrameworkElement>(panel).Where(e => e.IsVisible && e is Button or TextBlock))
                    {
                        var left = child.TranslatePoint(default, panel).X;
                        Assert.InRange(left, -1, panel.ActualWidth + 1);
                        Assert.InRange(left + child.ActualWidth, -1, panel.ActualWidth + 1);
                    }
                }
            }
            finally
            {
                updates.Shutdown();
                vm.FontScaleService.Apply(scale, false);
                window.Close();
            }
        });
}
