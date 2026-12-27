using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class MigrationPrompt : IDialogService
    {
        public required Func<ConfirmRequest, ConfirmResult> Review { get; init; }

        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Review(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rc6_R04_legacy_replacement_preserves_the_imported_sets_on_the_next_edit(bool includesCollections)
    {
        RunOnStaAndWait(async () =>
        {
            var prompts = 0;
            var dialog = new MigrationPrompt { Review = _ => { prompts++; return ConfirmResult.Primary; } };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var root = env.Installation.InstallRoot;
            var config = File.ReadAllBytes(env.Installation.AddonListPath);
            var store = new WorkspaceStateStore(Path.Combine(env.RootDir, "appdata", "workspace_state.json"));
            var legacy = new WorkspaceStateSnapshot
            {
                DraftOverrides = new() { ["workshop:8100001"] = false },
                IgnoredConflictKeys = ["legacy-ignore"],
                WhitelistedNonVpkKeys = includesCollections ? ["workshop:8100777"] : [],
                ManualCampaignFamilyGroups = includesCollections ? ["workshop:8100777+workshop:8100778"] : [],
            };
            if (includesCollections) store.Save(legacy);
            else
            {
                // An early v1 file predates both optional collections.
                File.WriteAllText(store.FilePath, System.Text.Json.JsonSerializer.Serialize(new
                {
                    SchemaVersion = 1, legacy.DraftOverrides, legacy.IgnoredConflictKeys,
                }));
            }
            var initial = store.TrySaveForInstallation(root, new WorkspaceStateSnapshot
            {
                WhitelistedNonVpkKeys = ["workshop:8100999"],
                ManualCampaignFamilyGroups = ["workshop:8100998+workshop:8100999"],
                IgnoredConflictKeys = ["original-ignore"],
            }, store.LoadForInstallation(root).Baseline);
            Assert.True(initial.Succeeded);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(root);
                await vm.ImportLegacyWorkspaceCommand.ExecuteAsync(null);
                Assert.Equal(1, prompts);
                var imported = store.LoadForInstallation(root).Snapshot!;
                Assert.Equal(legacy.WhitelistedNonVpkKeys, imported.WhitelistedNonVpkKeys);
                Assert.Equal(legacy.ManualCampaignFamilyGroups, imported.ManualCampaignFamilyGroups);
                var mod = vm.FilteredMods.First(m => m.StableKey == "workshop:8100002");
                mod.DraftEnabled = !mod.DraftEnabled;
                vm.FlushWorkspaceBeforeExit();
                var saved = store.LoadForInstallation(root).Snapshot!;
                Assert.True(saved.Revision > imported.Revision);
                Assert.Equal(legacy.WhitelistedNonVpkKeys, saved.WhitelistedNonVpkKeys);
                Assert.Equal(legacy.ManualCampaignFamilyGroups, saved.ManualCampaignFamilyGroups);
                Assert.Equal(legacy.IgnoredConflictKeys, saved.IgnoredConflictKeys);
                Assert.Contains(mod.StableKey, saved.DraftOverrides.Keys);
                Assert.Equal(config, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Rc6_R04_another_window_saving_during_confirmation_requires_review_of_the_new_revision()
    {
        RunOnStaAndWait(async () =>
        {
            var prompts = new List<ConfirmRequest>();
            Action? saveDuringPrompt = null;
            var dialog = new MigrationPrompt
            {
                Review = request =>
                {
                    prompts.Add(request);
                    if (prompts.Count == 1) saveDuringPrompt!();
                    return ConfirmResult.Primary;
                }
            };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var root = env.Installation.InstallRoot;
            var config = File.ReadAllBytes(env.Installation.AddonListPath);
            var store = new WorkspaceStateStore(Path.Combine(env.RootDir, "appdata", "workspace_state.json"));
            store.Save(new WorkspaceStateSnapshot { DraftOverrides = new() { ["workshop:8100001"] = false } });
            var initial = store.TrySaveForInstallation(root,
                new WorkspaceStateSnapshot { DraftOverrides = new() { ["workshop:8100002"] = false } },
                store.LoadForInstallation(root).Baseline);
            Assert.Equal(1, initial.SavedSnapshot!.Revision);
            byte[]? changed = null;
            saveDuringPrompt = () =>
            {
                var writer = new WorkspaceStateStore(store.FilePath);
                var latest = writer.LoadForInstallation(root);
                var next = writer.TrySaveForInstallation(root,
                    latest.Snapshot! with { IgnoredConflictKeys = ["new-memo"] }, latest.Baseline);
                Assert.Equal(2, next.SavedSnapshot!.Revision);
                changed = File.ReadAllBytes(store.FilePath);
            };

            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "en-US");
                await vm.LoadAndIndexAsync(root);
                await vm.ImportLegacyWorkspaceCommand.ExecuteAsync(null);
                Assert.Contains("revision 1", Assert.Single(prompts).DetailText);
                Assert.Equal(changed, File.ReadAllBytes(store.FilePath));
                Assert.Contains("new-memo", store.LoadForInstallation(root).Snapshot!.IgnoredConflictKeys);
                Assert.True(vm.HasUnassignedLegacyWorkspace);
                Assert.Contains("Nothing was imported", vm.ToastMessage);
                await vm.ReloadWorkspaceFromDiskCommand.ExecuteAsync(null);
                await vm.ImportLegacyWorkspaceCommand.ExecuteAsync(null);
                Assert.Equal(2, prompts.Count);
                Assert.Contains("revision 2", prompts[1].DetailText);
                var final = store.LoadForInstallation(root);
                Assert.Equal(3, final.Snapshot!.Revision);
                Assert.False(final.HasUnassignedLegacyState);
                Assert.Contains("workshop:8100001", final.Snapshot.DraftOverrides.Keys);
                Assert.Equal(config, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
            }
        });
    }
}
