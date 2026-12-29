using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class TestMenuRecovery : IGameMenuRecovery
    {
        public RunningMenuSession? Session { get; set; } = new(93, 1092, (IntPtr)471, @"C:\Games\left4dead2.exe");
        public int Requests { get; private set; }
        public RunningMenuSession? Inspect(GameInstallation installation) => Session;
        public Task<bool> RequestAsync(GameInstallation installation, RunningMenuSession reviewed)
        {
            Requests++;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public void Menu352_launch_message_updates_on_delayed_detection_and_never_hides_an_unrelated_message()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var args = vm.CustomLaunchArguments;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                await vm.LaunchGameCommand.ExecuteAsync(null);
                vm.ObserveGameLaunch(System.Environment.TickCount64 + 50000);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                vm.ObserveRunningCopy(matches: true);
                Assert.Equal(Tone.Ok, vm.ToastTone);
                vm.IsGameRunning = false;
                Assert.False(vm.HasToast);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                vm.ObserveGameLaunch(System.Environment.TickCount64 + 50000);
                vm.ShowToast("different message", "warning");
                vm.ObserveRunningCopy(matches: true);
                vm.IsGameRunning = false;
                Assert.Equal("different message", vm.ToastMessage);
            }
            finally { vm.CustomLaunchArguments = args; vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Menu352_confirm_cancel_recovery_only_when_game_is_running_keeps_workspace_and_list_unchanged()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var fake = new TestMenuRecovery();
            vm.MenuRecovery = fake;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var config = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.RestoreGameMenuCommand.ExecuteAsync(null);
                Assert.Equal(0, dialog.Count);
                vm.IsGameRunning = true;
                await vm.RestoreGameMenuCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Equal(0, fake.Requests);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.RestoreGameMenuCommand.ExecuteAsync(null);
                Assert.Equal(1, fake.Requests);
                Assert.True(vm.HasToast);
                vm.IsGameRunning = false;
                Assert.False(vm.HasToast);
                Assert.False(vm.HasPendingChanges);
                Assert.False(vm.CanUndoLastApply);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(config, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("identity")]
    [InlineData("window")]
    [InlineData("other")]
    [InlineData("missing")]
    public void Menu352_rechecks_pid_start_window_and_installation_after_confirmation(string change)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var fake = new TestMenuRecovery();
            vm.MenuRecovery = fake;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.IsGameRunning = true;
                if (change == "missing") fake.Session = null;
                dialog.Respond = () =>
                {
                    switch (change)
                    {
                        case "exit": vm.IsGameRunning = false; break;
                        case "identity": fake.Session = fake.Session! with { StartedUtc = 92345 }; break;
                        case "window": fake.Session = fake.Session! with { Window = (IntPtr)885 }; break;
                        case "other": fake.Session = fake.Session! with { Executable = @"D:\other\left4dead2.exe" }; break;
                    }
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.RestoreGameMenuCommand.ExecuteAsync(null);
                Assert.Equal(change == "missing" ? 0 : 1, dialog.Count);
                Assert.Equal(0, fake.Requests);
                Assert.False(vm.IsBusy);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Menu352_accepts_only_the_registered_550_game_and_fixed_menu_request()
    {
        const string dir = @"D:\Games\steamapps\common\Left 4 Dead 2";
        const string exe = dir + @"\left4dead2.exe";
        var app = new AppManifest { Path = @"D:\Games\steamapps\appmanifest_550.acf", AppId = "550", InstallDir = "Left 4 Dead 2" };
        Assert.True(GameMenuRecovery.MatchesSteamInstallation(@"D:\Games", app, dir, exe));
        Assert.False(GameMenuRecovery.MatchesSteamInstallation(@"D:\Games", app with { AppId = "500" }, dir, exe));
        Assert.False(GameMenuRecovery.MatchesSteamInstallation(@"D:\Games", app with { InstallDir = @"..\fake" }, dir, exe));
        Assert.False(GameMenuRecovery.MatchesSteamInstallation(@"D:\Games", null, dir, exe));
        Assert.False(GameMenuRecovery.MatchesSteamInstallation(@"C:\Games", app, dir, exe));
        Assert.False(GameMenuRecovery.MatchesSteamInstallation(@"D:\Games", app, dir, dir + @"\mods\left4dead2.exe"));
        var info = GameMenuRecovery.CreateRequest(new(75, 900, (IntPtr)12, exe));
        Assert.Equal(exe, info.FileName);
        Assert.Equal(dir, info.WorkingDirectory);
        Assert.False(info.UseShellExecute);
        Assert.Equal(["-steam", "-hijack", "+gameui_activate"], info.ArgumentList.ToArray());
    }
}
