using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class BackupRecoveryScenarios : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-ui-recovery-");
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("""[{"timestampUtc":"2026-01-01T00:00:00Z","title":" ","kind":"Apply"}]""")]
    [InlineData("{")]
    public void Activity_recovery_keeps_readable_history_after_a_new_event_and_second_damage(string invalid)
    {
        var path = Path.Combine(_root.FullName, ActivityLogService.FileName);
        ActivityLogService Open() => new(path, action => action(), TimeSpan.Zero);

        using (var initial = Open()) initial.Record(ActivityKind.Apply, "Original");
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, invalid);
        using (var recovered = Open())
        {
            Assert.Equal("Original", Assert.Single(recovered.Items).Title);
            recovered.Record(ActivityKind.Export, "Next");
        }
        using (var current = Open()) Assert.Equal(2, current.Items.Count);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "backups")));
        File.WriteAllText(path, "{");
        using var reopened = Open();
        Assert.Equal("Original", Assert.Single(reopened.Items).Title);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    public void Preferences_recovery_preserves_launch_settings_on_locked_save_retry_and_second_damage(string invalid)
    {
        var path = Path.Combine(_root.FullName, UiPreferencesStore.FileName);
        var store = new UiPreferencesStore(path);
        Assert.True(store.Save(new UiPreferences(LaunchEnableConsole: true)));
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, invalid);
        var prefs = store.Load() with { LaunchSkipIntro = false };
        Assert.True(prefs.LaunchEnableConsole);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(store.Save(prefs));
        Assert.True(store.Save(prefs));
        Assert.False(store.Load().LaunchSkipIntro);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "backups")));
        File.WriteAllText(path, "{");
        Assert.True(new UiPreferencesStore(path).Load().LaunchEnableConsole);
    }
}

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void BackupRecovery_current_choices_override_staged_aliases_but_keep_missing_keys()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var store = new ProfileStore(Path.Combine(env.RootDir, "appdata", "profiles.json"));
            try
            {
                var original = store.Upsert(new ModProfile
                {
                    Id = "legacy", Name = "Legacy",
                    States = new Dictionary<string, bool>
                    {
                        ["_lm_8100001.vpk"] = true, ["WORKSHOP/8100002.vpk"] = true,
                        ["missing-enabled.vpk"] = true, ["missing-disabled.vpk"] = false,
                    },
                });
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.EditProfileInPickerCommand.Execute(original);
                Assert.Equal(2, vm.PickedModCount);
                // Individual checkboxes change only visible mods. Clear also drops unavailable selections.
                foreach (var item in vm.ProfilePickerMods.ToArray()) item.IsPickedForProfile = false;
                Assert.Equal(0, vm.PickedModCount);
                vm.SavePickedAsProfileCommand.Execute(null);
                var saved = Assert.Single(store.LoadAll());
                Assert.Equal(4, saved.TotalCount);
                Assert.Equal(1, saved.EnabledCount);
                Assert.True(saved.States["missing-enabled.vpk"]);
                Assert.False(saved.States["missing-disabled.vpk"]);

                vm.EditProfileInPickerCommand.Execute(saved);
                vm.ClearAllPickedForProfileCommand.Execute(null);
                vm.SavePickedAsProfileCommand.Execute(null);
                var cleared = Assert.Single(store.LoadAll());
                Assert.Equal(2, cleared.TotalCount);
                Assert.Equal(0, cleared.EnabledCount);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void BackupRecovery_profile_rename_keeps_unavailable_selections_after_save_retry_and_rescan()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var path = Path.Combine(env.RootDir, "appdata", "profiles.json");
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.OpenNewProfileEditorCommand.Execute(null);
                vm.NewProfileName = "Original";
                vm.PickAllVisibleForProfileCommand.Execute(null);
                vm.SavePickedAsProfileCommand.Execute(null);
                var original = Assert.Single(vm.Profiles);
                Assert.Equal(2, original.EnabledCount);

                var heldVpk = Path.Combine(env.RootDir, "held.vpk");
                File.Move(env.ModBVpkPath, heldVpk);
                await vm.RefreshAllAsync();
                Assert.Single(vm.FilteredMods);
                vm.EditProfileInPickerCommand.Execute(original);
                vm.NewProfileName = "Renamed";
                using (var held = WriteLock.TryAcquire(path, "blocked-save"))
                {
                    Assert.True(held.IsHeld);
                    vm.SavePickedAsProfileCommand.Execute(null);
                    Assert.True(vm.IsProfileEditorOpen);
                }
                vm.SavePickedAsProfileCommand.Execute(null);
                Assert.False(vm.IsProfileEditorOpen);

                File.Move(heldVpk, env.ModBVpkPath);
                await vm.RefreshAllAsync();
                var saved = Assert.Single(new ProfileStore(path).LoadAll());
                Assert.Equal(original.Id, saved.Id);
                Assert.Equal("Renamed", saved.Name);
                Assert.Equal(original.CreatedUtc, saved.CreatedUtc);
                Assert.Equal(2, saved.EnabledCount);
                vm.EditProfileInPickerCommand.Execute(saved);
                Assert.Equal(2, vm.PickedModCount);
                vm.CloseProfileEditorCommand.Execute(null);
                File.Move(env.ModBVpkPath, heldVpk);
                await vm.RefreshAllAsync();
                vm.EditProfileInPickerCommand.Execute(saved);
                vm.ClearAllPickedForProfileCommand.Execute(null);
                vm.CloseProfileEditorCommand.Execute(null);
                Assert.Equal(2, Assert.Single(new ProfileStore(path).LoadAll()).EnabledCount);

                vm.EditProfileInPickerCommand.Execute(saved);
                vm.ClearAllPickedForProfileCommand.Execute(null);
                vm.SavePickedAsProfileCommand.Execute(null);
                File.Move(heldVpk, env.ModBVpkPath);
                await vm.RefreshAllAsync();
                Assert.Equal(0, Assert.Single(new ProfileStore(path).LoadAll()).EnabledCount);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
