using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class SafeLaunchTests
{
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
}
