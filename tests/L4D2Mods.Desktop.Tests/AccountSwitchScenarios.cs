using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccountSwitch_returns_to_personal_switches_only_as_a_reviewed_draft(bool offline)
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                var original = File.ReadAllBytes(path);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.ShowAccountNotice);
                Assert.False(vm.CanLaunchGame);
                Assert.DoesNotContain(current.SteamId64!, vm.AccountDetails);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Cancel);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(ConfirmDefaultFocus.Cancel, dialog.Last!.EffectiveDefaultFocus);
                Assert.True(vm.NeedsAccountReview);
                Assert.False(vm.HasPendingChanges);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.NeedsAccountReview);
                Assert.Equal(original, File.ReadAllBytes(path));
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply);
                var appliedA = File.ReadAllBytes(path);
                Assert.NotEqual(original, appliedA);

                current = offline ? AccountScope.Unknown("signed out") : WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                Assert.False(vm.CanUndoLastApply);
                Assert.Equal(!offline, vm.CanUseAccountSubscriptions);
                Assert.True(vm.NeedsAccountReview);
                Assert.Equal(appliedA, File.ReadAllBytes(path));
                dialog.Respond = () => Task.FromResult(ConfirmResult.Secondary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.Equal(appliedA, File.ReadAllBytes(path));
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var appliedB = File.ReadAllBytes(path);
                Assert.NotEqual(appliedA, appliedB);
                current = WorkshopTestAccount(101);
                await vm.RefreshAllAsync();
                Assert.True(vm.ShowAccountNotice);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(appliedB, File.ReadAllBytes(path));
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.Empty(env.Shell.Opened);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.Equal(appliedA, File.ReadAllBytes(path));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AccountSwitch_missing_row_preserves_its_personal_choice_when_saving_other_switches(
        bool priorEnabled, bool applyOther)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => account);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var store = PersonalLibrary(env, account);
            const string first = "workshop:8100001";
            const string second = "workshop:8100002";
            try
            {
                var full = File.ReadAllText(path);
                if (!priorEnabled)
                    File.WriteAllText(path, full.Replace("8100001.vpk\"\t\t\"1\"", "8100001.vpk\"\t\t\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(priorEnabled, store.Read().Switches[first]);

                // The VPK stays in the same installation. Only its list entry disappears.
                var value = applyOther ? "1" : "0";
                File.WriteAllText(path, $"\"AddonList\"\r\n{{\r\n\t\"workshop\\8100002.vpk\"\t\t\"{value}\"\r\n}}\r\n");
                var partial = File.ReadAllBytes(path);
                await vm.RefreshAllAsync();
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").IsUnlisted);
                if (applyOther)
                {
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                    await vm.ApplyDraftCommand.ExecuteAsync(null);
                }
                else
                {
                    await vm.SaveAccountSwitchesCommand.ExecuteAsync(null);
                    Assert.Equal(partial, File.ReadAllBytes(path));
                }
                var saved = store.Read().Switches;
                Assert.Equal(priorEnabled, saved[first]);
                Assert.False(saved[second]);
                Assert.Null(new AddonListReader().Read(path).Find("workshop/8100001.vpk"));

                File.WriteAllText(path, full);
                await vm.RefreshAllAsync();
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(priorEnabled, vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.Equal(full, File.ReadAllText(path));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void AccountSwitch_missing_row_does_not_borrow_another_account_or_replace_a_concurrent_save()
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            var store = PersonalLibrary(env, account);
            var other = PersonalLibrary(env, WorkshopTestAccount(202));
            const string first = "workshop:8100001";
            const string second = "workshop:8100002";
            try
            {
                other.Save(other.Read(), new Dictionary<string, bool> { [first] = true });
                var path = env.Installation.AddonListPath;
                File.WriteAllText(path, "\"AddonList\"\r\n{\r\n\t\"workshop\\8100002.vpk\"\t\t\"1\"\r\n}\r\n");
                var disk = File.ReadAllBytes(path);
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.SaveAccountSwitchesCommand.ExecuteAsync(null);
                Assert.Equal(second, Assert.Single(store.Read().Switches).Key);
                Assert.True(other.Read().Switches[first]);

                dialog.Respond = () =>
                {
                    store.Save(store.Read(), new Dictionary<string, bool> { [first] = true, [second] = false });
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.SaveAccountSwitchesCommand.ExecuteAsync(null);
                Assert.True(vm.NeedsAccountReview);
                var winner = store.Read().Switches;
                Assert.True(winner[first]);
                Assert.False(winner[second]);
                Assert.Equal(disk, File.ReadAllBytes(path));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("write")]
    [InlineData("launch")]
    [InlineData("modal")]
    public void AccountSwitch_change_while_open_blocks_old_actions_and_preserves_the_original_draft(string action)
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var path = env.Installation.AddonListPath;
                var initial = File.ReadAllBytes(path);
                vm.FilteredMods.First().DraftEnabled = false;
                if (action == "modal")
                    dialog.Respond = () =>
                    {
                        current = WorkshopTestAccount(202);
                        return Task.FromResult(ConfirmResult.Primary);
                    };
                else current = WorkshopTestAccount(202);

                if (action == "write") await vm.ApplyDraftCommand.ExecuteAsync(null);
                else await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.True(vm.NeedsAccountReview);
                Assert.Empty(env.Shell.Opened);
                Assert.Equal(initial, File.ReadAllBytes(path));
                await vm.RefreshAllAsync();
                Assert.False(vm.HasPendingChanges);
                Assert.True(vm.ShowAccountNotice);
                current = WorkshopTestAccount(101);
                await vm.RefreshAllAsync();
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.Equal(initial, File.ReadAllBytes(path));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void AccountSwitch_keeps_legacy_edits_unassigned_until_explicit_copy()
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                var path = Path.Combine(env.RootDir, "appdata", "work", "workspace_state.json");
                var old = new WorkspaceStateStore(path);
                var saved = old.TrySaveForInstallation(env.RootDir, new WorkspaceStateSnapshot
                {
                    DraftOverrides = new(StringComparer.Ordinal) { ["workshop:8100001"] = false },
                }, WorkspaceBaseline.Empty);
                Assert.True(saved.Succeeded, saved.ErrorMessage);
                var previous = File.ReadAllBytes(path);
                var disk = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.HasPreviousWorkspace);
                Assert.False(vm.HasPendingChanges);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                await vm.CopyPreviousWorkspaceCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.PendingChangeCount);
                current = WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                Assert.False(vm.HasPendingChanges);
                Assert.Equal(previous, File.ReadAllBytes(path));
                Assert.Equal(disk, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void AccountSwitch_separate_start_stages_shared_override_without_removing_the_vpk()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Secondary) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => WorkshopTestAccount(202));
            var vm = env.ViewModel;
            try
            {
                var path = env.Installation.AddonListPath;
                var patch = ConflictOverrideService.PatchFileName;
                var vpk = Path.Combine(env.Installation.AddonsRoot, patch);
                VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]> { ["materials/patch.vmt"] = [42] });
                var original = File.ReadAllBytes(vpk);
                File.WriteAllText(path, File.ReadAllText(path).Replace("}", $"\"{patch}\" \"1\"\r\n}}", StringComparison.Ordinal));
                var disk = File.ReadAllBytes(path);
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(3, vm.PendingChangeCount);
                Assert.False(vm.FilteredMods.Single(m => m.AddonListKey == patch).DraftEnabled);
                Assert.Equal(disk, File.ReadAllBytes(path));
                Assert.Equal(original, File.ReadAllBytes(vpk));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AG001_unmatched_game_never_confirms_selected_installation(bool requested, bool timeout)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                if (requested) await vm.LaunchGameCommand.ExecuteAsync(null);
                if (timeout) vm.ObserveGameLaunch(Environment.TickCount64 + 50000);
                vm.IsGameRunning = true; // An initial scan can see the process before the monitor can match it.
                if (requested) Assert.NotEqual(Tone.Ok, vm.ToastTone);
                vm.ObserveRunningCopy(matches: false);
                vm.ObserveGameLaunch(Environment.TickCount64);
                Assert.False(vm.IsLaunchPending);
                Assert.True(vm.IsGameRunning);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.Contains("Steam", vm.ToastMessage);
                vm.IsGameRunning = false;
                Assert.False(vm.HasToast);
                vm.ObserveRunningCopy(matches: false);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                vm.ShowToast("other", "info");
                vm.IsGameRunning = false;
                Assert.Equal("other", vm.ToastMessage);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
