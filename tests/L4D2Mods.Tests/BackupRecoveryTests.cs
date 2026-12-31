using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class BackupRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-recovery-");
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("null")]
    [InlineData("""[{"id":"a","name":"A"},{"id":"a","name":"B"}]""")]
    [InlineData("{")]
    public void Profile_recovery_and_retry_keep_the_last_readable_copy(string invalid)
    {
        var path = Path.Combine(_root.FullName, "profiles.json");
        var store = new ProfileStore(path);
        store.Upsert(new ModProfile { Id = "a", Name = "A" });
        var original = SaveOnlyBackup(path, invalid);

        var service = new ProfilePersistenceCoordinator(store);
        Assert.True(service.LoadAll().IsRecovered);
        var addition = new ModProfile { Id = "b", Name = "B" };
        using (var held = WriteLock.TryAcquire(path, "blocked-save"))
        {
            Assert.True(held.IsHeld);
            Assert.False(service.TryUpsert(addition).Succeeded);
            Assert.Equal(invalid, File.ReadAllText(path));
        }
        Assert.True(service.TryUpsert(addition).Succeeded);
        Assert.Equal(2, store.LoadAll().Count);
        VerifyPreservedAndTruncate(path, original);
        var again = new ProfileStore(path).LoadAllWithStatus();
        Assert.Equal(BackupLoadStatus.RecoveredFromBak, again.Status);
        Assert.Equal("a", Assert.Single(again.Value!).Id);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"SchemaVersion":2,"Installations":[] }""")]
    [InlineData("""{"SchemaVersion":2,"Installations":{"game":{"SchemaVersion":0}}}""")]
    [InlineData("""{"SchemaVersion":2,"Installations":{"game":{"SchemaVersion":2,"DraftOverrides":null}}}""")]
    [InlineData("""{"SchemaVersion":2,"Installations":{"game":{"IgnoredConflictKeys":null}}}""")]
    [InlineData("""{"SchemaVersion":2,"Installations":{},"LegacyUnassigned":{"WhitelistedNonVpkKeys":null}}""")]
    [InlineData("""{"SchemaVersion":1,"ManualCampaignFamilyGroups":null}""")]
    [InlineData("""{"DraftOverrides":null}""")]
    [InlineData("{")]
    public void Workspace_recovery_preserves_another_installation_and_survives_second_damage(string invalid)
    {
        var path = Path.Combine(_root.FullName, "workspace_state.json");
        var first = Path.Combine(_root.FullName, "first");
        var second = Path.Combine(_root.FullName, "second");
        var store = new WorkspaceStateStore(path);
        Assert.True(store.TrySaveForInstallation(first, Draft(), WorkspaceBaseline.Empty).Succeeded);
        var original = SaveOnlyBackup(path, invalid);

        var auto = new WorkspaceAutoSaveCoordinator(store);
        var loaded = auto.LoadForInstallation(first, false);
        Assert.True(loaded.IsRecovered);
        var edit = loaded.Snapshot!;
        edit.DraftOverrides["local:b"] = false;
        using (var held = WriteLock.TryAcquire(path, "blocked-save"))
        {
            Assert.True(held.IsHeld);
            Assert.Equal(WorkspaceSaveStatus.LockUnavailable, auto.SaveForInstallation(first, edit, true).Status);
            Assert.True(auto.HasUnsavedChanges);
        }
        Assert.True(auto.SaveForInstallation(first, edit, true).Succeeded);
        Assert.Equal(2, store.LoadForInstallation(first).Snapshot!.DraftOverrides.Count);
        VerifyPreservedAndTruncate(path, original);

        var reopened = new WorkspaceStateStore(path);
        var recovered = reopened.LoadForInstallation(first);
        Assert.True(recovered.IsRecovered);
        Assert.True(recovered.Snapshot!.DraftOverrides["local:a"]);
        Assert.True(reopened.TrySaveForInstallation(second, Draft(), WorkspaceBaseline.Empty).Succeeded);
        Assert.True(reopened.LoadForInstallation(first).Snapshot!.DraftOverrides["local:a"]);
        Assert.True(reopened.LoadForInstallation(second).Snapshot!.DraftOverrides["local:a"]);
    }

    [Fact]
    public void Legacy_workspace_with_omitted_optional_lists_remains_a_valid_rolling_backup()
    {
        var path = Path.Combine(_root.FullName, "workspace_state.json");
        var backups = Directory.CreateDirectory(Path.Combine(_root.FullName, "backups"));
        var rolled = Path.Combine(backups.FullName, "workspace_state.json.20260101.bak");
        const string valid = """{"DraftOverrides":{"local:a":true}}""";
        File.WriteAllText(rolled, valid);
        File.WriteAllText(path, """{"DraftOverrides":null}""");
        var store = new WorkspaceStateStore(path);
        var loaded = store.LoadForInstallation(_root.FullName, true);
        Assert.Equal(BackupLoadStatus.RecoveredFromRollingBackup, loaded.BackupStatus);
        Assert.True(loaded.Snapshot!.DraftOverrides["local:a"]);
        Assert.True(store.TrySaveForInstallation(_root.FullName, loaded.Snapshot, loaded.Baseline).Succeeded);
        Assert.Equal(valid, File.ReadAllText(rolled));
        Assert.False(File.Exists(path + ".bak"));
        File.WriteAllText(path, "{");
        var again = new WorkspaceStateStore(path).LoadForInstallation(_root.FullName, true);
        Assert.Equal(BackupLoadStatus.RecoveredFromRollingBackup, again.BackupStatus);
        Assert.True(again.Snapshot!.DraftOverrides["local:a"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Newer_workspace_cannot_be_overwritten_by_any_save_path(bool hasBackup)
    {
        var path = Path.Combine(_root.FullName, "workspace_state.json");
        var store = new WorkspaceStateStore(path);
        var install = _root.FullName;
        const string newer = """{"schemaVersion":999,"future":"keep me"}""";
        if (hasBackup) store.Save(Draft());
        var previous = hasBackup ? SaveOnlyBackup(path, newer) : null;
        if (!hasBackup) File.WriteAllText(path, newer);

        var auto = new WorkspaceAutoSaveCoordinator(store);
        var loaded = auto.LoadForInstallation(install, true);
        Assert.True(loaded.IsUnsupportedVersion);
        Assert.Contains("999", loaded.ErrorMessage);
        Assert.False(auto.SaveForInstallation(install, Draft(), explicitUserAction: true).Succeeded);
        Assert.False(store.TrySaveForInstallation(install, Draft(), loaded.Baseline, allowOverwriteCorrupted: true).Succeeded);
        Assert.False(store.MigrateLegacyToInstallation(install).Succeeded);
        Assert.False(store.DismissLegacyState().Succeeded);
        Assert.ThrowsAny<IOException>(() => store.Save(Draft()));
        Assert.Equal(newer, File.ReadAllText(path));
        Assert.False(File.Exists(store.LegacyPreMigrationBackupPath));
        if (hasBackup) Assert.Equal(previous, File.ReadAllBytes(path + ".bak"));
        else Assert.False(File.Exists(path + ".bak"));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "backups")));
    }

    [Fact]
    public void Migration_backs_up_the_readable_v1_document_instead_of_the_bad_primary()
    {
        var path = Path.Combine(_root.FullName, "workspace_state.json");
        var store = new WorkspaceStateStore(path);
        store.Save(Draft());
        var original = SaveOnlyBackup(path, "{}");
        Assert.True(store.MigrateLegacyToInstallation(_root.FullName).Succeeded);
        Assert.Equal(original, File.ReadAllBytes(store.LegacyPreMigrationBackupPath));
        VerifyPreservedAndTruncate(path, original);
        Assert.True(store.LoadForInstallation(_root.FullName, true).Snapshot!.DraftOverrides["local:a"]);
    }

    private static WorkspaceStateSnapshot Draft() => new() { DraftOverrides = { ["local:a"] = true } };

    private static byte[] SaveOnlyBackup(string path, string invalid)
    {
        File.Copy(path, path + ".bak");
        var original = File.ReadAllBytes(path);
        File.WriteAllText(path, invalid);
        return original;
    }

    private void VerifyPreservedAndTruncate(string path, byte[] original)
    {
        Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "backups")));
        File.WriteAllText(path, "{");
    }
}
