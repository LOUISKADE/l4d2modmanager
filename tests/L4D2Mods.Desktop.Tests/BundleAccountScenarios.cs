using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private const string BundleName = SafehousePluginService.VpkBundlePrefix + "01.vpk";

    [Theory]
    [InlineData("original")]
    [InlineData("updated")]
    [InlineData("ineligible")]
    public void BundleF_remove_after_workshop_update_keeps_originals_and_allows_next_edit(string change)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive, vm.ToastMessage);
                if (change != "original")
                {
                    var entries = new Dictionary<string, byte[]> { ["materials/new.vtf"] = "new"u8.ToArray() };
                    if (change == "ineligible") entries["scripts/new.txt"] = "new script"u8.ToArray();
                    File.Delete(env.ModAVpkPath);
                    VpkPatchWriter.WriteVpk1(env.ModAVpkPath, entries);
                }
                var expected = File.ReadAllBytes(env.ModAVpkPath);
                await vm.RefreshAllAsync();
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(vm.IsVpkBundleActive, vm.ToastMessage);
                if (change != "original")
                    Assert.Contains("8100001.vpk", dialog.Last?.DetailText ?? "");
                Assert.False(File.Exists(Path.Combine(game.AddonsRoot, BundleName)));
                Assert.Equal(expected, File.ReadAllBytes(env.ModAVpkPath));
                var reader = new AddonListReader();
                Assert.True(reader.Read(game.AddonListPath).Find("workshop/8100001.vpk")!.Enabled);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(reader.Read(game.AddonListPath).Find("workshop/8100001.vpk")!.Enabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void BundleF_account_switch_preserves_owner_settings_and_stages_disable_without_immediate_write()
    {
        RunOnStaAndWait(async () =>
        {
            var owner = WorkshopTestAccount(101);
            var current = owner;
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var store = PersonalLibrary(env, owner);
                Assert.True(store.Read().Switches["workshop:8100001"]);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive, vm.ToastMessage);
                var saved = store.Read().Switches;
                var before = File.ReadAllBytes(game.AddonListPath);
                current = WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Secondary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                var count = vm.PendingChangeCount;
                var message = dialog.Last?.Message ?? "";
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var disk = new AddonListReader().Read(game.AddonListPath);
                Assert.True(saved["workshop:8100001"]);
                Assert.True(saved["workshop:8100002"]);
                Assert.True(message.Contains("合包") || message.Contains("bundle", StringComparison.OrdinalIgnoreCase), message);
                Assert.Equal(1, count);
                Assert.False(disk.Find(BundleName)!.Enabled);
                Assert.False(vm.IsVpkBundleActive);
                Assert.True(vm.HasVpkBundleFiles);
                Assert.False(PersonalLibrary(env, current).Read().Switches["workshop:8100001"]);

                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(vm.IsVpkBundleActive);
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(vm.HasVpkBundleFiles, vm.ToastMessage);
                Assert.False(new AddonListReader().Read(game.AddonListPath).Find("workshop/8100001.vpk")!.Enabled);
                current = owner;
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(2, vm.PendingChangeCount);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var after = new AddonListReader().Read(game.AddonListPath);
                Assert.True(after.Find("workshop/8100001.vpk")!.Enabled);
                Assert.True(after.Find("workshop/8100002.vpk")!.Enabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("original-replaced")]
    [InlineData("list-edited")]
    public void BundleF_declined_or_stale_unpack_preserves_state_then_retries(string scenario)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var game = env.Installation;
            var output = Path.Combine(game.AddonsRoot, BundleName);
            var source = env.ModAVpkPath;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                var oldOutput = File.ReadAllBytes(output);
                var list = File.ReadAllText(game.AddonListPath);
                File.Delete(source);
                VpkPatchWriter.WriteVpk1(source, new Dictionary<string, byte[]> { ["scripts/new.txt"] = "update"u8.ToArray() });
                var expected = File.ReadAllBytes(source);
                dialog.Respond = () =>
                {
                    if (scenario == "cancel") return Task.FromResult(ConfirmResult.Cancel);
                    if (scenario == "original-replaced")
                    {
                        File.Move(source, source + ".previous");
                        File.WriteAllBytes(source, expected);
                    }
                    else
                    {
                        list += "// external edit\n";
                        File.WriteAllText(game.AddonListPath, list);
                    }
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(vm.IsBusy);
                Assert.Equal(oldOutput, File.ReadAllBytes(output));
                Assert.Equal(list, File.ReadAllText(game.AddonListPath));
                Assert.Equal(expected, File.ReadAllBytes(source));
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(File.Exists(output), vm.ToastMessage);
                Assert.Equal(expected, File.ReadAllBytes(source));
                Assert.True(new AddonListReader().Read(game.AddonListPath).Find("workshop/8100001.vpk")!.Enabled);
                if (scenario == "list-edited") Assert.Contains("external edit", File.ReadAllText(game.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void BundleF_profile_snapshot_uses_members_and_a_mixed_profile_disables_the_bundle()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive, vm.ToastMessage);
                var before = File.ReadAllBytes(game.AddonListPath);
                vm.QuickSnapshotCurrentProfileCommand.Execute(null);
                var snapshot = Assert.Single(vm.Profiles);
                Assert.Equal(2, snapshot.States.Count);
                Assert.All(snapshot.States.Values, Assert.True);
                Assert.Equal(0, Assert.Single(vm.ProfileCards).DiffCountFromDisk);
                await vm.LoadProfileToDraftCommand.ExecuteAsync(snapshot);
                Assert.False(vm.HasPendingChanges);
                await vm.LoadProfileToDraftCommand.ExecuteAsync(OneItemLoadout());
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                Assert.Equal(2, vm.PendingChangeCount);
                Assert.False(vm.PendingProfileDiverged);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var list = new AddonListReader().Read(game.AddonListPath);
                Assert.False(list.Find(BundleName)!.Enabled);
                Assert.True(list.Find("workshop/8100001.vpk")!.Enabled);
                Assert.False(list.Find("workshop/8100002.vpk")!.Enabled);
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                list = new AddonListReader().Read(game.AddonListPath);
                Assert.True(list.Find("workshop/8100001.vpk")!.Enabled);
                Assert.False(list.Find("workshop/8100002.vpk")!.Enabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void BundleF_saved_mixed_switches_use_originals_after_refresh_and_return()
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var second = WorkshopTestAccount(202);
            var current = first;
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => current);
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                var saved = PersonalLibrary(env, second);
                saved.Save(saved.Read(), new Dictionary<string, bool>
                {
                    ["workshop:8100001"] = true, ["workshop:8100002"] = false,
                });
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive);
                current = second;
                await vm.RefreshAllAsync();
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                await vm.RefreshAllAsync();
                Assert.Equal(2, vm.PendingChangeCount);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var list = new AddonListReader().Read(game.AddonListPath);
                Assert.False(list.Find(BundleName)!.Enabled);
                Assert.True(list.Find("workshop/8100001.vpk")!.Enabled);
                Assert.False(list.Find("workshop/8100002.vpk")!.Enabled);
                current = first;
                await vm.RefreshAllAsync();
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.PendingChangeCount);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive, vm.ToastMessage);
                Assert.False(saved.Read().Switches["workshop:8100002"]);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void BundleF_rebuild_cannot_silently_enable_a_changed_script_mod_when_two_others_still_fit()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                var third = Path.Combine(game.WorkshopAddonsRoot, "8100003.vpk");
                VpkPatchWriter.WriteVpk1(third, new Dictionary<string, byte[]> { ["sound/new.wav"] = "sound"u8.ToArray() });
                var text = File.ReadAllText(game.AddonListPath).Replace("}", "\"workshop\\8100003.vpk\" \"1\"\r\n}");
                File.WriteAllText(game.AddonListPath, text);
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(vm.IsVpkBundleActive);
                var before = File.ReadAllBytes(game.AddonListPath);
                File.Delete(third);
                VpkPatchWriter.WriteVpk1(third, new Dictionary<string, byte[]> { ["scripts/new.txt"] = "script"u8.ToArray() });
                await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                await vm.RemoveVpkBundlesCommand.ExecuteAsync(null);
                Assert.False(vm.IsVpkBundleActive, vm.ToastMessage);
                Assert.True(new AddonListReader().Read(game.AddonListPath).Find("workshop/8100003.vpk")!.Enabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BundleF_reopen_with_pending_account_choices_blocks_conversion_until_apply(bool proxy)
    {
        RunOnStaAndWait(async () =>
        {
            var owner = WorkshopTestAccount(101);
            var next = WorkshopTestAccount(202);
            var current = owner;
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var game = env.Installation;
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(game.InstallRoot);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                if (proxy) await vm.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                else await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.True(proxy ? vm.IsLocalStagingActive : vm.IsVpkBundleActive);
                current = next;
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Secondary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(proxy ? 2 : 1, vm.PendingChangeCount);
            }
            finally { vm.ShutdownOnExit(); }

            var work = Path.Combine(env.RootDir, "appdata", "work");
            var shared = Path.Combine(game.AddonsRoot, proxy ? "_lm_8100001.vpk" : BundleName);
            var before = File.ReadAllBytes(game.AddonListPath);
            var reopened = new MainViewModel(null,
                detectGame: _ => new GameDetectionResult
                {
                    Preferred = game, Candidates = [game], Diagnostics = [], Account = current, SteamRoot = env.RootDir,
                    GameRunState = GameRunState.NotRunning,
                },
                watchController: new NoOpWatchController(),
                workDirectory: work,
                scanCoordinator: new IsolatedScanCoordinator(Path.Combine(env.RootDir, "appdata", "catalog.db")),
                activityLog: new InMemoryActivityLog(),
                dialogService: new AutoConfirmDialogService(),
                shellService: env.Shell,
                readSessionAccount: _ => current,
                fetchWorkshopMetadata: (_, _) => Task.FromResult(new WorkshopSyncResult
                {
                    NetworkSucceeded = true, Requested = 0, UpdatedCount = 0,
                    Items = new Dictionary<string, WorkshopItemMetadata>(),
                }));
            try
            {
                await reopened.LoadAndIndexAsync(game.InstallRoot);
                Assert.Equal(proxy ? 2 : 1, reopened.PendingChangeCount);
                var remove = proxy ? reopened.DisableLocalStagingPluginCommand : reopened.RemoveVpkBundlesCommand;
                await remove.ExecuteAsync(null);
                var account = PersonalLibrary(env, current).Read();
                var disk = new AddonListReader().Read(game.AddonListPath);
                Assert.True(before.SequenceEqual(File.ReadAllBytes(game.AddonListPath)),
                    $"saved={account.Switches.GetValueOrDefault("workshop:8100001")}, original={disk.Find("workshop/8100001.vpk")?.Enabled}, pending={reopened.PendingChangeCount}");
                Assert.False(account.HasSavedSwitches);
                Assert.True(File.Exists(shared));
                Assert.Equal(Tone.Pending, reopened.ToastTone);
                if (proxy) await reopened.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                else await reopened.BuildVpkBundlesCommand.ExecuteAsync(null);
                Assert.Equal(Tone.Pending, reopened.ToastTone);
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                await reopened.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(reopened.HasPendingChanges);
                await remove.ExecuteAsync(null);
                Assert.False(File.Exists(shared), reopened.ToastMessage);
                Assert.False(new AddonListReader().Read(game.AddonListPath).Find("workshop/8100001.vpk")!.Enabled);
                Assert.False(PersonalLibrary(env, current).Read().Switches["workshop:8100001"]);
                Assert.True(PersonalLibrary(env, owner).Read().Switches["workshop:8100001"]);
            }
            finally { reopened.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BundleF_conversion_rechecks_for_a_new_edit_after_the_confirmation(bool proxy)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                await vm.LoadAndIndexAsync(game.InstallRoot);
                if (proxy) await vm.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                else await vm.BuildVpkBundlesCommand.ExecuteAsync(null);
                var before = File.ReadAllBytes(game.AddonListPath);
                var member = vm.FilteredMods.Single(m => m.StableKey == "workshop:8100002");
                File.Delete(env.ModAVpkPath);
                if (!proxy)
                    VpkPatchWriter.WriteVpk1(env.ModAVpkPath, new Dictionary<string, byte[]> { ["scripts/change.txt"] = [1] });
                dialog.Respond = () =>
                {
                    member.DraftEnabled = true;
                    return Task.FromResult(ConfirmResult.Primary);
                };
                var remove = proxy ? vm.DisableLocalStagingPluginCommand : vm.RemoveVpkBundlesCommand;
                await remove.ExecuteAsync(null);
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.True(vm.HasPendingChanges);
                Assert.True(member.DraftEnabled);
                vm.DiscardDraftCommand.Execute(null);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await remove.ExecuteAsync(null);
                Assert.False(proxy ? vm.IsLocalStagingActive : vm.IsVpkBundleActive, vm.ToastMessage);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
