using System.IO;
using System.Net;
using System.Net.Http;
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
    private sealed class UpdateFixture : IDisposable
    {
        internal readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("safehouse-ui-updates-");
        private readonly List<AppUpdatesViewModel> _sessions = [];
        internal readonly RecordingShellService Shell = new();
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        internal bool Blocked;
        internal int Checks, Downloads, Verifications, Starts, Notices;
        internal ReleaseInfo? Release = new("9.5.1", "Improved library support\nUpdated translations", DateTimeOffset.UtcNow,
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/tag/v9.5.1"),
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/download/v9.5.1/package.zip"),
            8, null);
        internal Func<CancellationToken, Task<ReleaseInfo?>>? Check;
        internal Func<IProgress<DownloadProgress>?, CancellationToken, Task>? Transfer;
        internal bool RejectVerification, RejectStart;

        internal AppUpdatesViewModel NewSession()
        {
            var operations = new UpdateOperations(
                (installed, token) =>
                {
                    Checks++;
                    Assert.Equal(AppVersionInfo.FullVersion, installed);
                    return Check is null ? Task.FromResult(Release) : Check(token);
                },
                async (release, directory, progress, token) =>
                {
                    Downloads++;
                    Assert.True(Directory.Exists(directory));
                    if (Transfer is not null) await Transfer(progress, token);
                    var folder = Directory.CreateDirectory(Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N")));
                    var path = Path.Combine(folder.FullName, UpdateTarget.Current.FileName(release.Version));
                    File.WriteAllText(path, "original");
                    return new DownloadedPackage(path);
                },
                (_, _, _) =>
                {
                    Verifications++;
                    if (RejectVerification) throw new InvalidDataException("invalid signature");
                    return Task.CompletedTask;
                }, () => Now);

            var updates = new AppUpdatesViewModel(Root.FullName, Shell, () => !Blocked,
                (_, _) =>
                {
                    Starts++;
                    if (RejectStart) throw new InvalidOperationException("busy");
                    return Task.CompletedTask;
                }, operations, inspectLauncher: () => (AppUpdateInstaller.LauncherPresence.Missing, null),
                canInstallInPlace: () => true);
            _sessions.Add(updates);
            updates.NewNotice += () => Notices++;
            return updates;
        }

        public void Dispose()
        {
            foreach (var vm in _sessions) vm.Shutdown();
            Root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Rc7_schedule_cooldown_delayed_notice_skip_and_opt_out_persist()
    {
        using var f = new UpdateFixture { Blocked = true };
        var first = f.NewSession();
        Assert.True(first.IsAutomatic);
        Assert.Equal(0, f.Checks);
        await first.TickAsync();
        Assert.True(first.HasRelease);
        Assert.False(first.HasNotice);
        f.Blocked = false;
        first.TryNotify();
        Assert.True(first.HasNotice);
        Assert.Equal(1, f.Notices);
        first.LaterCommand.Execute(null);
        first.Shutdown();

        var next = f.NewSession();
        f.Now = f.Now.AddHours(3);
        await next.TickAsync();
        Assert.Equal(1, f.Checks);
        f.Now = f.Now.AddHours(1);
        await next.TickAsync();
        Assert.Equal(2, f.Checks);
        Assert.False(next.HasNotice);
        f.Now = f.Now.AddHours(20);
        await next.TickAsync();
        Assert.True(next.HasNotice);
        Assert.Equal(2, f.Notices);
        next.SkipCommand.Execute(null);
        next.Shutdown();

        var third = f.NewSession();
        f.Now = f.Now.AddDays(2);
        await third.TickAsync();
        Assert.False(third.HasNotice);
        f.Release = f.Release! with { Version = "9.5.2" };
        f.Now = f.Now.AddHours(4);
        await third.TickAsync();
        Assert.True(third.HasNotice);
        third.IsAutomatic = false;
        third.Shutdown();
        var disabled = f.NewSession();
        Assert.False(disabled.IsAutomatic);
        f.Now = f.Now.AddDays(1);
        await disabled.TickAsync();
        Assert.Equal(5, f.Checks);
        await disabled.CheckCommand.ExecuteAsync(null);
        Assert.Equal(6, f.Checks);
        Assert.Equal(0, f.Downloads);
        Assert.Equal(0, f.Starts);
    }

    [Fact]
    public async Task Rc7_another_open_window_cannot_undo_opt_out_or_skip()
    {
        using var f = new UpdateFixture();
        var first = f.NewSession();
        var second = f.NewSession();
        first.IsAutomatic = false;
        await second.TickAsync();
        Assert.Equal(0, f.Checks);
        Assert.False(second.IsAutomatic);
        await second.CheckCommand.ExecuteAsync(null);
        Assert.False(f.NewSession().IsAutomatic);
        first.IsAutomatic = true;
        await first.CheckCommand.ExecuteAsync(null);
        first.SkipCommand.Execute(null);
        f.Now = f.Now.AddDays(2);
        await second.TickAsync();
        Assert.False(second.HasNotice);
        f.Now = f.Now.AddDays(2);
        await f.NewSession().TickAsync();
        Assert.Equal(0, f.Notices);
    }

    [Fact]
    public async Task Rc7_background_check_in_flight_observes_a_later_opt_out()
    {
        using var f = new UpdateFixture();
        var first = f.NewSession();
        var second = f.NewSession();
        var pending = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Check = _ => pending.Task;
        var attempt = second.TickAsync();
        Assert.True(second.IsWorking);
        first.IsAutomatic = false;
        pending.SetResult(f.Release);
        await attempt;
        Assert.False(second.HasNotice);
        Assert.False(f.NewSession().IsAutomatic);
        Assert.Equal(0, f.Notices);
    }

    [Fact]
    public async Task Rc7_shutdown_releases_only_its_own_check_before_dispatcher_exit()
    {
        using var f = new UpdateFixture();
        var delayed = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Check = _ => delayed.Task;
        var closing = f.NewSession();
        var abandoned = closing.TickAsync();
        closing.Shutdown();
        f.Now = f.Now.AddMinutes(15);
        f.Check = null;
        var live = f.NewSession();
        await live.TickAsync();
        Assert.True(live.HasRelease);
        Assert.Equal(2, f.Checks);
        delayed.SetResult(f.Release);
        await abandoned;
        await f.NewSession().TickAsync();
        Assert.Equal(2, f.Checks);
    }

    [Fact]
    public async Task Rc7_canceling_overlapping_manual_and_automatic_checks_never_reinstates_a_canceled_attempt()
    {
        using var f = new UpdateFixture();
        var gate = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Check = _ => gate.Task;
        var first = f.NewSession();
        var second = f.NewSession();
        var auto = first.TickAsync();
        var manual = second.CheckCommand.ExecuteAsync(null);
        first.Shutdown();
        second.Shutdown();
        Assert.Equal(2, f.Checks);
        f.Check = null;
        var third = f.NewSession();
        await third.TickAsync();
        Assert.True(third.HasRelease);
        gate.SetResult(null);
        await Task.WhenAll(auto, manual);
        Assert.Equal(3, f.Checks);
        await f.NewSession().TickAsync();
        Assert.Equal(3, f.Checks);
    }

    [Fact]
    public async Task Rc7_snoozed_release_does_not_trigger_an_offline_notification()
    {
        using var f = new UpdateFixture();
        var vm = f.NewSession();
        await vm.TickAsync();
        vm.LaterCommand.Execute(null);
        f.Now = f.Now.AddHours(25);
        f.Check = _ => throw new TimeoutException();
        await vm.TickAsync();
        vm.TryNotify();
        Assert.False(vm.HasNotice);
        Assert.False(vm.CanDownload);
        Assert.Equal(1, f.Notices);
    }

    [Fact]
    public async Task Rc7_fresh_notes_keep_verified_payload_but_a_new_digest_invalidates_it()
    {
        using var f = new UpdateFixture();
        var vm = f.NewSession();
        await vm.CheckCommand.ExecuteAsync(null);
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(vm.CanRestart);
        f.Release = f.Release! with { Notes = "corrected" };
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal("corrected", vm.Notes);
        Assert.True(vm.CanRestart);
        f.Release = f.Release with { Digest = "sha256:" + new string('A', 64) };
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.CanRestart);
        Assert.True(vm.CanDownload);
    }

    [Fact]
    public async Task Rc7_limited_check_shows_local_retry_time_preserves_verified_download_and_recovers()
    {
        var previous = Loc.CurrentLanguage;
        try
        {
            using var f = new UpdateFixture();
            var vm = f.NewSession();
            await vm.CheckCommand.ExecuteAsync(null);
            await vm.DownloadCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestart);
            var deadline = f.Now.AddMinutes(15);
            var displayed = deadline.ToLocalTime().ToString("MM-dd HH:mm:ss");
            f.Check = _ => throw new ReleaseRateLimitException(deadline);
            await vm.CheckCommand.ExecuteAsync(null);

            Loc.CurrentLanguage = "zh-CN";
            Assert.Contains(displayed, vm.Status);
            Assert.Contains("官方发布页", vm.Status);
            Assert.Contains("已保留", vm.Desktop.Status);
            Assert.False(vm.CanRestart);
            vm.OpenPageCommand.Execute(null);
            Assert.EndsWith("/releases/latest", Assert.Single(f.Shell.Opened));
            Loc.CurrentLanguage = "en-US";
            Assert.Contains(displayed, vm.Status);
            Assert.Contains("official release page", vm.Status);
            Assert.Contains("v9.5.1", vm.Desktop.Status);

            f.Now = deadline;
            await vm.TickAsync();
            Assert.DoesNotContain(displayed, vm.Status);
            Assert.Contains("retry now", vm.Status);
            Assert.False(vm.CanRestart);
            f.Check = null;
            await vm.CheckCommand.ExecuteAsync(null);
            Assert.True(vm.CanRestart);
            Assert.Equal(1, f.Downloads);
            Assert.DoesNotContain("rate limit", vm.Status);
        }
        finally { Loc.CurrentLanguage = previous; }
    }

    [Fact]
    public async Task Rc7_limited_download_preserves_release_and_a_later_retry_requires_verification()
    {
        using var f = new UpdateFixture();
        var vm = f.NewSession();
        await vm.CheckCommand.ExecuteAsync(null);
        var deadline = f.Now.AddMinutes(1);
        f.Transfer = (_, _) => throw new ReleaseRateLimitException(deadline);
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.Contains(deadline.ToLocalTime().ToString("MM-dd HH:mm:ss"), vm.Status);
        Assert.True(vm.HasRelease);
        Assert.True(vm.CanDownload);
        Assert.False(vm.CanRestart);
        Assert.Equal(0, f.Verifications);
        f.Now = deadline;
        f.Transfer = null;
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(vm.CanRestart);
        Assert.Equal(1, f.Verifications);
        Assert.Equal(2, f.Downloads);
    }

    [Fact]
    public async Task Rc7_rate_limit_offline_no_release_and_page_only_never_install()
    {
        using var f = new UpdateFixture();
        var vm = f.NewSession();
        f.Check = _ => throw new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);
        await vm.TickAsync();
        Assert.Contains("GitHub", vm.Status);
        Assert.DoesNotContain(":", vm.Status);
        Assert.Contains(Loc.Pick("官方发布页", "official release page"), vm.Status);
        Assert.False(vm.Desktop.IsVerified);
        Assert.Contains(Loc.Pick("未能确认", "Could not confirm"), vm.Desktop.Status);
        await vm.TickAsync();
        Assert.Equal(1, f.Checks);
        f.Check = _ => throw new TimeoutException();
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.HasRelease);
        f.Check = _ => Task.FromResult<ReleaseInfo?>(null);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.CanDownload);
        vm.OpenPageCommand.Execute(null);
        Assert.EndsWith("/releases/latest", Assert.Single(f.Shell.Opened));
        f.Check = null;
        f.Release = f.Release! with { PackageUrl = null };
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(vm.HasRelease);
        Assert.False(vm.CanDownload);
        vm.CopyLinkCommand.Execute(null);
        Assert.Equal(f.Release.Page.AbsoluteUri, Assert.Single(f.Shell.ClipboardTexts));
        await vm.DownloadCommand.ExecuteAsync(null);
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, f.Downloads);
        Assert.Equal(0, f.Starts);
    }

    [Fact]
    public async Task Rc7_disable_or_shutdown_cancels_inflight_background_check_without_announcing()
    {
        using var f = new UpdateFixture();
        f.Check = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return f.Release;
        };
        var vm = f.NewSession();
        var pending = vm.TickAsync();
        Assert.True(vm.IsWorking);
        await vm.TickAsync();
        Assert.Equal(1, f.Checks);
        vm.IsAutomatic = false;
        await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(vm.HasNotice);
        vm.IsAutomatic = true;
        f.Now = f.Now.AddHours(4);
        pending = vm.TickAsync();
        vm.Shutdown();
        await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(vm.CanCheck);
        Assert.Equal(0, f.Notices);
        f.Now = f.Now.AddMinutes(15);
        f.Check = null;
        var next = f.NewSession();
        await next.TickAsync();
        Assert.True(next.HasRelease);
        Assert.True(next.HasNotice);
    }

    [Fact]
    public async Task Rc7_package_is_reverified_and_failures_do_not_exit_the_running_app()
    {
        using var f = new UpdateFixture { RejectVerification = true };
        var vm = f.NewSession();
        await vm.CheckCommand.ExecuteAsync(null);
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.False(vm.CanRestart);
        Assert.True(vm.CanDownload);
        Assert.Equal(0, f.Starts);
        f.RejectVerification = false;
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(vm.CanRestart);
        Assert.Equal(0, f.Starts);
        f.RejectVerification = true;
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, f.Starts);
        Assert.True(vm.CanDownload);
        f.RejectVerification = false;
        await vm.DownloadCommand.ExecuteAsync(null);
        f.RejectStart = true;
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.True(vm.CanRestart);
        Assert.False(vm.IsHandingOff);
        f.RejectStart = false;
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Starts);
        Assert.Equal(6, f.Verifications);
    }

    [Fact]
    public void Rc7_update_can_preserve_a_saved_draft_without_writing_game_files_and_blocks_busy_states() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var bytes = File.ReadAllBytes(env.Installation.AddonListPath);
            vm.FilteredMods[0].DraftEnabled = false;
            await vm.PrepareUpdateAsync();
            Assert.True(vm.HasPendingChanges);
            Assert.Equal(bytes, File.ReadAllBytes(env.Installation.AddonListPath));
            vm.IsGameRunning = true;
            await Assert.ThrowsAsync<InvalidOperationException>(vm.PrepareUpdateAsync);
            vm.IsGameRunning = false;
            vm.IsBusy = true;
            await Assert.ThrowsAsync<InvalidOperationException>(vm.PrepareUpdateAsync);
            vm.IsBusy = false;
            vm.IsProfileEditorOpen = true;
            await Assert.ThrowsAsync<InvalidOperationException>(vm.PrepareUpdateAsync);
            vm.IsProfileEditorOpen = false;
            Assert.Equal(bytes, File.ReadAllBytes(env.Installation.AddonListPath));
        });

    [Fact]
    public void Rc7_compact_update_panel_renders_notes_progress_cancel_and_retry_without_network() =>
        WithDraftLibrary(async (env, _) =>
        {
            using var f = new UpdateFixture();
            f.Release = f.Release! with { Notes = string.Join("\n", Enumerable.Repeat("2026 更新日志 " + new string('w', 135), 10)) };
            var updates = f.NewSession();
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
                var view = window.SettingsWorkspace;
                view.UpdateSection.DataContext = updates;
                view.GoToUpdates();
                await updates.CheckCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.Equal(0, f.Downloads);
                Assert.True(Visuals<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == "UpdateDownload").IsVisible);
                Assert.Contains(Visuals<TextBlock>(view), t => t.Text == updates.Notes && t.IsVisible);
                foreach (var button in Visuals<Button>(view.UpdateSection).Where(b => b.IsVisible))
                {
                    var right = button.TranslatePoint(new Point(button.ActualWidth, 0), view).X;
                    Assert.InRange(right, 1, view.ActualWidth + 1);
                }
                f.Transfer = async (progress, token) =>
                {
                    progress!.Report(new DownloadProgress(1048576, 2097152, 1048576));
                    await Task.Delay(Timeout.Infinite, token);
                };
                var pending = updates.DownloadCommand.ExecuteAsync(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(50d, updates.Percent);
                Assert.Contains("MB/s", updates.ProgressText);
                Assert.True(updates.CanCancel);
                updates.CancelCommand.Execute(null);
                await pending;
                Assert.False(updates.CanRestart);
                f.Transfer = null;
                await updates.DownloadCommand.ExecuteAsync(null);
                Assert.True(updates.CanRestart);
                Assert.Equal(0, f.Starts);
                await Language(vm, "zh-CN");
                updates.Refresh();
                Assert.Contains("重启", updates.Status);
                await Language(vm, "en-US");
                Assert.Contains("Restart", updates.Status);
            }
            finally
            {
                updates.Shutdown();
                vm.FontScaleService.Apply(scale, false);
                window.Close();
            }
        });
}
