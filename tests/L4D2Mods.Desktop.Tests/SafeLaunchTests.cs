using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class SafeLaunchTests
{
    [Fact]
    public void An_orphaned_event_does_not_keep_startup_waiting_for_a_dead_helper()
    {
        var name = @"Local\Safehouse.Update.Test." + Guid.NewGuid().ToString("N");
        using var stale = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        var startup = new App.WindowStartup(DesktopLaunchMode.UpdateBoot) { PendingUpdateSignal = name };
        Assert.False(startup.IsPendingUpdateHelperAlive());
        Assert.Null(startup.PendingUpdateSignal);
        startup.BeginUpdateWait(name, int.MaxValue);
        Assert.False(startup.IsPendingUpdateHelperAlive());
        startup.BeginUpdateWait(name, Environment.ProcessId);
        Assert.True(startup.IsPendingUpdateHelperAlive());
        stale.Set();
        Assert.False(startup.IsPendingUpdateHelperAlive());
        Assert.Null(startup.PendingUpdateSignal);
    }

    [Fact]
    public void Graphics_modes_are_explicit_and_cannot_downgrade_safe_mode()
    {
        Assert.Equal(DesktopLaunchMode.Normal, DesktopLaunch.Parse([]));
        Assert.Equal(DesktopLaunchMode.Software, DesktopLaunch.Parse(["--software-rendering"]));
        Assert.Equal(DesktopLaunchMode.Safe, DesktopLaunch.Parse(["--safe-mode"]));
        Assert.Equal(DesktopLaunchMode.Safe, DesktopLaunch.Parse(["--SOFTWARE-RENDERING", "--safe-mode"]));
        Assert.Equal(DesktopLaunchMode.Safe, DesktopLaunch.Parse(["--SAFE-MODE", "--software-rendering"]));
        Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse(["--safe-mode", "--safe-mode"]));
        Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse(["--safe-mode=false"]));
        Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse(["other", "--software-rendering"]));
        Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse(["--diagnose"]));
        Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse(["--CHECK"]));
    }

    [Theory]
    [InlineData("--safehouse-apply-update")]
    [InlineData("--safehouse-verify-start")]
    [InlineData("--safehouse-recovered")]
    public void Graphics_flags_never_modify_or_shadow_an_update_handoff(string command)
    {
        var expected = command == AppUpdateInstaller.ApplyCommand ? DesktopLaunchMode.UpdateHelper : DesktopLaunchMode.UpdateBoot;
        Assert.Equal(expected, DesktopLaunch.Parse([command, "id", "version", "pid"]));
        foreach (var display in new[] { "--safe-mode", "--software-rendering" })
        {
            Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse([command, "id", display]));
            Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse([display, command, "id"]));
        }
    }

    [Fact]
    public void Startup_probe_keeps_the_original_strict_arguments()
    {
        var target = UpdateTarget.Current.Id;
        Assert.Equal(DesktopLaunchMode.StartupCheck, DesktopLaunch.Parse(["--safehouse-check-startup", target]));
        foreach (var display in new[] { "--safe-mode", "--software-rendering" })
        {
            string[] mixed = ["--safehouse-check-startup", target, display];
            Assert.Equal(DesktopLaunchMode.StartupCheck, DesktopLaunch.Parse(mixed));
            Assert.Equal(41, StartupDiagnostics.Check(mixed));
            Assert.Equal(DesktopLaunchMode.Invalid, DesktopLaunch.Parse([display, "--safehouse-check-startup", target]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Copyable_diagnostics_have_only_public_runtime_facts(bool english)
    {
        var info = new SafeModeDetails(english, softwareOnly: true);
        Assert.Contains(AppVersionInfo.DisplayTag, info.Report);
        Assert.Contains(UpdateTarget.Current.Id, info.Report);
        Assert.Contains(RuntimeInformation.FrameworkDescription, info.Report);
        Assert.Contains(english ? "software rendering" : "软件渲染", info.Report);
        Assert.Equal(4, info.Report.Split(Environment.NewLine).Length);
        Assert.DoesNotContain('\\', info.Report);
        Assert.DoesNotContain('/', info.Report);
        Assert.DoesNotContain("Steam", info.Report);
        Assert.Contains("--software-rendering", info.RestartHint);
        Assert.Contains(english ? "PowerShell" : "同目录", info.DiagnoseHint);
    }

    [Fact]
    public void Safe_window_language_switch_is_local_and_does_not_create_user_files()
    {
        StaTestRunner.Run(() =>
        {
            var root = StaTestRunner.IsolatedDataRoot;
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray();
            var language = Loc.CurrentLanguage;
            var window = new SafeModeWindow();
            try
            {
                var initial = Assert.IsType<SafeModeDetails>(window.DataContext);
                Assert.False(window.AllowDrop);
                Assert.Equal(WindowState.Normal, window.WindowState);
                Assert.Equal(WindowStartupLocation.CenterScreen, window.WindowStartupLocation);
                Assert.True(window.ReportText.IsReadOnly);
                window.LanguageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var toggled = Assert.IsType<SafeModeDetails>(window.DataContext);
                Assert.NotEqual(initial.Heading, toggled.Heading);
                Assert.Equal(language, Loc.CurrentLanguage);
                Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray());
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Managed_entered_signal_preserves_ready_token_until_first_frame()
    {
        var token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var previous = Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN");
        using var managed = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchReadiness.ManagedPrefix + token);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchReadiness.ReadyPrefix + token);
        try
        {
            Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", token);
            Assert.True(LaunchReadiness.IsObserved());

            LaunchReadiness.NotifyManagedEntered();
            Assert.True(managed.WaitOne(0));
            Assert.False(ready.WaitOne(0));
            Assert.Equal(token, Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN"));

            LaunchReadiness.Notify();
            Assert.True(ready.WaitOne(0));
            Assert.Null(Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", previous);
        }
    }

    [Theory]
    [InlineData(AppUpdateInstaller.BootCommand)]
    [InlineData(AppUpdateInstaller.RollbackCommand)]
    public void Update_window_records_real_frame_without_signalling_normal_launch(string command)
    {
        StaTestRunner.Run(() =>
        {
            var token = Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchReadiness.ReadyPrefix + token);
            var previous = Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN");
            var signalName = @"Local\Safehouse.Update." + token +
                (command == AppUpdateInstaller.BootCommand ? ".health" : ".restored");
            var startup = new App.WindowStartup(DesktopLaunch.Parse([command])) { PendingUpdateSignal = signalName };
            var window = new Window
            {
                Left = -10000, Top = -10000, Width = 80, Height = 80, ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Content = new TextBlock { Text = "startup" },
            };
            try
            {
                Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", token);
                startup.ObserveFirstFrame(window);
                Assert.Equal((false, (int?)29), DispatchUiError(startup));
                var frame = new DispatcherFrame();
                window.ContentRendered += (_, _) => frame.Continue = false;
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                timeout.Tick += (_, _) => frame.Continue = false;
                timeout.Start();
                try { window.Show(); Dispatcher.PushFrame(frame); }
                finally { timeout.Stop(); }
                Assert.True(startup.FirstFrameObserved);
                Assert.False(ready.WaitOne(0));
                Assert.Equal(token, Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN"));
                // An interrupted handoff leaves no helper event.
                Assert.Equal((true, (int?)null), DispatchUiError(startup));
                using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, signalName);
                startup.BeginUpdateWait(signalName, Environment.ProcessId);
                Assert.Equal((false, (int?)1), DispatchUiError(startup));
                signal.Set();
                Assert.Equal((true, (int?)null), DispatchUiError(startup));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", previous);
                window.Close();
            }
        });
    }

    private static (bool ShowDialog, int? ExitCode) DispatchUiError(App.WindowStartup startup)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var fault = new InvalidOperationException("isolated startup fault");
        (bool, int?)? response = null;
        void OnFault(object sender, DispatcherUnhandledExceptionEventArgs args)
        {
            if (args.Exception != fault) return;
            response = startup.HandleUiError(args);
        }
        dispatcher.UnhandledException += OnFault;
        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => throw fault));
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Assert.NotNull(response);
            return response.Value;
        }
        finally { dispatcher.UnhandledException -= OnFault; }
    }

    [Fact]
    public void Ordinary_window_before_first_frame_suppresses_error_only_with_a_live_launcher()
    {
        StaTestRunner.Run(() =>
        {
            var token = Guid.NewGuid().ToString("N");
            var previous = Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN");
            try
            {
                var startup = new App.WindowStartup(DesktopLaunchMode.Normal);
                Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", token);
                Assert.Equal((true, (int?)29), DispatchUiError(startup));
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchReadiness.ReadyPrefix + token);
                Assert.Equal((false, (int?)29), DispatchUiError(startup));
            }
            finally { Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", previous); }
        });
    }

    [Fact]
    public void Platform_safe_mode_fault_before_first_frame_is_reported_without_writing_settings()
    {
        StaTestRunner.Run(() =>
        {
            var before = Directory.GetFiles(StaTestRunner.IsolatedDataRoot, "*", SearchOption.AllDirectories).Order().ToArray();
            var token = Guid.NewGuid().ToString("N");
            var previous = Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchReadiness.ReadyPrefix + token);
            try
            {
                Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", token);
                Assert.Equal((false, (int?)29), DispatchUiError(new App.WindowStartup(DesktopLaunchMode.Safe)));
                Assert.False(ready.WaitOne(0));
                Assert.Equal(before, Directory.GetFiles(StaTestRunner.IsolatedDataRoot, "*", SearchOption.AllDirectories).Order().ToArray());
            }
            finally { Environment.SetEnvironmentVariable("SAFEHOUSE_READY_TOKEN", previous); }
        });
    }

    [Fact]
    public void Launcher_inspection_reports_missing_and_unrecognized_entries_without_modifying_files()
    {
        var dir = Directory.CreateTempSubdirectory("safehouse-launcher-inspect-");
        try
        {
            var missing = AppUpdateInstaller.InspectLauncher(dir.FullName);
            Assert.Equal(AppUpdateInstaller.LauncherPresence.Missing, missing.State);
            Assert.Null(missing.Version);
            Assert.Contains(SignedUpdate.LauncherFile, AppUpdateInstaller.DescribeLauncherStatus(missing));

            File.WriteAllText(Path.Combine(dir.FullName, SignedUpdate.LauncherFile), "not a launcher");
            var bad = AppUpdateInstaller.InspectLauncher(dir.FullName);
            Assert.Equal(AppUpdateInstaller.LauncherPresence.Unrecognized, bad.State);
            Assert.Null(bad.Version);
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0.0", SignedUpdate.LauncherProtocol, true)]
    [InlineData("1.1.0-rc.1", "1.1.0.0", SignedUpdate.LauncherProtocol, true)]
    [InlineData("1.0.0", "1.0.0.0", "Safehouse.Launcher.Protocol/2", false)]
    [InlineData("1.0.0", "1.0.1.0", SignedUpdate.LauncherProtocol, false)]
    [InlineData("3.6.0", "3.6.0.0", "", false)]
    [InlineData("3.5.3", "3.5.3.0", "", false)]
    public void Launcher_status_uses_independent_local_version_metadata(
        string productVersion, string fileVersion, string protocol, bool recognized)
    {
        // Read real Win32 version resources without launching or signing the metadata fixture.
        var dir = Directory.CreateTempSubdirectory("safehouse-launcher-version-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "fixture.cs"), $$"""
                using System.Reflection;
                [assembly: AssemblyProduct("L4D2ModManager")]
                [assembly: AssemblyTitle("Safehouse Launcher")]
                [assembly: AssemblyDescription("{{protocol}}")]
                [assembly: AssemblyFileVersion("{{fileVersion}}")]
                [assembly: AssemblyInformationalVersion("{{productVersion}}")]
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
            var local = AppUpdateInstaller.InspectLauncher(dir.FullName);
            Assert.Equal(recognized ? AppUpdateInstaller.LauncherPresence.Present :
                AppUpdateInstaller.LauncherPresence.Unrecognized, local.State);
            Assert.Equal(recognized ? productVersion : null, local.Version);
            var text = AppUpdateInstaller.DescribeLauncherStatus(local);
            Assert.Contains(recognized ? "v" + productVersion : SignedUpdate.LauncherFile, text);
            Assert.Contains(recognized ? Loc.Pick("仅更新主程序", "replace only the manager") : Loc.Pick("不会覆盖", "will not overwrite"), text);
            Assert.DoesNotContain(Loc.Pick("自动同步", "synced automatically"), text);
            Assert.DoesNotContain(Loc.Pick("旧版", "Older launcher"), text);
            Assert.DoesNotContain(Loc.Pick("最新", "up to date"), text);
            var missing = AppUpdateInstaller.DescribeLauncherStatus((AppUpdateInstaller.LauncherPresence.Missing, null));
            Assert.Contains(SignedUpdate.LauncherFile, missing);
            Assert.Contains(Loc.Pick("不会补装启动器", "do not install the launcher"), missing);
            Assert.DoesNotContain(Loc.Pick("自动同步", "synced automatically"), missing);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Launcher_inspection_reads_metadata_on_long_paths_without_long_paths_enabled()
    {
        var work = Directory.CreateTempSubdirectory("safehouse-launcher-long-");
        try
        {
            var shortDir = work.CreateSubdirectory("short");
            File.WriteAllText(Path.Combine(shortDir.FullName, "fixture.cs"), $$"""
                using System.Reflection;
                [assembly: AssemblyProduct("L4D2ModManager")]
                [assembly: AssemblyTitle("Safehouse Launcher")]
                [assembly: AssemblyDescription("{{SignedUpdate.LauncherProtocol}}")]
                [assembly: AssemblyFileVersion("1.0.0.0")]
                [assembly: AssemblyInformationalVersion("1.0.0")]
                class Fixture { static void Main() {} }
                """);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            using var compiler = Process.Start(new ProcessStartInfo(Path.Combine(windows, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = shortDir.FullName,
                ArgumentList = { "/nologo", "/target:winexe", "/platform:x64", "/out:" + SignedUpdate.LauncherFile, "fixture.cs" },
            })!;
            Assert.True(compiler.WaitForExit(15000));
            Assert.Equal(0, compiler.ExitCode);

            var longDir = Path.Combine(work.FullName, new string('a', 110), new string('b', 110), "app");
            Directory.CreateDirectory(longDir);
            var longPath = Path.Combine(longDir, SignedUpdate.LauncherFile);
            Assert.True(longPath.Length >= 270);
            File.Copy(Path.Combine(shortDir.FullName, SignedUpdate.LauncherFile), longPath);

            Assert.Equal("L4D2ModManager", SignedUpdate.ReadVersionInfo(longPath).ProductName);
            var local = AppUpdateInstaller.InspectLauncher(longDir);
            Assert.Equal(AppUpdateInstaller.LauncherPresence.Present, local.State);
            Assert.Equal("1.0.0", local.Version);
        }
        finally { work.Delete(recursive: true); }
    }
}
