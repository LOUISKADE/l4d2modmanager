using System.IO;
using System.Security.Cryptography;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class Rc7UpdateArchiveTests
{
    [Fact]
    public void A_long_local_temp_path_can_be_captured_rechecked_and_cleaned()
    {
        var work = Directory.CreateTempSubdirectory("long-update-test-");
        try
        {
            var root = work.CreateSubdirectory(Path.Combine(new string('a', 110), new string('b', 110), "Safehouse-Update-long"));
            var folder = root.CreateSubdirectory("download-" + Guid.NewGuid().ToString("N"));
            var release = new ReleaseInfo("1.2.3", "", DateTimeOffset.UnixEpoch,
                new Uri(UpdateTarget.Launcher.LatestPage), null, 8, null);
            var path = Path.Combine(folder.FullName, UpdateTarget.Launcher.FileName(release.Version));
            Assert.True(path.Length >= 260);
            File.WriteAllText(path, "original");
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(path, Identity: "wrong"), release, UpdateTarget.Launcher));
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(path, Sha256: new string('0', 64)), release, UpdateTarget.Launcher));
            var package = UpdateArchive.Capture(root, new DownloadedPackage(path), release, UpdateTarget.Launcher);
            Assert.NotNull(package);
            Assert.True(package.IsIntact());
            package.Clean();
            Assert.False(Directory.Exists(root.FullName));
        }
        finally { work.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_busy_completed_download_fails_as_io_then_releases_only_the_verified_package()
    {
        var root = Directory.CreateTempSubdirectory("Safehouse-Update-");
        var folder = root.CreateSubdirectory("download-" + Guid.NewGuid().ToString("N"));
        var release = new ReleaseInfo("9.1.0", "", DateTimeOffset.UnixEpoch,
            new Uri(UpdateTarget.Current.LatestPage), null, 8, null);
        var path = Path.Combine(folder.FullName, UpdateTarget.Current.FileName(release.Version));
        var neighbor = Path.Combine(folder.FullName, "keep");
        try
        {
            File.WriteAllText(path, "original");
            File.WriteAllText(neighbor, "owned by someone else");
            var receipt = UpdateArchive.Capture(root, new DownloadedPackage(path), release)!.Receipt;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() =>
                    UpdateArchive.CaptureDownloadAsync(root, receipt, release, UpdateTarget.Current));
            for (var i = 0; i < 50 && File.Exists(path); i++)
                await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(neighbor));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("locked-canceled")]
    [InlineData("closed")]
    [InlineData("replaced")]
    public async Task Rc7_completed_package_cleanup_handles_each_terminal_state(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-cache-test-");
        var release = new ReleaseInfo("9.1.0", "", DateTimeOffset.UtcNow,
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/latest"),
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/download/v9.1.0/test.zip"), 8, null);
        string? package = null;
        FileStream? locked = null;
        using var releaseLock = new Timer(_ => locked?.Dispose());
        var checks = 0;
        AppUpdatesViewModel? vm = null;
        var operations = new UpdateOperations(
            (_, _) => Task.FromResult<ReleaseInfo?>(++checks == 1 ? release : null),
            (_, directory, _, _) =>
            {
                var folder = Directory.CreateDirectory(Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N")));
                package = Path.Combine(folder.FullName, UpdateTarget.Current.FileName("9.1.0"));
                File.WriteAllText(package, "original");
                if (scenario == "locked-canceled")
                {
                    locked = File.Open(package, FileMode.Open, FileAccess.Read, FileShare.None);
                    releaseLock.Change(200, Timeout.Infinite);
                }
                if (scenario is "canceled" or "locked-canceled") vm!.CancelCommand.Execute(null);
                return Task.FromResult(new DownloadedPackage(package));
            },
            (_, _, _) => scenario == "failed" ? throw new InvalidDataException("signature") : Task.CompletedTask,
            () => DateTimeOffset.UtcNow);
        vm = new AppUpdatesViewModel(root.FullName, new ShellService(), () => true, (_, _) => Task.CompletedTask, operations,
            inspectLauncher: () => (AppUpdateInstaller.LauncherPresence.Missing, null));
        try
        {
            await vm.CheckCommand.ExecuteAsync(null);
            await vm.DownloadCommand.ExecuteAsync(null);
            Assert.NotNull(package);
            if (scenario is "closed" or "replaced")
            {
                Assert.True(File.Exists(package));
                if (scenario == "closed") vm.Shutdown();
                else await vm.CheckCommand.ExecuteAsync(null);
            }
            Assert.False(File.Exists(package));
        }
        finally
        {
            locked?.Dispose();
            vm.Shutdown();
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("replaced")]
    [InlineData("edited")]
    [InlineData("neighbor")]
    public void Rc7_cleanup_only_deletes_the_unchanged_package_by_handle(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("Safehouse-Update-");
        try
        {
            var dir = root.CreateSubdirectory("download-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir.FullName, UpdateTarget.Current.FileName("9.1.0"));
            File.WriteAllText(path, "original");
            var release = new ReleaseInfo("9.1.0", "", DateTimeOffset.UtcNow,
                new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/latest"), null, 8, null);
            var other = UpdateTarget.Current.IsCompatibility ? "win-x64" : "win-x64-compat";
            var unrelated = Path.Combine(dir.FullName, $"L4D2ModManager-Update-v9.1.0-{other}.zip");
            File.Move(path, unrelated);
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(unrelated), release));
            File.Move(unrelated, path);
            var stamp = UpdateArchive.Capture(root, new DownloadedPackage(path), release);
            Assert.NotNull(stamp);
            Assert.Equal(path, stamp.FilePath);
            Assert.True(stamp.IsIntact());
            var neighbor = Path.Combine(dir.FullName, "keep.txt");
            if (scenario == "replaced")
            {
                File.Move(path, neighbor);
                File.WriteAllText(path, "original");
            }
            if (scenario == "edited") File.WriteAllText(path, "modified");
            if (scenario == "neighbor") File.WriteAllText(neighbor, "keep");
            Assert.Equal(scenario is "owned" or "neighbor", stamp.IsIntact());
            stamp.Clean();
            Assert.False(stamp.IsIntact());
            Assert.Equal(scenario is "replaced" or "edited", File.Exists(path));
            Assert.Equal(scenario is "replaced" or "neighbor", File.Exists(neighbor));
            if (scenario == "owned") Assert.False(Directory.Exists(root.FullName));
        }
        finally
        {
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("replaced")]
    [InlineData("edited")]
    [InlineData("truncated")]
    [InlineData("locked")]
    public void Launcher_and_desktop_archives_recheck_and_clean_only_their_own_file(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("Safehouse-Update-测试 空格-");
        try
        {
            var folder = root.CreateSubdirectory("download-" + Guid.NewGuid().ToString("N"));
            // Identical version and bytes ensure the component name alone distinguishes these paths.
            var payload = "original"u8.ToArray();
            var release = new ReleaseInfo("1.0.0", "", DateTimeOffset.UtcNow,
                new Uri("https://github.com/LOUISKADE/l4d2modmanager-launcher/releases/latest"),
                null, payload.Length, "sha256:" + Convert.ToHexString(SHA256.HashData(payload)));
            var launcher = UpdateTarget.Launcher;
            var path = Path.Combine(folder.FullName, launcher.FileName(release.Version));
            var other = Path.Combine(folder.FullName, UpdateTarget.Current.FileName(release.Version));
            File.WriteAllBytes(path, payload);
            File.WriteAllBytes(other, payload);
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(path), release));
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(other), release, launcher));
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(path), release with { Size = payload.Length + 1 }, launcher));
            Assert.Null(UpdateArchive.Capture(root, new DownloadedPackage(path), release with { Digest = "sha256:" + new string('0', 64) }, launcher));
            var app = UpdateArchive.Capture(root, new DownloadedPackage(other), release);
            var archive = UpdateArchive.Capture(root, new DownloadedPackage(path), release, launcher);
            Assert.NotNull(app);
            Assert.NotNull(archive);
            Assert.Equal(path, archive.FilePath);
            Assert.True(archive.IsIntact());

            if (scenario == "replaced")
            {
                File.Move(path, path + ".old");
                File.WriteAllBytes(path, payload);
            }
            if (scenario == "edited") File.WriteAllText(path, "modified");
            if (scenario == "truncated") File.WriteAllText(path, "ori");
            if (scenario == "locked")
            {
                using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.False(archive.IsIntact());
                archive.Clean();
            }
            var intact = scenario is "owned" or "locked";
            Assert.Equal(intact, archive.IsIntact());
            archive.Clean();
            Assert.Equal(!intact, File.Exists(path));
            Assert.True(app.IsIntact());
            app.Clean();
            Assert.False(File.Exists(other));
            Assert.Equal(!intact, File.Exists(path));
            if (scenario == "replaced") Assert.Equal(payload, File.ReadAllBytes(path + ".old"));
        }
        finally
        {
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }
}
