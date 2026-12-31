using System.IO;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EAccount_next_edit_after_cancel_or_failed_rescan_survives_exit_flush_and_refresh(bool cancel)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var paused = new PausedVerificationScanner();
            var failing = new RepairScan();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner: cancel ? paused : failing, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var item = vm.FilteredMods.Single(m => m.WorkshopId == "8100001");
                if (cancel)
                {
                    var checking = vm.VerifyLibraryIndexCommand.ExecuteAsync(null);
                    await paused.Started.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
                    vm.VerifyLibraryIndexCancelCommand.Execute(null);
                    await checking;
                }
                else
                {
                    failing.Fail = true;
                    await vm.RefreshAllAsync();
                    failing.Fail = false;
                }

                Assert.Same(item, vm.FilteredMods.Single(m => m.StableKey == item.StableKey));
                item.DraftEnabled = false;
                vm.FlushWorkspaceBeforeExit();
                var saved = PersonalDraft(env, account).LoadForInstallation(env.RootDir).Snapshot!;
                Assert.False(saved.DraftOverrides[item.StableKey]);
                await vm.RefreshAllAsync();
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.False(vm.FilteredMods.Single(m => m.StableKey == item.StableKey).DraftEnabled);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(PersonalLibrary(env, account).Read().Switches[item.StableKey]);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EAccount_locked_draft_then_switch_can_cancel_reload_and_retry_or_discard(bool retry)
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
                var original = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var firstDraft = PersonalDraft(env, first);
                using (var held = WriteLock.TryAcquire(firstDraft.FilePath, "held-personal-workspace"))
                {
                    Assert.True(held.IsHeld);
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                    Assert.True(vm.ShowWorkspaceReload);
                    Assert.False(vm.HasWorkspaceConcurrencyConflict);
                    current = second;
                    // An edit can arrive before Steam's next account-monitor tick.
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                    Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                    Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.True(vm.NeedsAccountReview);
                    Assert.Equal(1, vm.PendingChangeCount);
                    dialog.Respond = () => Task.FromResult(ConfirmResult.Cancel);
                    await vm.ReloadWorkspaceFromDiskCommand.ExecuteAsync(null);
                    Assert.Equal(ConfirmDefaultFocus.Cancel, dialog.Last!.DefaultFocus);
                    Assert.True(vm.ShowWorkspaceReload);
                    Assert.Equal(1, vm.PendingChangeCount);
                }

                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                if (retry)
                {
                    current = first;
                    await vm.RefreshAllAsync();
                    Assert.Equal(1, vm.PendingChangeCount);
                    current = second;
                    await vm.RefreshAllAsync();
                }
                else await vm.ReloadWorkspaceFromDiskCommand.ExecuteAsync(null);

                Assert.False(vm.ShowWorkspaceReload);
                Assert.False(vm.HasPendingChanges);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(PersonalLibrary(env, second).Read().IsCurrentOwner);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                vm.FlushWorkspaceBeforeExit();
                Assert.False(PersonalDraft(env, second).LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides["workshop:8100002"]);
                current = first;
                await vm.RefreshAllAsync();
                Assert.Equal(retry ? 1 : 0, vm.PendingChangeCount);
                Assert.Equal(!retry, vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_local_takeover_and_start_disabled_round_trip_as_one_workshop_switch()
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
                var library = PersonalLibrary(env, first);
                library.Save(library.Read(), new Dictionary<string, bool> { ["workshop:9999999"] = true });
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                Assert.True(vm.IsLocalStagingActive, vm.ToastMessage);
                var proxy = vm.FilteredMods.Single(m => m.AddonListKey == "_lm_8100001.vpk");
                Assert.True(proxy.DiskEnabled);
                var switches = library.Read().Switches;
                Assert.True(switches["workshop:8100001"]);
                Assert.True(switches["workshop:9999999"]);
                Assert.DoesNotContain(proxy.StableKey, switches.Keys);

                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                current = WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Secondary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.All(vm.FilteredMods, m => Assert.False(m.DraftEnabled));
                Assert.Equal(2, vm.PendingChangeCount);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(PersonalLibrary(env, current).Read().Switches["workshop:8100001"]);

                current = first;
                await vm.RefreshAllAsync();
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(vm.FilteredMods.Single(m => m.StableKey == proxy.StableKey).DraftEnabled);
                Assert.False(vm.FilteredMods.Single(m => m.StableKey == "workshop:8100001").DraftEnabled);
                Assert.Equal(2, vm.PendingChangeCount);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_imported_switch_is_remembered_when_a_different_account_changes_the_list()
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var current = first;
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var path = Path.Combine(env.RootDir, "switch.l4d2mods.json");
                var manifest = new ModPackManifest
                {
                    SchemaVersion = 2, PackId = "account-switch", Name = "Switch A off",
                    Items = [MakeWorkshopItem("8100001", "A", env.ModAVpkPath) with { Enabled = false },
                             MakeWorkshopItem("8100002", "B", env.ModBVpkPath)]
                };
                File.WriteAllText(path, JsonSerializer.Serialize(manifest, ManifestJson));
                await vm.LoadPackForImportAsync(path);
                await vm.CommitLoadedPackCommand.ExecuteAsync(null);
                Assert.True(vm.LastImportReceipt?.Committed, vm.ToastMessage);
                Assert.False(PersonalLibrary(env, first).Read().Switches["workshop:8100001"]);
                current = WorkshopTestAccount(202);
                await vm.RefreshAllAsync();
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = true;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.False(vm.HasPendingChanges);
                current = first;
                await vm.RefreshAllAsync();
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var item = vm.FilteredMods.Single(m => m.WorkshopId == "8100001");
                Assert.True(item.DiskEnabled);
                Assert.False(item.DraftEnabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private sealed class BeforeScan : ILibraryScanCoordinator
    {
        public Action? Run { get; set; }
        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
        {
            Run?.Invoke();
            return new IsolatedScanCoordinator(Path.Combine(request.Installation.InstallRoot, "test.db")).ScanAsync(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("launch")]
    [InlineData("repair")]
    public void EAccount_same_bytes_reinterpreted_between_review_and_write_or_repair_reload(string mode)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            var scanner = new BeforeScan();
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner, dialogService: dialog, readSessionAccount: _ => account);
            var vm = env.ViewModel;
            try
            {
                var game = env.Installation;
                var original = Path.Combine(game.AddonsRoot, "小.vpk");
                var changed = Path.Combine(game.AddonsRoot, "С.vpk");
                File.Copy(env.ModAVpkPath, original);
                // D0 A1 means 小 under GBK, С under UTF-8.
                var duplicate = mode == "repair" ? "\"workshop\\8100001.vpk\" \"0\"\n" : "";
                File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"С.vpk\" \"1\"\n" + duplicate +
                    "\"workshop\\8100001.vpk\" \"1\"\n\"workshop\\8100002.vpk\" \"1\"\n}\n");
                var raw = File.ReadAllBytes(game.AddonListPath);
                await vm.LoadAndIndexAsync(env.RootDir);
                if (mode == "repair")
                {
                    Assert.True(vm.HasAddonListProblem);
                    scanner.Run = () => File.Move(original, changed);
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    Assert.Single(Directory.EnumerateFiles(game.AddonsRoot, "С.vpk"));
                    Assert.False(PersonalLibrary(env, account).Read().IsCurrentOwner);
                    Assert.Equal(1, dialog.Count);
                    Assert.False(vm.CanEditAccountDraft);
                }
                else
                {
                    Assert.False(vm.HasAddonListProblem);
                    await vm.ReviewAccountCommand.ExecuteAsync(null);
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                    if (mode == "launch")
                    {
                        dialog.Respond = () =>
                        {
                            File.Move(original, changed);
                            return Task.FromResult(ConfirmResult.Primary);
                        };
                        await vm.LaunchGameCommand.ExecuteAsync(null);
                    }
                    else
                    {
                        File.Move(original, changed);
                        await vm.ApplyDraftCommand.ExecuteAsync(null);
                    }
                    Assert.True(File.Exists(changed));
                    Assert.Equal(raw, File.ReadAllBytes(game.AddonListPath));
                    Assert.Equal(1, vm.PendingChangeCount);
                    Assert.True(PersonalLibrary(env, account).Read().Switches["workshop:8100001"]);
                }
                Assert.NotNull(new AddonListReader().Read(game.AddonListPath).Find("С.vpk"));
                Assert.Empty(env.Shell.Opened);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("unlisted")]
    [InlineData("unreadable")]
    [InlineData("disable")]
    [InlineData("cleanup")]
    public void EAccount_rejected_edit_preserves_the_account_warning_and_memory(string command)
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                if (command is "unreadable" or "cleanup") File.WriteAllBytes(env.ModAVpkPath, [1, 2, 3, 4, 5]);
                if (command == "unlisted") File.WriteAllText(env.Installation.AddonListPath,
                    "\"AddonList\"\n{\n\"workshop\\8100002.vpk\" \"1\"\n}\n");
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var item = vm.FilteredMods.Single(m => m.WorkshopId == "8100001");
                if (command != "cleanup") current = WorkshopTestAccount(202);
                switch (command)
                {
                    case "batch": vm.DisableAllFilteredCommand.Execute(null); break;
                    case "unlisted":
                        Assert.True(item.NeedsListChoice);
                        vm.StageUnlistedModOffCommand.Execute(item);
                        break;
                    case "unreadable":
                        Assert.True(item.ShowDangerProblemBanner);
                        vm.StageUnreadableModOffCommand.Execute(item);
                        break;
                    case "disable": vm.StageDisableModCommand.Execute(item.StableKey); break;
                    case "cleanup":
                        dialog.Respond = () =>
                        {
                            current = WorkshopTestAccount(202);
                            return Task.FromResult(ConfirmResult.Primary);
                        };
                        await vm.CleanupBrokenPlaceholdersCommand.ExecuteAsync(null);
                        break;
                }
                Assert.False(vm.HasPendingChanges);
                Assert.True(vm.NeedsAccountReview);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.Equal(vm.AccountNotice, vm.ToastMessage);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_switch_during_scan_keeps_the_watcher_on_the_loaded_root_and_allows_a_retry()
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            var scanner = new BeforeScan { Run = () => current = WorkshopTestAccount(202) };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.Equal(GameInstallation.NormalizeInstallRoot(env.RootDir), env.Watcher.ActiveNormalizedInstallRoot);
                Assert.False(vm.CanEditAccountDraft);
                scanner.Run = null;
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(PersonalLibrary(env, current).Read().IsCurrentOwner);
                Assert.True(vm.CanEditAccountDraft);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_unverified_game_status_blocks_launch()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(gameState: GameRunState.Unknown);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.False(vm.CanLaunchGame);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                Assert.False(vm.IsLaunchPending);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_rejected_save_for_a_different_installation_stays_dirty_until_a_valid_retry()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkspaceStateStore(Path.Combine(temp.FullName, "workspace.json"));
            var coordinator = new WorkspaceAutoSaveCoordinator(store);
            var original = temp.FullName;
            var other = Path.Combine(original, "other");
            var accepted = new WorkspaceStateSnapshot { InstallRoot = original, DraftOverrides = new() { ["workshop:8100001"] = false } };
            coordinator.LoadForInstallation(original, allowAutoAttributeLegacy: false);
            Assert.False(coordinator.SaveForInstallation(other, accepted, explicitUserAction: true).Succeeded);
            Assert.True(coordinator.HasUnsavedChanges);
            Assert.Equal(WorkspacePersistenceStatus.Failed, coordinator.Status);
            Assert.False(coordinator.FlushPendingBeforeTransition(() => accepted with { InstallRoot = other })!.Succeeded);
            Assert.False(File.Exists(store.FilePath));
            Assert.True(coordinator.FlushPendingBeforeTransition(() => accepted)!.Succeeded);
            Assert.False(coordinator.HasUnsavedChanges);
            Assert.False(store.LoadForInstallation(original).Snapshot!.DraftOverrides["workshop:8100001"]);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void EAccount_discard_confirmation_cannot_drop_a_newer_edit()
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => first);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var store = PersonalDraft(env, first);
                using (var held = WriteLock.TryAcquire(store.FilePath, "locked-during-discard"))
                {
                    Assert.True(held.IsHeld);
                    vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                    dialog.Respond = () =>
                    {
                        vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                        return Task.FromResult(ConfirmResult.Primary);
                    };
                    await vm.ReloadWorkspaceFromDiskCommand.ExecuteAsync(null);
                    Assert.Equal(2, vm.PendingChangeCount);
                    Assert.True(vm.ShouldShowPendingDock);
                    Assert.True(vm.ShowWorkspaceReload);
                }
                await vm.RefreshAllAsync();
                Assert.Equal(2, vm.PendingChangeCount);
                Assert.False(vm.ShowWorkspaceReload);
                Assert.Equal(2, store.LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides.Count);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("account")]
    [InlineData("revision")]
    [InlineData("failure")]
    public void EAccount_takeover_cannot_record_switches_after_a_changed_or_failed_reload(string scenario)
    {
        RunOnStaAndWait(async () =>
        {
            var first = WorkshopTestAccount(101);
            var current = first;
            var scanner = new BeforeScan();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var store = PersonalLibrary(env, first);
                var previous = store.Read();
                scanner.Run = () =>
                {
                    if (scenario == "account") current = WorkshopTestAccount(202);
                    else if (scenario == "failure") throw new IOException("test scan failed");
                    else store.Save(previous, new Dictionary<string, bool> { ["workshop:8100001"] = false });
                };
                await vm.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                Assert.True(File.Exists(Path.Combine(env.Installation.AddonsRoot, "_lm_8100001.vpk")));
                Assert.False(vm.IsBusy);
                Assert.False(vm.CanEditAccountDraft);
                if (scenario == "revision") Assert.False(store.Read().Switches["workshop:8100001"]);
                else Assert.Equal(previous.SavedAt, store.Read().SavedAt);
                Assert.False(PersonalLibrary(env, WorkshopTestAccount(202)).Read().HasSavedSwitches);
                scanner.Run = null;
                current = first;
                await vm.RefreshAllAsync();
                Assert.True(vm.IsLocalStagingActive);
                await vm.SaveAccountSwitchesCommand.ExecuteAsync(null);
                Assert.True(store.Read().Switches["workshop:8100001"]);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_busy_window_rejects_discard_profile_changes_and_recovery_close()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.FilteredMods.First().DraftEnabled = false;
                vm.ClearAllPickedForProfileCommand.Execute(null);
                Assert.Equal(0, vm.PickedModCount);
                vm.IsBusy = true;
                vm.IsStartupRecoveryDialogOpen = true;
                Assert.False(vm.CloseTopModal());
                Assert.True(vm.IsStartupRecoveryDialogOpen);
                vm.DiscardDraftCommand.Execute(null);
                vm.PickAllVisibleForProfileCommand.Execute(null);
                vm.OpenNewProfileEditorCommand.Execute(null);
                vm.EditProfileInPickerCommand.Execute(OneItemLoadout());
                vm.QuickSnapshotCurrentProfileCommand.Execute(null);
                Assert.False(vm.IsProfileEditorOpen);
                Assert.Equal(0, vm.PickedModCount);
                Assert.Equal(1, vm.PendingChangeCount);

                vm.IsBusy = false;
                Assert.True(vm.CloseTopModal());
                vm.DiscardDraftCommand.Execute(null);
                Assert.False(vm.HasPendingChanges);
            }
            finally { vm.IsBusy = false; vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EAccount_cancel_after_prefetch_commit_refreshes_before_close_and_keeps_warnings(bool fromPack)
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => account);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var savedWhenClosable = false;
                var installed = 0;
                var startedNext = false;
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.IsPrefetching) && !vm.IsPrefetching)
                        savedWhenClosable = !PersonalLibrary(env, account).Read().Switches["workshop:8100001"];
                };
                // Simulate the downloader's completed install followed by a cancelled
                // preview. Use the real rescan, account store and window close signal.
                await vm.RunPrefetchBatchAsync(env.Installation, fromPack, (batch, token) =>
                {
                    var path = env.Installation.AddonListPath;
                    File.WriteAllText(path, File.ReadAllText(path).Replace("8100001.vpk\"\t\t\"1", "8100001.vpk\"\t\t\"0"));
                    vm.CancelPrefetchCommand.Execute(null);
                    batch.Record(new PrefetchDownloadResult
                    {
                        WorkshopId = "8100001", Success = true, Downloaded = true,
                        ConfigApplied = true, Warning = "preview cancelled"
                    }, "Mod A");
                    installed = batch.Installed;
                    token.ThrowIfCancellationRequested();
                    startedNext = true;
                    return Task.CompletedTask;
                });
                Assert.False(startedNext);
                Assert.Equal(1, installed);
                Assert.True(savedWhenClosable);
                Assert.False(vm.IsPrefetching || vm.IsBusy);
                Assert.Contains(vm.DiagnosticLogs, line => line.Contains("preview cancelled"));
                Assert.Contains("1", vm.ToastMessage);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                var item = vm.FilteredMods.Single(m => m.WorkshopId == "8100001");
                Assert.False(item.DiskEnabled);
                item.DraftEnabled = true;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.True(PersonalLibrary(env, account).Read().Switches[item.StableKey]);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void EAccount_corrupt_workspace_with_no_pending_rows_still_offers_reload_and_preserves_the_original()
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => current);
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                var path = PersonalDraft(env, current).FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "corrupt workspace");
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.False(vm.HasPendingChanges);
                Assert.True(vm.ShowWorkspaceReload);
                Assert.True(vm.ShouldShowPendingDock);
                window.Show();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var button = Assert.Single(Visuals<System.Windows.Controls.Button>(window),
                    b => b.IsVisible && b.Command == vm.ReloadWorkspaceFromDiskCommand);
                Assert.True(button.IsEnabled);

                current = WorkshopTestAccount(202);
                await vm.ReloadWorkspaceFromDiskCommand.ExecuteAsync(null);
                Assert.False(vm.ShowWorkspaceReload);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.True(PersonalLibrary(env, current).Read().IsCurrentOwner);
                Assert.Equal("corrupt workspace", File.ReadAllText(path));
            }
            finally { window.Close(); vm.ShutdownOnExit(); }
        });
    }
}
