using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private const string EmptyList352 = "\"AddonList\"\r\n{\r\n}\r\n";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Workshop352_applying_one_switch_never_accepts_an_unrelated_reactivation(bool refreshFirst, bool undo)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var disabled = File.ReadAllText(path).Replace("\"1\"", "\"0\"", StringComparison.Ordinal);
            var other = disabled.Replace("8100002.vpk\"\t\t\"0\"", "8100002.vpk\"\t\t\"1\"", StringComparison.Ordinal);
            Assert.NotEqual(disabled, other);
            try
            {
                File.WriteAllText(path, disabled);
                await vm.LoadAndIndexAsync(env.RootDir);
                if (refreshFirst)
                {
                    File.WriteAllText(path, other);
                    await vm.RefreshAllAsync();
                }
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = true;
                if (!refreshFirst) File.WriteAllText(path, other);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply);
                Assert.True(vm.CanReviewWorkshopRepair);
                if (undo)
                {
                    await vm.RevertLastApplyCommand.ExecuteAsync(null);
                    Assert.Equal(other, File.ReadAllText(path));
                }
                await vm.RefreshAllAsync();
                Assert.True(vm.HasWorkshopListNotice);
                Assert.True(vm.CanReviewWorkshopRepair);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                var actual = new AddonListReader().Read(path);
                Assert.Equal(!undo, actual.Find("workshop/8100001.vpk")!.Enabled);
                Assert.False(actual.Find("workshop/8100002.vpk")!.Enabled);
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_reorder_does_not_accept_newly_enabled_items_from_an_unseen_file()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var active = File.ReadAllText(path);
            try
            {
                File.WriteAllText(path, active.Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.SelectedMod = vm.FilteredMods.Single(m => m.WorkshopId == "8100002");
                File.WriteAllText(path, active);
                await vm.MoveSelectedModToTopCommand.ExecuteAsync(null);
                Assert.Equal(active, File.ReadAllText(path));
                Assert.False(vm.CanUndoLastApply);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_missing_is_not_disabled_and_explicit_off_survives_refresh_or_revert()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.False(vm.HasWorkshopListNotice);
                File.WriteAllText(path, EmptyList352);
                await vm.ReviewWorkshopListAfterExitAsync(CancellationToken.None);
                Assert.True(vm.HasWorkshopListNotice);
                Assert.False(vm.CanReviewWorkshopRepair);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                Assert.Equal(0, vm.EnabledModCount);
                vm.StatusFilter = "Disabled";
                Assert.Empty(vm.FilteredMods);
                vm.StatusFilter = "All";
                vm.OnlyUnlisted = true;
                Assert.Equal(2, vm.FilteredMods.Count);
                Assert.All(vm.FilteredMods, m => Assert.True(m.NeedsListChoice));
                vm.StageUnlistedModOffCommand.Execute(vm.FilteredMods[0]);
                Assert.Equal(1, vm.PendingDisableCount);
                Assert.Equal("0 → 0", vm.EnabledComparison);
                Assert.False(vm.CanReviewWorkshopRepair);
                Assert.Single(vm.PendingChanges.Items).RevertCommand.Execute(null);
                Assert.Equal(0, vm.PendingDisableCount);
                vm.DisableAllFilteredCommand.Execute(null);
                Assert.Equal(2, vm.PendingDisableCount);
                vm.FlushWorkspaceBeforeExit();
                await vm.RefreshAllAsync();
                Assert.Equal(2, vm.PendingDisableCount);
                Assert.All(vm.FilteredMods, m => Assert.True(m.IsModified && !m.DraftEnabled));
                vm.DiscardDraftCommand.Execute(null);
                Assert.Equal(0, vm.PendingChangeCount);
                Assert.True(vm.CanReviewWorkshopRepair);
                Assert.Equal(EmptyList352, File.ReadAllText(path));
                vm.DismissWorkshopListNoticeCommand.Execute(null);
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_cancel_active_game_and_concurrent_changes_keep_the_list_intact()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Cancel) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var previous = vm.CurrentLanguage;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, EmptyList352);
                await vm.RefreshAllAsync();
                vm.IsGameRunning = true;
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(0, dialog.Count);
                vm.IsGameRunning = false;
                await Language(vm, "zh-CN");
                Assert.Contains("未列出 2", vm.WorkshopListNotice);
                await Language(vm, "en-US");
                EnglishOnly(vm.WorkshopListNotice);
                Assert.Contains("unlisted", vm.WorkshopListNotice);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Equal(EmptyList352, File.ReadAllText(path));
                dialog.Respond = () =>
                {
                    File.AppendAllText(path, "// external edit");
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(EmptyList352 + "// external edit", File.ReadAllText(path));
                Assert.False(vm.CanUndoLastApply);
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_manual_reordering_stands_until_the_game_reorders_again()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                var initial = File.ReadAllBytes(path);
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.SelectedMod = vm.FilteredMods.Single(m => m.WorkshopId == "8100002");
                await vm.MoveSelectedModToTopCommand.ExecuteAsync(null);
                var confirmed = File.ReadAllBytes(path);
                Assert.NotEqual(initial, confirmed);
                Assert.False(vm.HasWorkshopListNotice);
                File.WriteAllBytes(path, initial);
                await vm.ReviewWorkshopListAfterExitAsync(CancellationToken.None);
                Assert.True(vm.HasWorkshopListNotice);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(confirmed, File.ReadAllBytes(path));
                Assert.True(vm.CanUndoLastApply);
                Assert.False(vm.HasWorkshopListNotice);
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(initial, File.ReadAllBytes(path));
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_equal_counts_require_a_choice_and_accepting_does_not_touch_the_game()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Secondary) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var enabled = File.ReadAllText(path);
            try
            {
                File.WriteAllText(path, enabled.Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, enabled);
                await vm.ReviewWorkshopListAfterExitAsync(CancellationToken.None);
                Assert.True(vm.HasWorkshopListNotice);
                Assert.False(vm.CanReviewWorkshopRepair);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                Assert.Contains("2", vm.WorkshopListNotice);
                var stamp = File.GetLastWriteTimeUtc(path);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Equal(enabled, File.ReadAllText(path));
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
                Assert.False(vm.HasWorkshopListNotice);
                Assert.False(vm.CanUndoLastApply);
                await vm.RefreshAllAsync();
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Workshop352_confirmed_repair_and_undo_match_the_reviewed_bytes()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, EmptyList352);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply, vm.ToastMessage);
                Assert.False(vm.HasWorkshopListNotice);
                Assert.Equal(2, vm.EnabledModCount);
                var document = new AddonListReader().Read(path);
                Assert.Equal(2, document.Entries.Count);
                Assert.All(document.Entries, e => Assert.True(e.Enabled));
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(EmptyList352, File.ReadAllText(path));
                Assert.True(vm.HasWorkshopListNotice);
                vm.DisableAllFilteredCommand.Execute(null);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var disabled = new AddonListReader().Read(path);
                Assert.Equal(2, disabled.Entries.Count);
                Assert.All(disabled.Entries, e => Assert.False(e.Enabled));
                Assert.False(vm.HasPendingChanges);
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
