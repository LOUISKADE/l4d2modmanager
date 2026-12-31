using System.IO;
using System.Text.Json;
using L4D2Mods.Infrastructure.Operations;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Desktop_defaults_use_the_same_rules_for_patch_commit_recovery_and_refresh()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(defaultOverrides: true);
            var vm = env.ViewModel;
            var game = env.Installation;
            var work = Path.Combine(env.RootDir, "appdata", "work");
            try
            {
                await vm.LoadAndIndexAsync(game.InstallRoot);
                await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
                var rules = ConflictOverrideService.ForInstallation(game, work);
                Assert.Single(rules.LoadRules());
                var targets = rules.ReadOverrideTargets(game);
                Assert.NotNull(targets.Patch);
                Assert.NotNull(targets.Rules);
                var path = Assert.Single(Directory.GetFiles(rules.OverrideJournalDirectory, "*.json"));
                var completed = ConflictOverrideService.ReadOverrideJournal(path)!;
                Assert.Equal(OverridePatchStage.Completed, completed.Stage);
                // Replay the prior version's last durable checkpoint, without a file-name hint.
                File.WriteAllText(path, JsonSerializer.Serialize(completed with
                {
                    Stage = OverridePatchStage.ManifestWritten, FinishedUtc = null, ManifestFileName = null,
                }));
                await vm.InspectStartupRecoveryNowCommand.ExecuteAsync(null);
                var pending = Assert.Single(vm.StartupRecoveryItems);
                Assert.Equal(RecoveryItemStatus.CleanupOnly, pending.Candidate.Status);
                await vm.RecoverStartupCandidateCommand.ExecuteAsync(pending);
                Assert.Empty(vm.StartupRecoveryItems);
                await vm.LoadAndIndexAsync(game.InstallRoot);
                Assert.Equal(1, vm.ActiveOverrideRuleCount);
                Assert.Equal(targets, rules.ReadOverrideTargets(game));
                Assert.False(File.Exists(Path.Combine(work, "override_patch_manifest.json")));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private sealed class PatchDialog : IDialogService
    {
        public int Count { get; private set; }
        public ConfirmRequest? Last { get; private set; }
        public Func<Task<ConfirmResult>> Respond { get; set; } = () => Task.FromResult(ConfirmResult.Primary);

        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
        {
            Count++;
            Last = request;
            return Respond();
        }
    }

    private static void WithPatchScenario(Func<DesktopTestEnv, PatchDialog, Task> scenario, bool models = false)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            try
            {
                if (models)
                {
                    foreach (var file in new[] { env.ModAVpkPath, env.ModBVpkPath })
                    {
                        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]>
                        {
                            ["models/v_models/v_rifle_ak47.mdl"] = System.Text.Encoding.ASCII.GetBytes(Path.GetFileName(file)),
                        });
                    }
                }

                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await scenario(env, dialog);
                Assert.False(vm.IsBusy);
                Assert.False(vm.IsPatchApplyInProgress);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private static string PatchFile(DesktopTestEnv env) =>
        Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName);

    private static ConflictItemViewModel PatchConflict(MainViewModel vm) =>
        Assert.Single(Assert.Single(vm.ConflictSubjects).Rows).Conflict;

    private static ModItemViewModel PatchSource(MainViewModel vm) =>
        Assert.Single(vm.FilteredMods, m => m.StableKey == "workshop:8100001");

    [Theory]
    [InlineData("Order")]
    [InlineData("Focused")]
    public void PatchGuard_automatic_resolution_excludes_disabled_draft_providers(string strategy) =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            var original = File.ReadAllBytes(env.Installation.AddonListPath);
            PatchSource(vm).DraftEnabled = false;
            await vm.AutoResolveSafeConflictsCommand.ExecuteAsync(strategy);
            Assert.False(File.Exists(PatchFile(env)));
            Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            Assert.Equal(0, vm.ActiveOverrideRuleCount);
        });

    [Fact]
    public void PatchGuard_old_row_after_a_rescan_is_not_replayed() =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            var stale = PatchConflict(vm);
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
            Assert.NotSame(stale, PatchConflict(vm));
            await vm.RequestOverridePatchForAsync(stale, PatchSource(vm).StableKey);
            Assert.False(File.Exists(PatchFile(env)));
            Assert.Equal(Tone.Pending, vm.ToastTone);
        });

    [Fact]
    public void PatchGuard_legacy_preview_revalidates_the_winner_on_confirmation() =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            vm.SelectedConflict = PatchConflict(vm);
            var source = PatchSource(vm);
            var command = vm.RequestOverridePatchCommand;
            command.Execute(source.StableKey);
            if (command is IAsyncRelayCommand { ExecutionTask: { } task }) await task;
            Assert.True(vm.IsOverrideConfirmOpen);
            source.DraftEnabled = false;
            await vm.ConfirmOverridePatchCommand.ExecuteAsync(null);
            Assert.False(vm.IsOverrideConfirmOpen);
            Assert.Null(vm.PendingOverridePreview);
            Assert.False(File.Exists(PatchFile(env)));
            Assert.Equal(Tone.Pending, vm.ToastTone);
        });

    [Fact]
    public void PatchGuard_model_confirmation_rechecks_draft_and_prevents_overlapping_prompts() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            var source = PatchSource(vm);
            var row = PatchConflict(vm);
            dialog.Respond = async () =>
            {
                if (dialog.Count > 1) return ConfirmResult.Cancel;
                await vm.RequestOverridePatchForAsync(row, "workshop:8100002");
                source.DraftEnabled = false;
                return ConfirmResult.Primary;
            };
            await vm.RequestOverridePatchForAsync(row, source.StableKey);
            Assert.Equal(1, dialog.Count);
            Assert.False(File.Exists(PatchFile(env)));
            Assert.Equal(Tone.Pending, vm.ToastTone);
        }, models: true);

    [Fact]
    public void PatchGuard_clear_rechecks_game_state_after_confirmation() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            var patch = File.ReadAllBytes(PatchFile(env));
            dialog.Respond = () =>
            {
                vm.IsGameRunning = true;
                return Task.FromResult(ConfirmResult.Primary);
            };
            await vm.ClearAllOverridePatchesCommand.ExecuteAsync(null);
            Assert.Equal(1, dialog.Count);
            Assert.True(File.Exists(PatchFile(env)));
            Assert.Equal(patch, File.ReadAllBytes(PatchFile(env)));
            Assert.Equal(1, vm.ActiveOverrideRuleCount);
        });

    [Fact]
    public void PatchGuard_clear_preserves_a_replacement_created_during_confirmation() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            var replacement = "external file"u8.ToArray();
            dialog.Respond = () =>
            {
                File.WriteAllBytes(PatchFile(env), replacement);
                return Task.FromResult(ConfirmResult.Primary);
            };
            await vm.ClearAllOverridePatchesCommand.ExecuteAsync(null);
            Assert.Equal(1, dialog.Count);
            Assert.Equal(replacement, File.ReadAllBytes(PatchFile(env)));
            Assert.Equal(1, vm.ActiveOverrideRuleCount);
        });

    [Fact]
    public void PatchGuard_missing_ownership_explains_legacy_package_without_allowing_a_rewrite() =>
        WithPatchScenario(async (env, dialog) =>
        {
            File.Copy(env.ModAVpkPath, PatchFile(env));
            var vm = env.ViewModel;
            await vm.RefreshAllAsync();
            vm.SelectedMod = vm.FilteredMods.Single(m => m.AddonListKey == ConflictOverrideService.PatchFileName);
            Assert.True(vm.ShowLegacyPatchNotice);
            Assert.False(vm.CanRepairLegacyPatch);
            Assert.Contains("addoninfo.txt", vm.LegacyPatchNotice);
            await vm.RepairLegacyPatchCommand.ExecuteAsync(null);
            Assert.Equal(0, dialog.Count);
            Assert.Equal(File.ReadAllBytes(env.ModAVpkPath), File.ReadAllBytes(PatchFile(env)));
        });

    [Fact]
    public void PatchGuard_orphan_is_preserved_if_the_rule_manifest_disappears() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            var original = "orphan"u8.ToArray();
            File.WriteAllBytes(PatchFile(env), original);
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            Assert.Equal(original, File.ReadAllBytes(PatchFile(env)));
            Assert.Equal(0, dialog.Count);
            Assert.True(vm.HasOrphanOverridePatchFile);
        });

    [Fact]
    public void PatchGuard_dialog_failure_is_recoverable_on_the_next_attempt() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            var source = PatchSource(vm);
            var row = PatchConflict(vm);
            dialog.Respond = () => throw new InvalidOperationException("dialog failure");
            await vm.RequestOverridePatchForAsync(row, source.StableKey);
            Assert.Equal(Tone.Danger, vm.ToastTone);
            Assert.False(File.Exists(PatchFile(env)));
            dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
            await vm.RequestOverridePatchForAsync(row, source.StableKey);
            Assert.Equal(1, vm.ActiveOverrideRuleCount);
        }, models: true);

    [Fact]
    public void PatchGuard_undo_buttons_refresh_when_scanning_finishes_and_game_stops() =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            var receipt = Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.LatestPatchReceipt?.UndoRuleCommand);
            var undo = Assert.IsAssignableFrom<IAsyncRelayCommand>(Assert.Single(Assert.Single(vm.ConflictSubjects).Rows).UndoRuleCommand);
            var receiptEvents = 0;
            var rowEvents = 0;
            receipt.CanExecuteChanged += (_, _) => receiptEvents++;
            undo.CanExecuteChanged += (_, _) => rowEvents++;
            vm.IsBusy = true;
            Assert.False(receipt.CanExecute(null));
            Assert.False(undo.CanExecute(null));
            vm.IsBusy = false;
            Assert.True(receipt.CanExecute(null));
            Assert.True(undo.CanExecute(null));
            Assert.Equal(2, receiptEvents);
            Assert.Equal(2, rowEvents);
            vm.IsGameRunning = true;
            Assert.False(receipt.CanExecute(null));
            vm.IsGameRunning = false;
            Assert.True(receipt.CanExecute(null));
            Assert.Equal(4, receiptEvents);
            await receipt.ExecuteAsync(null);
            Assert.False(File.Exists(PatchFile(env)));
        });

    [Fact]
    public void PatchGuard_obsolete_receipt_cannot_undo_the_replacement_patch() =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            var oldUndo = Assert.IsAssignableFrom<IAsyncRelayCommand>(vm.LatestPatchReceipt?.UndoRuleCommand);
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), "workshop:8100002");
            var replacement = File.ReadAllBytes(PatchFile(env));
            Assert.False(oldUndo.CanExecute(null));
            await oldUndo.ExecuteAsync(null);
            Assert.Equal(replacement, File.ReadAllBytes(PatchFile(env)));
            Assert.Equal(1, vm.ActiveOverrideRuleCount);
        });

    [Fact]
    public void PatchGuard_model_source_modified_while_reviewing_keeps_original_config() =>
        WithPatchScenario(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            var original = File.ReadAllBytes(env.Installation.AddonListPath);
            dialog.Respond = () =>
            {
                VpkPatchWriter.WriteVpk1(env.ModAVpkPath, new Dictionary<string, byte[]>
                {
                    ["models/v_models/v_rifle_ak47.mdl"] = "replacement"u8.ToArray(),
                });
                return Task.FromResult(ConfirmResult.Primary);
            };
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            Assert.Equal(1, dialog.Count);
            Assert.False(File.Exists(PatchFile(env)));
            Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            Assert.Equal(Tone.Danger, vm.ToastTone);
        }, models: true);
}
