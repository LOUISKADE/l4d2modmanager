using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    // Both feeds, downloads and verifier are local fixtures. The real view model owns cleanup.
    private sealed class PanelSource(UpdateTarget target, string version, string notes, long size = 4096)
    {
        internal bool Available, Offline, FailDownload;
        internal int Downloads;

        internal UpdateOperations Operations() => new(
            (_, _) =>
            {
                if (Offline) throw new HttpRequestException("offline");
                var root = new Uri(target.LatestPage);
                var release = new ReleaseInfo(version, notes, DateTimeOffset.UtcNow,
                    new Uri(root, "tag/v" + version), new Uri(root, $"download/v{version}/{target.FileName(version)}"),
                    size, null);
                return Task.FromResult<ReleaseInfo?>(Available ? release : null);
            },
            (_, directory, _, _) =>
            {
                Downloads++;
                if (FailDownload) throw new IOException("offline fixture");
                var folder = Directory.CreateDirectory(Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N")));
                var path = Path.Combine(folder.FullName, target.FileName(version));
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                output.SetLength(size);
                return Task.FromResult(new DownloadedPackage(path));
            },
            (_, _, _) => Task.CompletedTask, () => DateTimeOffset.UtcNow);
    }

    private static AppUpdatesViewModel PanelSession(string directory, PanelSource desktop, PanelSource launcher) =>
        new(directory, new RecordingShellService(), () => true, (_, _) => Task.CompletedTask,
            desktop.Operations(), launcher.Operations(), () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"));

    [Theory]
    [InlineData("current")]
    [InlineData("desktop")]
    [InlineData("launcher")]
    [InlineData("both")]
    [InlineData("desktop-offline")]
    [InlineData("launcher-offline")]
    [InlineData("partial")]
    public void DualPanel_compact_choices_status_and_notes_in_both_languages(string scenario) =>
        WithDraftLibrary(async (env, _) =>
        {
            const string desktopNote = "Improve draft recovery.";
            const string launcherNote = "Clarify startup diagnostics.";
            var desktop = new PanelSource(UpdateTarget.Current, "3.6.1", desktopNote)
            {
                Available = scenario is "desktop" or "both" or "launcher-offline" or "partial",
                Offline = scenario == "desktop-offline",
            };
            var launcher = new PanelSource(UpdateTarget.Launcher, "1.0.1", launcherNote)
            {
                Available = scenario is "launcher" or "both" or "desktop-offline" or "partial",
                Offline = scenario == "launcher-offline",
                FailDownload = scenario == "partial",
            };
            var updates = PanelSession(env.RootDir, desktop, launcher);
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
                Assert.Equal(desktop.Available, updates.Desktop.IsSelected);
                Assert.Equal(launcher.Available, updates.Launcher.IsSelected);
                Assert.Equal(desktop.Offline, updates.Desktop.FailedCheck);
                Assert.Equal(launcher.Offline, updates.Launcher.FailedCheck);
                Assert.Equal(desktop.Available || launcher.Available, updates.CanDownload);
                Assert.False(updates.CanRestart);
                Assert.Equal(0, desktop.Downloads + launcher.Downloads);
                if (scenario == "partial")
                {
                    await updates.DownloadCommand.ExecuteAsync(null);
                    Assert.True(updates.Desktop.IsVerified);
                    Assert.False(updates.Launcher.IsVerified);
                    Assert.True(updates.CanDownload);
                    Assert.False(updates.CanRestart);
                }

                foreach (var language in new[] { "zh-CN", "en-US" })
                {
                    await Language(vm, language);
                    updates.Refresh();
                    await AssertPanelLayout(panel, updates);
                    Assert.Contains(language == "zh-CN" ? "主程序" : "Manager", updates.Desktop.Summary);
                    Assert.Contains(language == "zh-CN" ? "启动器" : "Launcher", updates.Launcher.Summary);
                    Assert.Equal(desktop.Available, updates.Notes.Contains(desktopNote, StringComparison.Ordinal));
                    Assert.Equal(launcher.Available, updates.Notes.Contains(launcherNote, StringComparison.Ordinal));
                    if (scenario == "partial") Assert.Contains(updates.Launcher.Name, updates.Status);
                }

                if (scenario == "both")
                {
                    await ToggleComponentAsync(panel, "UpdateSelectDesktop");
                    Assert.False(updates.Desktop.IsSelected);
                    Assert.True(updates.Launcher.IsSelected);
                    await ToggleComponentAsync(panel, "UpdateSelectLauncher");
                    Assert.False(updates.CanDownload);
                    await AssertPanelLayout(panel, updates);
                }
                if (scenario == "partial")
                {
                    launcher.FailDownload = false;
                    await updates.DownloadCommand.ExecuteAsync(null);
                    Assert.Equal(1, desktop.Downloads);
                    Assert.Equal(2, launcher.Downloads);
                    Assert.True(updates.Launcher.IsVerified);
                    Assert.False(updates.CanRestart);
                    await AssertPanelLayout(panel, updates);
                    await ToggleComponentAsync(panel, "UpdateSelectLauncher");
                    Assert.True(updates.CanRestart);
                    await AssertPanelLayout(panel, updates);
                }
            }
            finally
            {
                updates.Shutdown();
                vm.FontScaleService.Apply(scale, false);
                window.Close();
            }
        });

    private static async Task ToggleComponentAsync(Border panel, string id)
    {
        var box = Visuals<CheckBox>(panel).Single(b => AutomationProperties.GetAutomationId(b) == id);
        ((IToggleProvider)new CheckBoxAutomationPeer(box)).Toggle();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static async Task AssertPanelLayout(Border panel, AppUpdatesViewModel updates)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        panel.UpdateLayout();
        Assert.True(panel.IsVisible);
        var texts = Visuals<TextBlock>(panel).Where(t => t.IsVisible).ToArray();
        Assert.Contains(texts, t => t.Text == updates.Status);
        if (updates.HasRelease) Assert.Contains(texts, t => t.Text == updates.Notes);
        foreach (var item in updates.Components)
        {
            var id = item == updates.Desktop ? "UpdateSelectDesktop" : "UpdateSelectLauncher";
            var box = Visuals<CheckBox>(panel).Single(b => AutomationProperties.GetAutomationId(b) == id);
            Assert.Same(item, box.DataContext);
            Assert.Equal(nameof(UpdateComponent.IsSelected), box.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path);
            Assert.Equal(item.IsSelected, box.IsChecked == true);
            Assert.Equal(item.CanSelect, box.IsVisible && box.IsEnabled);
            Assert.Contains(texts, t => t.Text == item.Summary && ReferenceEquals(t.DataContext, item));
            Assert.Contains(texts, t => t.Text == item.Status && ReferenceEquals(t.DataContext, item));
        }
        foreach (var (id, available) in new[] { ("UpdateDownload", updates.CanDownload), ("UpdateRestart", updates.CanRestart) })
        {
            var button = Visuals<Button>(panel).Single(b => AutomationProperties.GetAutomationId(b) == id);
            Assert.Equal(available, button.IsVisible && button.IsEnabled);
        }
        // Vertical scrolling is expected. No action or label may spill past the card's horizontal edges.
        foreach (var child in Visuals<FrameworkElement>(panel).Where(e => e.IsVisible && e is Button or CheckBox or TextBlock))
        {
            var left = child.TranslatePoint(default, panel).X;
            Assert.InRange(left, -1, panel.ActualWidth + 1);
            Assert.InRange(left + child.ActualWidth, -1, panel.ActualWidth + 1);
        }
    }
}
