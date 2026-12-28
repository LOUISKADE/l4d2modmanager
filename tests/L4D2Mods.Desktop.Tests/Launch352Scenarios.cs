using System.IO;
using L4D2Mods.Desktop.Services;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData("+map c1m1_hotel single")]
    [InlineData("-CONCLEARLOG")]
    [InlineData("-novid \"+MaP\" c2m1_highway")]
    public void Launch352_hazardous_arguments_require_consent_before_any_draft_or_steam_action(string args)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            var debug = vm.LaunchInDebugMode;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                vm.LaunchInDebugMode = true;
                vm.CustomLaunchArguments = "";
                Assert.Contains("-condebug", vm.EffectiveLaunchArgsPreview);
                Assert.DoesNotContain("-conclearlog", vm.EffectiveLaunchArgsPreview);
                vm.CustomLaunchArguments = args;
                vm.FilteredMods[0].DraftEnabled = false;
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.True(vm.HasPendingChanges);
                Assert.False(vm.IsLaunchPending);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                vm.DiscardDraftCommand.Execute(null);
                dialog.Respond = () =>
                {
                    vm.CustomLaunchArguments = args + " -changed";
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                vm.CustomLaunchArguments = args;
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.True(vm.IsLaunchPending);
                Assert.Contains(args, Uri.UnescapeDataString(Assert.Single(env.Shell.Opened)));
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally
            {
                vm.CustomLaunchArguments = saved;
                vm.LaunchInDebugMode = debug;
                vm.ShutdownOnExit();
            }
        });
    }
}
