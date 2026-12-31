using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Desktop;
using L4D2Mods.Desktop.Views.Shell;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Configuration;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Gbk_chinese_addonlist_loads_without_deadlock_and_allows_account_review_and_apply()
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Primary) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                // Write a real-world GBK (CP936) addonlist.txt with Chinese comment + both workshop mods enabled.
                var gbkComment = new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }; // “中文”
                var raw = Encoding.ASCII.GetBytes("\"AddonList\"\r\n{\r\n\t// ")
                    .Concat(gbkComment)
                    .Concat(Encoding.ASCII.GetBytes("\r\n\t\"workshop\\8100001.vpk\"\t\t\"1\"\r\n\t\"workshop\\8100002.vpk\"\t\t\"1\"\r\n}\r\n"))
                    .ToArray();
                File.WriteAllBytes(path, raw);

                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.False(vm.HasAddonListProblem);
                Assert.True(vm.ShowAccountNotice);
                Assert.True(vm.ShowAccountReviewLockInDock);
                Assert.False(vm.CanLaunchGame);
                Assert.Equal(2, vm.EnabledModCount);

                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.NeedsAccountReview);
                Assert.True(vm.CanLaunchGame);

                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.EnabledModCount);

                // GBK comment bytes must survive intact.
                var afterBytes = File.ReadAllBytes(path);
                Assert.True(afterBytes.AsSpan().IndexOf(gbkComment) >= 0);
                Assert.Null(new AddonListReader().Read(path).Problem);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Duplicate_key_addonlist_offers_repair_action_and_chains_into_account_review()
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var dialog = new PatchDialog { Respond = () => Task.FromResult(ConfirmResult.Primary) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                const string duplicate = "\"AddonList\"\r\n{\r\n\t\"workshop\\8100001.vpk\"\t\t\"1\"\r\n\t\"workshop\\8100002.vpk\"\t\t\"1\"\r\n\t\"workshop\\8100001.vpk\"\t\t\"0\"\r\n}\r\n";
                File.WriteAllText(path, duplicate, new UTF8Encoding(false));

                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.HasAddonListProblem);
                Assert.True(vm.NeedsAccountReview);
                Assert.False(vm.CanLaunchGame);
                Assert.Contains("核对账号配置", vm.LaunchGameToolTip);

                var l4d2Cap = vm.Capabilities.Single(c => c.Code == "L4D2");
                Assert.True(l4d2Cap.HasAction);
                Assert.Same(vm.RepairAddonListCommand, l4d2Cap.ActionCommand);

                // Clicking ReviewAccountCommand opens repair confirmation, backs up, repairs, refreshes, and chains into account review.
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.HasAddonListProblem);
                Assert.False(vm.NeedsAccountReview);
                Assert.True(vm.CanLaunchGame);
                Assert.Null(new AddonListReader().Read(path).Problem);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DiskEnabled);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DiskEnabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Unverified_write_access_exposes_direct_action_button_on_l4d2_capability_row()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var l4d2Cap = vm.Capabilities.Single(c => c.Code == "L4D2");
                Assert.True(l4d2Cap.HasAction);
                Assert.Same(vm.RunWriteCheckCommand, l4d2Cap.ActionCommand);

                await vm.RunWriteCheckCommand.ExecuteAsync(null);
                var afterCap = vm.Capabilities.Single(c => c.Code == "L4D2");
                Assert.True(afterCap.Usable);
                Assert.False(afterCap.HasAction);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private const string BadList = "\"AddonList\"\n{\n\"workshop\\8100001.vpk\" \"1\"\n" +
        "\"workshop\\8100002.vpk\" \"1\"\n\"workshop\\8100001.vpk\" \"0\"\n}\n";

    [Theory]
    [InlineData("readonly")]
    [InlineData("draft-lock")]
    [InlineData("switch-after-confirm")]
    [InlineData("game-start")]
    [InlineData("cancel")]
    [InlineData("reveal")]
    public void AddonRepair_guards_both_entry_points_and_preserves_pending_edits(string mode)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var next = WorkshopTestAccount(202);
            var changeAfterRead = false;
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(
                scanner: mode == "readonly" ? new SimulatedIndexFailure("storage") : null,
                dialogService: dialog, readSessionAccount: _ =>
                {
                    var observed = account;
                    if (changeAfterRead) account = next;
                    return observed;
                });
            var vm = env.ViewModel;
            try
            {
                var path = env.Installation.AddonListPath;
                File.WriteAllText(path, BadList);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.HasAddonListProblem);
                if (mode == "readonly")
                {
                    Assert.True(vm.IsReadOnlyMode);
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.Equal(0, dialog.Count);
                }
                using var held = mode == "draft-lock" ? WriteLock.TryAcquire(PersonalDraft(env, account).FilePath, "test") : null;
                if (held is not null)
                {
                    Assert.True(held.IsHeld);
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                    Assert.True(vm.HasPendingChanges);
                }
                dialog.Respond = () =>
                {
                    if (mode == "switch-after-confirm") changeAfterRead = true;
                    if (mode == "game-start") vm.IsGameRunning = true;
                    return Task.FromResult(mode switch
                    {
                        "cancel" => ConfirmResult.Cancel, "reveal" => ConfirmResult.Secondary, _ => ConfirmResult.Primary,
                    });
                };
                await vm.RepairAddonListCommand.ExecuteAsync(null);
                Assert.Equal(mode == "readonly" ? 0 : 1, dialog.Count);
                Assert.Equal(BadList, File.ReadAllText(path));
                Assert.True(vm.HasAddonListProblem);
                Assert.False(vm.CanLaunchGame);
                Assert.False(vm.IsBusy);
                if (mode == "switch-after-confirm") Assert.Same(next, account);
                if (mode == "draft-lock")
                {
                    Assert.True(vm.HasPendingChanges);
                    Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                }
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private sealed class RepairScan : ILibraryScanCoordinator
    {
        internal bool Fail { get; set; }

        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default) =>
            Fail ? throw new IOException("synthetic reload failure") :
            new IsolatedScanCoordinator(Path.Combine(request.Installation.InstallRoot, "test.db")).ScanAsync(request, cancellationToken);
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("cancel-second")]
    [InlineData("reload-failed")]
    [InlineData("readonly-after")]
    public void AddonRepair_continues_only_after_confirmed_reload(string mode)
    {
        RunOnStaAndWait(async () =>
        {
            var scanner = new RepairScan();
            var degraded = new SimulatedIndexFailure("storage") { Healthy = true };
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(
                scanner: mode == "readonly-after" ? degraded : scanner, dialogService: dialog,
                readSessionAccount: _ => WorkshopTestAccount(101));
            var vm = env.ViewModel;
            try
            {
                File.WriteAllText(env.Installation.AddonListPath, BadList);
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                dialog.Respond = () =>
                {
                    scanner.Fail = mode == "reload-failed";
                    degraded.Healthy = false;
                    return Task.FromResult(mode == "cancel-second" && dialog.Count == 2 ? ConfirmResult.Cancel : ConfirmResult.Primary);
                };
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.Equal(mode is "saved" or "cancel-second" ? 2 : 1, dialog.Count);
                Assert.Equal(mode != "saved", vm.NeedsAccountReview);
                Assert.True(vm.HasPendingChanges);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.False(vm.IsBusy);
                Assert.Null(new AddonListReader().Read(env.Installation.AddonListPath).Problem);
                if (mode == "reload-failed") Assert.Contains("未能核对刷新结果", vm.ToastMessage);
                if (mode == "readonly-after") Assert.True(vm.IsReadOnlyMode);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddonRepair_same_bytes_with_different_inventory_cannot_confirm_or_launch(bool launch)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            try
            {
                var game = env.Installation;
                var original = Path.Combine(game.AddonsRoot, "小.vpk");
                var changed = Path.Combine(game.AddonsRoot, "С.vpk");
                File.Copy(env.ModAVpkPath, original);
                var raw = "\"AddonList\"\n{\n\""u8.ToArray().Concat(Convert.FromHexString("D0A1"))
                    .Concat(".vpk\" \"1\"\n}\n"u8.ToArray()).ToArray();
                File.WriteAllBytes(game.AddonListPath, raw);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.False(vm.HasAddonListProblem);
                Assert.True(vm.NeedsAccountReview);
                if (launch)
                {
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.True(vm.CanLaunchGame);
                    File.Move(original, changed);
                    await vm.LaunchGameCommand.ExecuteAsync(null);
                    Assert.False(vm.IsLaunchPending);
                }
                else
                {
                    dialog.Respond = () =>
                    {
                        File.Move(original, changed);
                        return Task.FromResult(ConfirmResult.Primary);
                    };
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.True(vm.NeedsAccountReview);
                    Assert.False(PersonalLibrary(env, account).Read().IsCurrentOwner);
                }
                var reloaded = new AddonListReader().Read(game.AddonListPath);
                Assert.Equal("С.vpk", Assert.Single(reloaded.Entries).Key);
                Assert.Equal(raw, reloaded.RawBytes);
                Assert.Empty(env.Shell.Opened);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void AddonRepair_stacked_notices_scroll_and_leave_room_for_the_page_and_dock()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => WorkshopTestAccount(101));
            var vm = env.ViewModel;
            var lang = vm.CurrentLanguage;
            var scale = vm.FontScalePercent;
            var window = NewHiddenWindow(vm);
            try
            {
                File.WriteAllText(env.Installation.AddonListPath, BadList);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.HasAddonListProblem && vm.ShowAccountNotice);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                Assert.True(vm.ShouldShowPendingDock);
                vm.FontScaleService.Apply(140, persist: false);
                var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                var page = Assert.IsType<Grid>(window.FindName("PageHost"));
                foreach (var locale in new[] { "zh-CN", "en-US" })
                {
                    await Language(vm, locale);
                    vm.ShowToast(string.Concat(Enumerable.Repeat("Additional warning text. ", 25)), "warning");
                    vm.UpdateViewportSize(780, 520);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    root.Measure(new Size(780, 520));
                    root.Arrange(new Rect(0, 0, 780, 520));
                    root.UpdateLayout();
                    var host = Assert.Single(Visuals<ToastHost>(root));
                    var notices = Assert.Single(Visuals<ScrollViewer>(host), item => item.Name == "NoticeViewport");
                    Assert.True(notices.ScrollableHeight > 0 && notices.Focusable);
                    Assert.True(page.ActualHeight >= 200, $"Body shrank to {page.ActualHeight} in {locale}.");
                    var dock = Assert.Single(Visuals<PendingDock>(root));
                    Assert.True(page.TranslatePoint(new Point(0, page.ActualHeight), root).Y <= dock.TranslatePoint(new Point(0, 0), root).Y + 1);
                    var repair = Assert.Single(Visuals<Button>(host), b => b.Command == vm.RepairAddonListCommand);
                    Assert.True(repair.IsEnabled && repair.IsTabStop && repair.Focusable);
                    notices.ScrollToBottom();
                    root.UpdateLayout();
                    Assert.True(notices.VerticalOffset > 0);
                    repair.BringIntoView();
                    root.UpdateLayout();
                    var y = repair.TranslatePoint(new Point(0, 0), notices).Y;
                    Assert.True(y >= -1 && y + repair.ActualHeight <= notices.ActualHeight + 1);
                }
            }
            finally
            {
                vm.FontScaleService.Apply(scale, persist: false);
                await Language(vm, lang);
                window.Close();
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void AddonRepair_modal_and_delayed_tray_clicks_do_not_launch_a_game()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.CanLaunchGame);
                window.SetupTrayIcon(visible: false);
                var field = typeof(MainWindow).GetField("_trayIcon", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var icon = Assert.IsType<System.Windows.Forms.NotifyIcon>(field!.GetValue(window));
                var menu = Assert.IsType<System.Windows.Forms.ContextMenuStrip>(icon.ContextMenuStrip);
                Assert.True(menu.Items[1].Enabled);
                vm.IsProfileEditorOpen = true;
                Assert.False(menu.Items[1].Enabled);
                window.RequestShellLaunch();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Empty(env.Shell.Opened);
                Assert.False(vm.IsLaunchPending);
                vm.IsProfileEditorOpen = false;
                Assert.True(menu.Items[1].Enabled);
                vm.IsGameRunning = true;
                Assert.False(menu.Items[1].Enabled);
                window.RequestShellLaunch();
                Assert.Equal(vm.LaunchGameToolTip, vm.ToastMessage);
                Assert.Empty(env.Shell.Opened);
            }
            finally
            {
                vm.IsProfileEditorOpen = false;
                window.Close();
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void AddonRepair_long_error_list_keeps_the_page_and_actions_visible_to_an_existing_owner()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => WorkshopTestAccount(101));
            var vm = env.ViewModel;
            var lang = vm.CurrentLanguage;
            var scale = vm.FontScalePercent;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(vm.CanLaunchGame);
                var many = string.Concat(Enumerable.Repeat("\"workshop\\8100001.vpk\" \"1\"\n", 200));
                File.WriteAllText(env.Installation.AddonListPath, BadList.Replace("}\n", many + "}\n"));
                await vm.RefreshAllAsync();
                Assert.False(vm.NeedsAccountReview);
                Assert.True(vm.HasAddonListProblem);
                Assert.False(vm.CanLaunchGame);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                var window = NewHiddenWindow(vm);
                try
                {
                    var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    var page = Assert.IsType<Grid>(window.FindName("PageHost"));
                    vm.ActiveSection = "Diagnostics";
                    vm.FontScaleService.Apply(140, persist: false);
                    foreach (var locale in new[] { "zh-CN", "en-US" })
                    {
                        await Language(vm, locale);
                        vm.UpdateViewportSize(780, 520);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        root.Measure(new Size(780, 520));
                        root.Arrange(new Rect(0, 0, 780, 520));
                        root.UpdateLayout();
                        Assert.True(page.ActualHeight >= 100);
                        var button = Assert.Single(Visuals<Button>(page), b => b.Command == vm.RepairAddonListCommand);
                        Assert.True(button.IsEnabled && button.Focusable && button.IsTabStop);
                        vm.IsBusy = true;
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Assert.False(button.IsEnabled);
                        vm.IsBusy = false;
                    }
                }
                finally { vm.IsBusy = false; window.Close(); }
            }
            finally
            {
                vm.FontScaleService.Apply(scale, persist: false);
                await Language(vm, lang);
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void ReviewCycle_cleanup_then_repair_then_claim_has_an_exit_without_an_existing_owner()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => WorkshopTestAccount(101));
            var vm = env.ViewModel;
            try
            {
                var path = env.Installation.AddonListPath;
                File.WriteAllText(path, BadList);
                var original = new AddonListReader().Read(path);
                var edit = AddonListRepairService.InspectRepair(original);
                var dir = Directory.CreateDirectory(Path.Combine(env.RootDir, "appdata", "work", "journal"));
                var record = new Infrastructure.Operations.ApplyJournal
                {
                    OperationId = "pending", StartedUtc = DateTimeOffset.UtcNow, TargetPath = path,
                    Stage = Infrastructure.Operations.ApplyStage.Prepared, BeforeExists = true,
                    BeforeSha256 = original.Sha256, AfterSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(edit.RepairedBytes)),
                };
                File.WriteAllText(Path.Combine(dir.FullName, "pending.json"), System.Text.Json.JsonSerializer.Serialize(record));
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.NeedsAccountReview && vm.HasAddonListProblem && vm.HasPendingStartupRecovery);
                await vm.RecoverAllSafeStartupItemsCommand.ExecuteAsync(null);
                Assert.False(vm.HasPendingStartupRecovery);
                Assert.Equal(original.RawBytes, File.ReadAllBytes(path));
                Assert.True(vm.NeedsAccountReview && vm.HasAddonListProblem);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.NeedsAccountReview || vm.HasAddonListProblem || vm.HasPendingStartupRecovery);
                Assert.True(vm.CanLaunchGame);
                Assert.False(vm.IsBusy);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewCycle_unsubscribe_is_blocked_before_cloud_or_confirmation(bool pendingLaunch)
    {
        RunOnStaAndWait(async () =>
        {
            var client = new AccountWorkshopClient();
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(steamClient: client, dialogService: dialog,
                readSessionAccount: _ => WorkshopTestAccount(202));
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                if (!pendingLaunch)
                {
                    File.WriteAllText(env.Installation.AddonListPath, BadList);
                    await vm.RefreshAllAsync();
                }
                else vm.IsLaunchPending = true;
                Assert.False(vm.NeedsAccountReview);
                var dialogs = dialog.Count;
                var bytes = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.UnsubscribeWorkshopModCommand.ExecuteAsync(vm.FilteredMods.First(m => m.CanUnsubscribeDirectly));
                Assert.Equal(dialogs, dialog.Count);
                Assert.Equal(0, client.Starts);
                Assert.Equal(0, client.Requests);
                Assert.Equal(bytes, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
