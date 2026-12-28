using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static ModProfile OneItemLoadout() => new()
    {
        Id = "single", Name = "Single",
        States = new Dictionary<string, bool> { ["workshop/8100001.vpk"] = true },
    };

    [Fact]
    public void Launch352_only_a_single_verified_process_can_own_this_librarys_exit_report()
    {
        var root = Path.Combine(Path.GetTempPath(), "library1");
        var local = new DetectedGameProcess
        {
            Pid = 10, ProcessName = GameProbe.GameProcessName, Liveness = GameProcessLiveness.Alive,
            MatchesInstallRoot = true, ExecutablePath = Path.Combine(root, "left4dead2.exe"),
        };
        var other = local with { Pid = 11, MatchesInstallRoot = false, ExecutablePath = Path.Combine(root + "-other", "left4dead2.exe") };
        static GameProcessProbeResult Probe(params DetectedGameProcess[] processes) => new() { Processes = processes };
        Assert.True(MainViewModel.IsSelectedGameSession(root, 10, Probe(local, other with { Liveness = GameProcessLiveness.ZombieExited })));
        foreach (var snapshot in new[] { Probe(other), Probe(local, other), Probe(local with { ExecutablePath = null }),
            Probe(local with { ExecutablePath = Path.Combine(root, "other", "left4dead2.exe") }),
            Probe(local with { Liveness = GameProcessLiveness.AccessDeniedFallbackAlive }) })
        {
            Assert.True(snapshot.IsRunning);
            Assert.False(MainViewModel.IsSelectedGameSession(root, 10, snapshot));
        }
        Assert.False(MainViewModel.IsSelectedGameSession(root, 11, Probe(local)));
        Assert.False(MainViewModel.IsSelectedGameSession(null, 10, Probe(local)));
    }

    private sealed class FailingRefreshAfterWrite : ILibraryScanCoordinator
    {
        private int _runs;
        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
        {
            if (++_runs == 2) throw new IOException("Simulated refresh failure");
            return new LibraryScanCoordinator().ScanAsync(request with
            {
                DatabasePath = Path.Combine(request.Installation.InstallRoot, "launch.db"),
            }, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Launch352_failed_refresh_after_applying_keeps_the_backup_and_stops_before_steam(bool loadout)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner: new FailingRefreshAfterWrite());
            var vm = env.ViewModel;
            var args = vm.CustomLaunchArguments;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                if (loadout) await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                else
                {
                    vm.FilteredMods[0].DraftEnabled = false;
                    await vm.LaunchGameCommand.ExecuteAsync(null);
                }
                Assert.NotEqual(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.True(vm.CanUndoLastApply);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.Empty(env.Shell.Opened);
                Assert.False(vm.IsLaunchPending);
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.CustomLaunchArguments = args; vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("load")]
    [InlineData("switch")]
    [InlineData("apply")]
    public void Launch352_cancelling_a_profile_replacement_keeps_the_current_draft(string route)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.FilteredMods.Single(m => m.StableKey == "workshop:8100001").DraftEnabled = false;
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                var draft = vm.FilteredMods.ToDictionary(m => m.StableKey, m => m.DraftEnabled);
                var loadout = OneItemLoadout();
                switch (route)
                {
                    case "load": await vm.LoadProfileToDraftCommand.ExecuteAsync(loadout); break;
                    case "switch": await vm.SwitchProfileToDraftCommand.ExecuteAsync(loadout); break;
                    case "apply": await vm.ApplyProfileDirectlyCommand.ExecuteAsync(loadout); break;
                }
                Assert.Equal(1, dialog.Count);
                Assert.True(vm.HasPendingChanges);
                Assert.Null(vm.PendingProfile);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.All(vm.FilteredMods, m => Assert.Equal(draft[m.StableKey], m.DraftEnabled));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("-conclearlog", false)]
    [InlineData("+map c1m1_hotel single", false)]
    [InlineData("", true)]
    public void Launch352_loadout_play_reviews_options_and_replacing_a_draft_before_changes(string args, bool existingDraft)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = args;
                if (existingDraft) vm.FilteredMods.Single(m => m.StableKey == "workshop:8100001").DraftEnabled = false;
                var draft = vm.FilteredMods.ToDictionary(m => m.StableKey, m => m.DraftEnabled);
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                var log = Path.Combine(env.Installation.GameDataRoot, "console.log");
                File.WriteAllText(log, "history");
                await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                Assert.Equal(1, dialog.Count);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Equal("history", File.ReadAllText(log));
                Assert.Equal(existingDraft, vm.HasPendingChanges);
                Assert.All(vm.FilteredMods, m => Assert.Equal(draft[m.StableKey], m.DraftEnabled));
                Assert.Null(vm.PendingProfile);
                Assert.Empty(env.Shell.Opened);
                Assert.False(vm.IsLaunchPending);
            }
            finally { vm.CustomLaunchArguments = saved; vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Launch352_ambiguous_steam_installation_prompts_before_changing_the_selected_copy(bool playLoadout)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, secondInstallation: true);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                if (playLoadout) await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                else await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.False(vm.HasPendingChanges);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                if (playLoadout) await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                else await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.True(vm.IsLaunchPending);
                Assert.Single(env.Shell.Opened);
                Assert.Equal(playLoadout, vm.CanUndoLastApply);
            }
            finally { vm.CustomLaunchArguments = saved; vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false, "zh-CN")]
    [InlineData(true, "en-US")]
    public void Launch352_unresolved_order_requires_confirmation_after_dismissal(bool profile, string language)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            var previous = vm.CurrentLanguage;
            var path = env.Installation.AddonListPath;
            try
            {
                await Language(vm, language);
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                var reordered = "\"AddonList\"\r\n{\r\n\t\"workshop\\8100002.vpk\"\t\t\"1\"\r\n\t\"workshop\\8100001.vpk\"\t\t\"1\"\r\n}\r\n";
                File.WriteAllText(path, reordered);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                vm.DismissWorkshopListNoticeCommand.Execute(null);
                if (profile) await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                else await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Contains(language == "zh-CN" ? "顺序" : "order", dialog.Last!.Message);
                Assert.Equal(ConfirmDefaultFocus.Cancel, dialog.Last.EffectiveDefaultFocus);
                Assert.Empty(env.Shell.Opened);
                Assert.False(vm.IsLaunchPending);
                Assert.False(vm.HasPendingChanges);
                Assert.False(vm.CanUndoLastApply);
                Assert.Equal(reordered, File.ReadAllText(path));
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Single(env.Shell.Opened);
                Assert.Equal(2, dialog.Count);
                Assert.Equal(reordered, File.ReadAllText(path));
            }
            finally { vm.CustomLaunchArguments = saved; await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Launch352_new_activations_must_be_reviewed_even_if_the_banner_was_dismissed()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            var path = env.Installation.AddonListPath;
            try
            {
                var active = File.ReadAllText(path);
                File.WriteAllText(path, active.Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                File.WriteAllText(path, active);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                vm.DismissWorkshopListNoticeCommand.Execute(null);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(1, dialog.Count);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Single(env.Shell.Opened);
                Assert.True(vm.IsLaunchPending);
                Assert.Equal(active, File.ReadAllText(path));
                Assert.False(vm.CanUndoLastApply);
            }
            finally { vm.CustomLaunchArguments = saved; vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Launch352_external_change_during_confirmation_cancels_launch_before_any_draft_write(bool profile)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            var path = env.Installation.AddonListPath;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = profile ? "-conclearlog" : "";
                var other = File.ReadAllText(path).Replace("8100001.vpk\"\t\t\"1\"", "8100001.vpk\"\t\t\"0\"", StringComparison.Ordinal);
                dialog.Respond = () =>
                {
                    File.WriteAllText(path, other);
                    return Task.FromResult(ConfirmResult.Primary);
                };
                if (profile) await vm.PlayWithProfileCommand.ExecuteAsync(OneItemLoadout());
                else
                {
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                    await vm.LaunchGameCommand.ExecuteAsync(null);
                }
                Assert.Equal(1, dialog.Count);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(other, File.ReadAllText(path));
                Assert.False(vm.CanUndoLastApply);
                Assert.Equal(!profile, vm.HasPendingChanges);
            }
            finally { vm.CustomLaunchArguments = saved; vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Launch352_options_changing_during_draft_confirmation_prevent_both_write_and_start()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var saved = vm.CustomLaunchArguments;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.CustomLaunchArguments = "";
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                vm.FilteredMods[0].DraftEnabled = false;
                dialog.Respond = () =>
                {
                    vm.CustomLaunchArguments = "-conclearlog";
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.True(vm.HasPendingChanges);
            }
            finally { vm.CustomLaunchArguments = saved; vm.ShutdownOnExit(); }
        });
    }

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
