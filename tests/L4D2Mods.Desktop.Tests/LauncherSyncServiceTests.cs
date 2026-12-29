using System.Diagnostics;
using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class LauncherSyncServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-launcher-sync-test-");

    private static byte[] BuildLauncherFixture(string version)
    {
        var dir = Directory.CreateTempSubdirectory("safehouse-lfixture-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "fixture.cs"), $$"""
                using System.Reflection;
                [assembly: AssemblyProduct("L4D2ModManager")]
                [assembly: AssemblyTitle("Safehouse Launcher")]
                [assembly: AssemblyDescription("{{SignedUpdate.LauncherProtocol}}")]
                [assembly: AssemblyFileVersion("{{version}}.0")]
                [assembly: AssemblyInformationalVersion("{{version}}")]
                class Fixture { static void Main() {} }
                """);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            using var compiler = Process.Start(new ProcessStartInfo(Path.Combine(windows, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir.FullName,
                ArgumentList = { "/nologo", "/target:winexe", "/platform:x64", "/out:" + SignedUpdate.LauncherFile, "fixture.cs" },
            })!;
            Assert.True(compiler.WaitForExit(15000));
            Assert.Equal(0, compiler.ExitCode);
            return File.ReadAllBytes(Path.Combine(dir.FullName, SignedUpdate.LauncherFile));
        }
        finally { dir.Delete(recursive: true); }
    }

    private static string StubVerify(string path, string? expectedVersion)
    {
        var info = SignedUpdate.ReadVersionInfo(path);
        Assert.True(SignedUpdate.IsLauncherIdentity(info));
        if (expectedVersion is not null) Assert.Equal(expectedVersion, info.ProductVersion);
        return info.ProductVersion!;
    }

    [Fact]
    public void Missing_local_launcher_is_never_created()
    {
        var v101 = BuildLauncherFixture("1.0.1");
        var result = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => false, (_, _) => 0, StubVerify);
        Assert.Equal(LauncherSyncOutcome.MissingLocal, result.Outcome);
        Assert.False(File.Exists(Path.Combine(_root.FullName, SignedUpdate.LauncherFile)));
    }

    [Fact]
    public void Unrecognized_local_launcher_is_preserved()
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        File.WriteAllText(target, "foreign launcher");
        var v101 = BuildLauncherFixture("1.0.1");
        var result = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => false, (_, _) => 0, StubVerify);
        Assert.Equal(LauncherSyncOutcome.UnrecognizedLocal, result.Outcome);
        Assert.Equal("foreign launcher", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.1.0", "1.0.1")]
    public void Equal_or_newer_local_launcher_is_up_to_date_with_no_writes(string local, string embedded)
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        var localBytes = BuildLauncherFixture(local);
        var embeddedBytes = BuildLauncherFixture(embedded);
        File.WriteAllBytes(target, localBytes);
        var result = LauncherSyncService.Sync(_root.FullName, embeddedBytes,
            () => false, _ => false, (_, _) => throw new InvalidOperationException("Must not run check"), StubVerify);
        Assert.Equal(LauncherSyncOutcome.UpToDate, result.Outcome);
        Assert.Equal(local, result.CurrentVersion);
        Assert.Equal(localBytes, File.ReadAllBytes(target));
        Assert.Single(_root.GetFileSystemInfos());
    }

    [Fact]
    public void Running_game_or_launcher_defers_replacement()
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        var v100 = BuildLauncherFixture("1.0.0");
        var v101 = BuildLauncherFixture("1.0.1");
        File.WriteAllBytes(target, v100);

        var gameBusy = LauncherSyncService.Sync(_root.FullName, v101,
            () => true, _ => false, (_, _) => 0, StubVerify);
        Assert.Equal(LauncherSyncOutcome.DeferredGameRunning, gameBusy.Outcome);
        Assert.Equal(v100, File.ReadAllBytes(target));

        var launcherBusy = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => true, (_, _) => 0, StubVerify);
        Assert.Equal(LauncherSyncOutcome.DeferredLauncherRunning, launcherBusy.Outcome);
        Assert.Equal(v100, File.ReadAllBytes(target));
    }

    [Fact]
    public void Valid_upgrade_replaces_in_process_and_leaves_no_residual_directory()
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        var v100 = BuildLauncherFixture("1.0.0");
        var v101 = BuildLauncherFixture("1.0.1");
        File.WriteAllBytes(target, v100);

        var result = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => false, (_, _) => 0, StubVerify);

        Assert.Equal(LauncherSyncOutcome.Updated, result.Outcome);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.Equal("1.0.1", result.CurrentVersion);
        Assert.Equal(0, result.CheckExitCode);
        Assert.Equal(v101, File.ReadAllBytes(target));
        Assert.Single(_root.GetFileSystemInfos());
    }

    [Fact]
    public void Failed_self_check_rolls_back_immediately_and_cleans_up()
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        var v100 = BuildLauncherFixture("1.0.0");
        var v101 = BuildLauncherFixture("1.0.1");
        File.WriteAllBytes(target, v100);

        var result = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => false, (_, _) => 54, StubVerify);

        Assert.Equal(LauncherSyncOutcome.RolledBack, result.Outcome);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.Equal("1.0.0", result.CurrentVersion);
        Assert.Equal(54, result.CheckExitCode);
        Assert.Equal(v100, File.ReadAllBytes(target));
        Assert.Single(_root.GetFileSystemInfos());
    }

    [Fact]
    public void External_tampering_during_failed_check_preserves_backup_and_requests_manual_repair()
    {
        var target = Path.Combine(_root.FullName, SignedUpdate.LauncherFile);
        var v100 = BuildLauncherFixture("1.0.0");
        var v101 = BuildLauncherFixture("1.0.1");
        File.WriteAllBytes(target, v100);

        var result = LauncherSyncService.Sync(_root.FullName, v101,
            () => false, _ => false,
            (path, _) =>
            {
                File.WriteAllText(path, "external replacement");
                return 54;
            },
            StubVerify);

        Assert.Equal(LauncherSyncOutcome.NeedsManualRepair, result.Outcome);
        Assert.Equal("external replacement", File.ReadAllText(target));
        Assert.Contains(_root.GetDirectories(), d => d.Name.StartsWith(".safehouse-launcher-sync-", StringComparison.Ordinal));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
