using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public async Task Single_source_check_never_polls_second_repo_and_blocks_download_when_install_dir_read_only()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-single-feed-");
        try
        {
            var checks = 0;
            var downloads = 0;
            var release = new ReleaseInfo("9.5.1", "Fix startup", DateTimeOffset.UtcNow,
                new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/tag/v9.5.1"),
                new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/download/v9.5.1/package.zip"),
                4096, null);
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
    public void Single_panel_compact_layout_in_both_languages_including_read_only_install() =>
        WithDraftLibrary(async (env, _) =>
        {
            var release = new ReleaseInfo("3.6.1", "Improve stability.", DateTimeOffset.UtcNow,
                new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/tag/v3.6.1"),
                new Uri($"https://github.com/LOUISKADE/l4d2modmanager/releases/download/v3.6.1/{UpdateTarget.Current.FileName("3.6.1")}"),
                4096, null);
            var ops = new UpdateOperations(
                (_, _) => Task.FromResult<ReleaseInfo?>(release),
                (_, _, _, _) => throw new InvalidOperationException(),
                (_, _, _) => Task.CompletedTask,
                () => DateTimeOffset.UtcNow);
            var updates = new AppUpdatesViewModel(env.RootDir, new RecordingShellService(), () => true,
                (_, _) => Task.CompletedTask, ops,
                () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"),
                canInstallInPlace: () => false);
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
                    Assert.False(Visuals<Button>(panel).Single(b => AutomationProperties.GetAutomationId(b) == "UpdateDownload").IsVisible);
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

    [Fact]
    public void UpdateBoot_allows_window_close_even_when_busy_so_timeout_rollback_can_finish() =>
        WithDraftLibrary((env, _) =>
        {
            var app = Application.Current as App;
            Assert.NotNull(app);
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            window.Show();
            vm.IsBusy = true;

            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            Assert.False(closed);

            app.StartupState.PendingUpdateSignal = @"Local\Safehouse.Update.TestOnly";
            try
            {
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
}
