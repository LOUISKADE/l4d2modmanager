using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6MigrationReviewTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("rc6-migration-");
    public void Dispose() => _temp.Delete(recursive: true);

    private WorkspaceStateStore Prepare()
    {
        var store = new WorkspaceStateStore(Path.Combine(_temp.FullName, "workspace.json"));
        store.Save(new WorkspaceStateSnapshot { IgnoredConflictKeys = ["legacy-note"] });
        var initial = new WorkspaceStateSnapshot { IgnoredConflictKeys = ["current-note"] };
        Assert.True(store.TrySaveForInstallation(_temp.FullName, initial,
            store.LoadForInstallation(_temp.FullName).Baseline).Succeeded);
        return store;
    }

    [Theory]
    [InlineData("legacy-note")]
    [InlineData("current-note")]
    public void Rc6_R04_same_revision_edits_on_either_side_invalidate_the_review(string key)
    {
        var store = Prepare();
        var prompt = store.MigrateLegacyToInstallation(_temp.FullName);
        Assert.NotNull(prompt.MigrationReview);
        var original = File.ReadAllText(store.FilePath);
        Assert.Contains(key, original);
        File.WriteAllText(store.FilePath, original.Replace(key, "later-edit", StringComparison.Ordinal));
        var expected = File.ReadAllBytes(store.FilePath);
        var result = store.MigrateLegacyToInstallation(_temp.FullName, overwriteExisting: true,
            confirmedReview: prompt.MigrationReview);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, result.Status);
        Assert.Equal(expected, File.ReadAllBytes(store.FilePath));
        Assert.True(store.LoadForInstallation(_temp.FullName).HasUnassignedLegacyState);
    }

    [Fact]
    public void Rc6_R04_cancel_does_not_disable_autosave_and_a_boolean_alone_cannot_overwrite()
    {
        var store = Prepare();
        var autosave = new WorkspaceAutoSaveCoordinator(store);
        var initial = autosave.LoadForInstallation(_temp.FullName, allowAutoAttributeLegacy: false);
        var before = File.ReadAllBytes(store.FilePath);
        Assert.NotNull(autosave.ImportLegacyToCurrent().MigrationReview);
        Assert.Equal(WorkspacePersistenceStatus.Clean, autosave.Status);
        Assert.False(store.MigrateLegacyToInstallation(_temp.FullName, overwriteExisting: true).Succeeded);
        Assert.Equal(before, File.ReadAllBytes(store.FilePath));
        autosave.MarkDirtyPending();
        var updated = initial.Snapshot! with { IgnoredConflictKeys = ["next-note"] };
        Assert.True(autosave.SaveForInstallation(_temp.FullName, updated, explicitUserAction: false).Succeeded);
        var final = store.LoadForInstallation(_temp.FullName);
        Assert.Contains("next-note", final.Snapshot!.IgnoredConflictKeys);
        Assert.Contains("legacy-note", final.LegacySnapshot!.IgnoredConflictKeys);
    }
}
