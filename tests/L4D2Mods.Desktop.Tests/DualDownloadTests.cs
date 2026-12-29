using System.IO;
using System.Net.Http;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

// Exercise the real cache ownership and command gates without starting an installer.
public sealed class DualDownloadTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-plan-");
    private readonly Source _desktop = new(UpdateTarget.Current);
    private readonly Source _launcher = new(UpdateTarget.Launcher);
    private readonly AppUpdatesViewModel _vm;
    private string? _installed = "1.0.0";
    private int _starts;

    public DualDownloadTests()
    {
        _vm = new(_root.FullName, new ShellService(), () => true, (zip, version) =>
        {
            Assert.Equal(_desktop.Path, zip);
            Assert.Equal(_desktop.Version, version);
            _starts++;
            return Task.CompletedTask;
        }, _desktop.Operations, _launcher.Operations, () => _installed is null
            ? (AppUpdateInstaller.LauncherPresence.Unrecognized, null)
            : (AppUpdateInstaller.LauncherPresence.Present, _installed));
    }

    private sealed class Source(UpdateTarget target)
    {
        internal int Checks, Downloads;
        internal string Version = "9.0.0";
        internal string? Path;
        internal bool Reject;
        internal Exception? CheckError, DownloadError;
        internal Action? OnWritten;
        internal UpdateOperations Operations => new(
            (_, _) =>
            {
                Checks++;
                if (CheckError is not null) throw CheckError;
                var root = new Uri(target.LatestPage);
                return Task.FromResult<ReleaseInfo?>(new(Version, "", DateTimeOffset.UnixEpoch,
                    new Uri(root, "tag/v" + Version), new Uri(root, $"download/v{Version}/{target.FileName(Version)}"), 8, null));
            },
            (_, directory, _, _) =>
            {
                Downloads++;
                if (DownloadError is not null) throw DownloadError;
                var folder = new DirectoryInfo(directory).CreateSubdirectory("download-" + Guid.NewGuid().ToString("N"));
                Path = System.IO.Path.Combine(folder.FullName, target.FileName(Version));
                File.WriteAllText(Path, "original");
                OnWritten?.Invoke();
                return Task.FromResult(new DownloadedPackage(Path));
            },
            (_, _, _) => Reject ? throw new InvalidDataException() : Task.CompletedTask,
            () => DateTimeOffset.UtcNow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Either_transfer_can_fail_and_retry_without_redownloading_the_other(bool desktopFails)
    {
        var missing = desktopFails ? _desktop : _launcher;
        var kept = desktopFails ? _launcher : _desktop;
        missing.DownloadError = new IOException("not enough space");
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.False(_vm.CanRestart);
        Assert.True(File.Exists(kept.Path));
        missing.DownloadError = null;
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal((1, 2), (kept.Downloads, missing.Downloads));
        Assert.False(_vm.CanDownload);
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, _starts);
        _vm.Launcher.IsSelected = false;
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(1, _starts);
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("asset")]
    [InlineData("metadata")]
    public async Task Unchecking_the_launcher_does_not_override_an_integrity_failure(string failure)
    {
        _launcher.Reject = failure == "signature";
        if (failure == "asset") _launcher.DownloadError = new InvalidDataException("digest mismatch");
        if (failure == "metadata") _launcher.CheckError = new InvalidDataException("duplicate asset");
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(_vm.Desktop.IsVerified);
        _vm.Launcher.IsSelected = false;
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.False(_vm.CanRestart);
        Assert.Equal(0, _starts);
        Assert.False(File.Exists(_launcher.Path));
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    public async Task Closing_or_canceling_after_final_write_cleans_both_owned_files(string action)
    {
        _launcher.OnWritten = () =>
        {
            if (action == "close") _vm.Shutdown();
            else _vm.CancelCommand.Execute(null);
        };
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.NotNull(_launcher.Path);
        Assert.False(File.Exists(_desktop.Path));
        Assert.False(File.Exists(_launcher.Path));
        Assert.False(_vm.CanDiscard);
        Assert.Equal(0, _starts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Losing_a_selected_source_on_refresh_requires_explicit_desktop_reselection(bool bothVerified)
    {
        if (!bothVerified) _launcher.DownloadError = new HttpRequestException();
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(bothVerified, _vm.Launcher.IsVerified);
        _launcher.CheckError = new TimeoutException();
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.True(_vm.Desktop.IsVerified);
        Assert.False(_vm.Desktop.IsSelected);
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, _starts);
        _vm.Desktop.IsSelected = true;
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(1, _starts);
        Assert.Equal(1, _desktop.Downloads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_refresh_or_missing_local_launcher_cannot_clear_an_integrity_rejection(bool metadata)
    {
        if (metadata) _launcher.CheckError = new InvalidDataException("duplicate");
        else _launcher.Reject = true;
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        _launcher.CheckError = new TimeoutException();
        await _vm.CheckCommand.ExecuteAsync(null);
        _installed = null;
        await _vm.CheckCommand.ExecuteAsync(null);
        _vm.Desktop.IsSelected = true;
        Assert.True(_vm.Desktop.IsVerified);
        Assert.False(_vm.CanRestart);
        await _vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, _starts);
    }

    [Fact]
    public async Task Retry_checks_cached_identity_and_never_deletes_a_replacement()
    {
        _launcher.DownloadError = new HttpRequestException("network");
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        var original = _desktop.Path!;
        var neighbor = original + ".other";
        File.Move(original, neighbor);
        File.WriteAllText(original, "original");
        try
        {
            _launcher.DownloadError = null;
            await _vm.DownloadCommand.ExecuteAsync(null);
            Assert.False(_vm.Desktop.IsVerified);
            Assert.Equal(1, _launcher.Downloads);
            Assert.True(File.Exists(original) && File.Exists(neighbor));
            Assert.False(_vm.CanRestart);
        }
        finally
        {
            File.Delete(original);
            File.Delete(neighbor);
            var dir = new FileInfo(original).Directory!;
            dir.Delete();
            dir.Parent!.Delete();
        }
    }

    [Fact]
    public async Task A_new_offer_invalidates_only_its_own_file_and_needs_fresh_confirmation()
    {
        await _vm.CheckCommand.ExecuteAsync(null);
        await _vm.DownloadCommand.ExecuteAsync(null);
        _launcher.Version = "9.0.1";
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.True(_vm.Desktop.IsVerified);
        Assert.False(File.Exists(_launcher.Path));
        Assert.True(_vm.CanDownload);
        Assert.False(_vm.CanRestart);
        Assert.Equal((1, 1), (_desktop.Downloads, _launcher.Downloads));
        _vm.DiscardCommand.Execute(null);
        Assert.False(File.Exists(_desktop.Path));
    }

    [Fact]
    public async Task Unrecognized_launcher_is_not_treated_as_an_older_release()
    {
        _installed = null;
        await _vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(FeedState.Repair, _vm.Launcher.State);
        Assert.Equal(0, _launcher.Checks);
        await _vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal((1, 0), (_desktop.Downloads, _launcher.Downloads));
    }

    public void Dispose()
    {
        _vm.Shutdown();
        _root.Delete(recursive: true);
    }
}
