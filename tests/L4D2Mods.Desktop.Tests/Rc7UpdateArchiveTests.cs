using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class Rc7UpdateArchiveTests
{
    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("closed")]
    [InlineData("replaced")]
    public async Task Rc7_completed_package_cleanup_handles_each_terminal_state(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-cache-test-");
        var release = new ReleaseInfo("9.1.0", "", DateTimeOffset.UtcNow,
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/latest"),
            new Uri("https://github.com/LOUISKADE/l4d2modmanager/releases/download/v9.1.0/test.zip"), 8, null);
        string? package = null;
        var checks = 0;
        AppUpdatesViewModel? vm = null;
        var operations = new UpdateOperations(
            (_, _) => Task.FromResult<ReleaseInfo?>(++checks == 1 ? release : null),
            (_, directory, _, _) =>
            {
                var folder = Directory.CreateDirectory(Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N")));
                package = Path.Combine(folder.FullName, UpdateTarget.Current.FileName("9.1.0"));
                File.WriteAllText(package, "original");
                if (scenario == "canceled") vm!.CancelCommand.Execute(null);
                return Task.FromResult(package);
            },
            (_, _, _) => scenario == "failed" ? throw new InvalidDataException("signature") : Task.CompletedTask,
            () => DateTimeOffset.UtcNow);
        vm = new AppUpdatesViewModel(root.FullName, new ShellService(), () => true, (_, _) => Task.CompletedTask, operations);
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
            Assert.Null(UpdateArchive.Capture(root, unrelated, release));
            File.Move(unrelated, path);
            var stamp = UpdateArchive.Capture(root, path, release);
            Assert.NotNull(stamp);
            var neighbor = Path.Combine(dir.FullName, "keep.txt");
            if (scenario == "replaced")
            {
                File.Move(path, neighbor);
                File.WriteAllText(path, "original");
            }
            if (scenario == "edited") File.WriteAllText(path, "modified");
            if (scenario == "neighbor") File.WriteAllText(neighbor, "keep");
            stamp.Clean();
            Assert.Equal(scenario is "replaced" or "edited", File.Exists(path));
            Assert.Equal(scenario is "replaced" or "neighbor", File.Exists(neighbor));
            if (scenario == "owned") Assert.False(Directory.Exists(root.FullName));
        }
        finally
        {
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }
}
