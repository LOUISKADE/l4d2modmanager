using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static AccountWorkspaceStore PersonalLibrary(DesktopTestEnv env, AccountScope account) =>
        new(Path.Combine(env.RootDir, "appdata", "work"), account, env.Installation.InstallRoot);

    private static WorkspaceStateStore PersonalDraft(DesktopTestEnv env, AccountScope account) =>
        new(Path.Combine(PersonalLibrary(env, account).DirectoryPath, "workspace_state.json"));

    [Fact]
    public void AccountDraft_switch_before_refresh_cannot_autosave_an_edit_to_the_previous_user()
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var current = first;
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                var disk = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                var original = PersonalDraft(env, first);
                var before = original.LoadForInstallation(env.RootDir).Snapshot!;
                Assert.False(Assert.Single(before.DraftOverrides).Value);

                // A direct binding update can precede the next account monitor tick.
                current = WorkshopTestAccount(202);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                vm.FlushWorkspaceBeforeExit();
                Assert.Equal(before.ContentDigest, original.LoadForInstallation(env.RootDir).Snapshot!.ContentDigest);
                Assert.True(vm.NeedsAccountReview);
                Assert.False(vm.CanLaunchGame);

                await vm.RefreshAllAsync();
                Assert.False(vm.HasPendingChanges);
                Assert.Empty(PersonalDraft(env, current).LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides);
                current = first;
                await vm.RefreshAllAsync();
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.Equal(disk, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccountDraft_failed_staging_never_confirms_ownership_of_someone_elses_list(bool savedBefore)
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var second = WorkshopTestAccount(202);
            var current = first;
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                var disk = File.ReadAllBytes(env.Installation.AddonListPath);
                var other = PersonalLibrary(env, second);
                if (savedBefore)
                    other.Save(other.Read(), new Dictionary<string, bool>
                    {
                        ["workshop:8100001"] = false, ["workshop:8100002"] = true,
                    });
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(PersonalLibrary(env, first).Read().IsCurrentOwner);
                current = second;
                await vm.RefreshAllAsync();
                Assert.True(vm.NeedsAccountReview);
                var previous = other.Read();
                var draft = PersonalDraft(env, second);
                using (var held = WriteLock.TryAcquire(draft.FilePath, "test-held-draft"))
                {
                    Assert.True(held.IsHeld);
                    dialog.Respond = () => Task.FromResult(savedBefore ? ConfirmResult.Primary : ConfirmResult.Secondary);
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.True(vm.NeedsAccountReview);
                    Assert.False(vm.CanLaunchGame);
                    Assert.Empty(draft.LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides);
                    // A restart would rely on this persisted owner, not the in-memory banner.
                    Assert.True(PersonalLibrary(env, first).Read().IsCurrentOwner);
                    var reopened = PersonalLibrary(env, second).Read();
                    Assert.False(reopened.IsCurrentOwner);
                    Assert.Equal(previous.SavedAt, reopened.SavedAt);
                    Assert.Equal(previous.HasSavedSwitches, reopened.HasSavedSwitches);
                }
                Assert.Equal(disk, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Empty(env.Shell.Opened);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void AccountDraft_personal_off_choice_beats_an_older_on_snapshot_even_when_the_other_user_already_disabled_it()
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var current = first;
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                Assert.True(PersonalLibrary(env, first).Read().Switches["workshop:8100001"]);
                Assert.False(PersonalDraft(env, first).LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides["workshop:8100001"]);

                current = WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Secondary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(2, vm.PendingChangeCount);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(vm.HasPendingChanges);
                var disk = File.ReadAllBytes(env.Installation.AddonListPath);

                current = first;
                await vm.RefreshAllAsync();
                Assert.True(vm.NeedsAccountReview);
                Assert.All(vm.FilteredMods, mod => Assert.False(mod.DiskEnabled));
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.NeedsAccountReview);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.Equal(disk, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Empty(env.Shell.Opened);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
