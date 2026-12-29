using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class DualFeedPreferencesTests : IDisposable
{
    private const string Version = "9.0.0"; // The same number on both feeds must never couple their reminders.
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-dual-reminders-");
    private string Preferences => Path.Combine(_root.FullName, "app-updates.json");
    private DateTimeOffset _now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    private readonly Source _desktop = new(UpdateTarget.Current);
    private readonly Source _launcher = new(UpdateTarget.Launcher);
    private int _notices;

    private sealed class Source(UpdateTarget target)
    {
        internal string? Latest = Version;
        internal bool HasAsset = true;
        internal Exception? Error;
        internal Task? Wait;
        internal int Calls;
        internal string? Installed;

        internal async Task<ReleaseInfo?> Check(string current, CancellationToken token)
        {
            Calls++;
            Installed = current;
            if (Wait is not null) await Wait.WaitAsync(token);
            if (Error is not null) throw Error;
            if (Latest is null) return null;
            var root = new Uri(target.LatestPage);
            return new(Latest, "", DateTimeOffset.UnixEpoch, new Uri(root, "tag/v" + Latest),
                HasAsset ? new Uri(root, $"download/v{Latest}/{target.FileName(Latest)}") : null,
                HasAsset ? 100 : 0, null);
        }
    }

    private AppUpdatesViewModel Window()
    {
        UpdateOperations Operations(Source source) => new(source.Check,
            (_, _, _, _) => throw new InvalidOperationException("Unexpected download"),
            (_, _, _) => throw new InvalidOperationException("Unexpected verification"), () => _now);
        var vm = new AppUpdatesViewModel(_root.FullName, new ShellService(), () => true,
            (_, _) => throw new InvalidOperationException("Unexpected handoff"),
            Operations(_desktop), Operations(_launcher), () => (AppUpdateInstaller.LauncherPresence.Present, "1.0.0"));
        vm.NewNotice += () => _notices++;
        return vm;
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Original_desktop_skip_or_recent_reminder_does_not_silence_a_same_number_launcher(bool skip)
    {
        File.WriteAllText(Preferences, JsonSerializer.Serialize(new
        {
            Automatic = true, Skipped = skip ? Version : null,
            Reminded = skip ? null : Version, ReminderTime = _now.AddMinutes(-1)
        }));
        var vm = Window();
        await vm.TickAsync();
        Assert.Equal(AppVersionInfo.FullVersion, _desktop.Installed);
        Assert.Equal("1.0.0", _launcher.Installed);
        Assert.Equal(skip, vm.Desktop.Skipped);
        Assert.Equal(!skip, vm.Desktop.IsSelected);
        Assert.False(vm.Desktop.Notified);
        Assert.True(vm.Launcher.IsSelected);
        Assert.True(vm.Launcher.Notified);
        Assert.Equal(1, _notices);
        var saved = JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(Preferences))!;
        Assert.Equal(UpdateTarget.Current.Id, saved.DesktopId);
        Assert.Equal(Version, saved.Launcher!.Reminded);
        Assert.Equal(skip ? Version : null, saved.Skipped);
    }

    [Fact]
    public async Task A_second_desktop_edition_cannot_overwrite_the_original_editions_reminder()
    {
        var other = UpdateTarget.Current.IsCompatibility ? "win-x64" : "win-x64-compat";
        File.WriteAllText(Preferences, JsonSerializer.Serialize(new { Automatic = true, DesktopId = other, Skipped = "8.0.0" }));
        var vm = Window();
        await vm.TickAsync();
        vm.SkipCommand.Execute(vm.Desktop);
        var saved = JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(Preferences))!;
        Assert.Equal(other, saved.DesktopId);
        Assert.Equal("8.0.0", saved.Skipped);
        Assert.Equal(Version, saved.Alternate!.Skipped);
        Assert.Null(saved.Launcher!.Skipped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skip_persists_only_for_the_selected_component_and_version(bool skipLauncher)
    {
        UpdateComponent Skipped(AppUpdatesViewModel vm) => skipLauncher ? vm.Launcher : vm.Desktop;
        UpdateComponent Other(AppUpdatesViewModel vm) => skipLauncher ? vm.Desktop : vm.Launcher;
        var first = Window();
        await first.TickAsync();
        first.SkipCommand.Execute(Skipped(first));
        Assert.False(Skipped(first).IsSelected);
        Assert.True(Other(first).Notified);
        first.Shutdown();

        _now = _now.AddDays(1);
        var next = Window();
        await next.TickAsync();
        Assert.True(Skipped(next).Skipped);
        Assert.False(Skipped(next).IsSelected);
        Assert.False(Skipped(next).Notified);
        Assert.True(Other(next).Notified);
        next.MarkDetailsViewed();
        (skipLauncher ? _launcher : _desktop).Latest = "9.0.1";
        _now = _now.AddHours(4);
        await next.TickAsync();
        Assert.True(Skipped(next).Notified);
        Assert.True(Skipped(next).IsSelected);
        Assert.False(Other(next).Notified);
        Assert.Equal(3, _notices);
    }

    [Fact]
    public async Task Another_window_can_remove_the_default_launcher_selection_without_undoing_later_manual_selection()
    {
        var first = Window();
        var second = Window();
        await first.TickAsync();
        await second.CheckCommand.ExecuteAsync(null);
        Assert.True(first.Launcher.IsSelected);
        second.SkipCommand.Execute(second.Launcher);
        await first.TickAsync();
        Assert.False(first.Launcher.IsSelected);
        Assert.False(first.Launcher.Notified);
        Assert.True(first.Desktop.IsSelected);
        first.Launcher.IsSelected = true;
        await first.TickAsync();
        Assert.True(first.Launcher.Skipped);
        Assert.True(first.Launcher.IsSelected);
    }

    [Fact]
    public async Task Later_and_a_new_launcher_version_keep_independent_24_hour_deadlines()
    {
        var vm = Window();
        await vm.TickAsync();
        Assert.True(vm.Desktop.Notified && vm.Launcher.Notified);
        Assert.Equal(1, _notices);
        _now = _now.AddHours(1);
        vm.LaterCommand.Execute(null);
        Assert.False(vm.HasNotice);
        _launcher.Latest = "9.0.1";
        _now = _now.AddHours(3);
        await vm.TickAsync();
        Assert.True(vm.Launcher.Notified);
        Assert.False(vm.Desktop.Notified);
        vm.MarkDetailsViewed();

        _now = _now.AddHours(20); // 23 hours since Later, 20 since the new launcher was seen.
        var next = Window();
        await next.TickAsync();
        Assert.False(next.HasNotice);
        _now = _now.AddHours(1);
        await next.TickAsync();
        Assert.True(next.Desktop.Notified);
        Assert.False(next.Launcher.Notified);
        next.MarkDetailsViewed();
        _now = _now.AddHours(3);
        await next.TickAsync();
        Assert.False(next.Desktop.Notified);
        Assert.True(next.Launcher.Notified);
        Assert.Equal(4, _notices);
    }

    [Fact]
    public async Task A_new_launcher_fix_joins_an_unread_desktop_notice_only_once()
    {
        _launcher.Latest = null;
        var vm = Window();
        await vm.TickAsync();
        Assert.True(vm.Desktop.Notified);
        Assert.False(vm.Launcher.Notified);
        _launcher.Latest = "1.0.1";
        _now = _now.AddHours(4);
        await vm.TickAsync();
        Assert.True(vm.Desktop.Notified && vm.Launcher.Notified);
        Assert.Contains("1.0.1", vm.Notice);
        vm.TryNotify();
        Assert.Equal(2, _notices);
    }

    [Fact]
    public async Task A_single_reservation_covers_both_sources_and_all_windows_for_four_hours()
    {
        var first = Window();
        var second = Window();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _desktop.Wait = gate.Task;
        var pending = first.TickAsync();
        await first.TickAsync();
        await second.TickAsync();
        Assert.Equal((1, 0), (_desktop.Calls, _launcher.Calls));
        gate.SetResult();
        await pending;
        Assert.Equal((1, 1), (_desktop.Calls, _launcher.Calls));
        _now = _now.AddHours(4).AddTicks(-1);
        await second.TickAsync();
        Assert.Equal((1, 1), (_desktop.Calls, _launcher.Calls));
        _now = _now.AddTicks(1);
        await second.TickAsync();
        await first.TickAsync();
        Assert.Equal((2, 2), (_desktop.Calls, _launcher.Calls));
        Assert.False(second.HasNotice);
        Assert.Equal(1, _notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Opt_out_during_the_desktop_check_prevents_the_launcher_request_but_manual_still_works(bool otherWindow)
    {
        var vm = Window();
        var control = otherWindow ? Window() : vm;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _desktop.Wait = gate.Task;
        var pending = vm.TickAsync();
        Assert.True(vm.IsWorking);
        control.IsAutomatic = false;
        gate.SetResult();
        await pending;
        _now = _now.AddDays(1);
        var reopened = Window();
        await reopened.TickAsync();
        Assert.False(reopened.IsAutomatic);
        Assert.Equal((1, 0), (_desktop.Calls, _launcher.Calls));
        await reopened.CheckCommand.ExecuteAsync(null);
        Assert.Equal((2, 1), (_desktop.Calls, _launcher.Calls));
        Assert.True(reopened.Desktop.CanSelect && reopened.Launcher.CanSelect);
        Assert.False(Window().IsAutomatic);
        Assert.Equal(0, _notices);
    }

    [Fact]
    public async Task Shared_rate_limit_stops_the_second_request_and_expires_old_offers()
    {
        var vm = Window();
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(vm.CanDownload);
        _desktop.Error = new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal((2, 1), (_desktop.Calls, _launcher.Calls));
        Assert.All(vm.Components, item => Assert.Equal(FeedState.Limited, item.State));
        Assert.False(vm.CanDownload);
        Assert.False(vm.HasRelease);
    }

    [Fact]
    public async Task A_missing_release_timeout_or_page_only_offer_does_not_mask_the_other_component()
    {
        var vm = Window();
        _desktop.Error = new HttpRequestException("missing", null, HttpStatusCode.NotFound);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(FeedState.Offline, vm.Desktop.State);
        Assert.True(vm.Launcher.IsSelected);
        _desktop.Error = null;
        _desktop.HasAsset = false;
        _launcher.Error = new TimeoutException();
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(FeedState.Available, vm.Desktop.State);
        Assert.False(vm.Desktop.CanSelect);
        Assert.Equal(FeedState.Offline, vm.Launcher.State);
        Assert.False(vm.CanDownload);
        _desktop.Latest = null;
        _launcher.Error = null;
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(FeedState.Current, vm.Desktop.State);
        Assert.True(vm.Launcher.IsSelected);
        Assert.Equal((3, 3), (_desktop.Calls, _launcher.Calls));
    }
}
