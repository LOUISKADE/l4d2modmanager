using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class AccountWorkspaceStoreTests : IDisposable
{
    private static readonly AccountScope A = new()
    {
        SteamId64 = "76561198000000088", Confidence = AccountConfidence.Medium, IsActiveSession = true,
    };
    private static readonly AccountScope B = new()
    {
        SteamId64 = "76561198000000089", Confidence = AccountConfidence.High,
    };
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-account-");
    private string Work => Path.Combine(_root.FullName, "data");
    private string Game => Path.Combine(_root.FullName, "game");
    private string Record => Assert.Single(Directory.GetFiles(Path.Combine(Work, "accounts", "libraries"), "*.json"));
    private AccountWorkspaceStore Store(AccountScope account) => new(Work, account, Game);
    private static Dictionary<string, bool> Switch(bool value) => new() { ["workshop:123"] = value };

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void First_read_never_creates_files_or_attributes_legacy_state()
    {
        var store = Store(A);
        var empty = store.Read();
        Assert.False(empty.IsOffline);
        Assert.False(empty.IsCurrentOwner);
        Assert.False(empty.HasKnownOwner);
        Assert.False(empty.HasSavedSwitches);
        Assert.Null(empty.SavedAt);
        Assert.Empty(empty.Switches);
        Assert.Empty(_root.EnumerateFileSystemInfos());

        Directory.CreateDirectory(Work);
        var legacy = new[] { "workspace_state.json", "profiles.json", "override_patch_manifest.json" };
        foreach (var file in legacy) File.WriteAllText(Path.Combine(Work, file), "previous data");
        Assert.False(store.Read().HasKnownOwner);
        store.ConfirmOwner(empty);
        var claimed = store.Read();
        Assert.True(claimed.IsCurrentOwner);
        Assert.True(claimed.HasKnownOwner);
        Assert.False(claimed.HasSavedSwitches);
        Assert.Null(claimed.SavedAt);
        Assert.All(legacy, file => Assert.Equal("previous data", File.ReadAllText(Path.Combine(Work, file))));
        Assert.False(Directory.Exists(Game));
    }

    [Fact]
    public void Confirming_after_a_switch_preserves_both_snapshots_and_their_original_dates()
    {
        var a = Store(A);
        var b = Store(B);
        var switches = Switch(false);
        a.Save(a.Read(), switches);
        switches["workshop:123"] = true;
        var first = a.Read();
        Assert.False(first.Switches["workshop:123"]);
        Assert.True(first.HasSavedSwitches);
        Assert.NotNull(first.SavedAt);
        var other = b.Read();
        Assert.True(other.HasKnownOwner);
        Assert.False(other.IsCurrentOwner);
        Assert.False(other.HasSavedSwitches);
        Assert.Empty(other.Switches);
        b.Save(other, Switch(true));
        var second = b.Read();

        var returning = Store(A).Read();
        Assert.False(returning.IsCurrentOwner);
        Assert.False(returning.Switches["workshop:123"]);
        a.ConfirmOwner(returning);
        Assert.True(a.Read().IsCurrentOwner);
        Assert.Equal(first.SavedAt, a.Read().SavedAt);
        Assert.False(a.Read().Switches["workshop:123"]);
        Assert.False(b.Read().IsCurrentOwner);
        Assert.True(b.Read().Switches["workshop:123"]);
        Assert.Equal(second.SavedAt, b.Read().SavedAt);
        foreach (var path in Directory.EnumerateFiles(Work, "*", SearchOption.AllDirectories))
        {
            var text = path + File.ReadAllText(path);
            Assert.DoesNotContain(A.SteamId64!, text, StringComparison.Ordinal);
            Assert.DoesNotContain(B.SteamId64!, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Empty_switch_snapshot_is_explicit_and_history_is_not_a_live_account()
    {
        var active = Store(A);
        active.Save(active.Read(), new Dictionary<string, bool>());
        Assert.True(active.Read().HasSavedSwitches);
        Assert.Empty(active.Read().Switches);

        var offline = Store(A with { IsActiveSession = false });
        Assert.Equal("offline", Path.GetFileName(offline.DirectoryPath));
        Assert.NotEqual(active.DirectoryPath, offline.DirectoryPath);
        Assert.Equal(offline.DirectoryPath, Store(AccountScope.Unknown("none")).DirectoryPath);
        Assert.Equal(offline.DirectoryPath, Store(B with { SteamId64 = null }).DirectoryPath);
        Assert.Equal(offline.DirectoryPath, Store(A with { SteamId64 = "../bad" }).DirectoryPath);
        Assert.True(offline.Read().IsOffline);
        Assert.False(offline.Read().HasSavedSwitches);
        offline.Save(offline.Read(), Switch(false));
        Assert.True(offline.Read().IsCurrentOwner);
        Assert.False(active.Read().IsCurrentOwner);
        Assert.Empty(active.Read().Switches);
        Assert.Equal(active.DirectoryPath, Store(A with { Confidence = AccountConfidence.High }).DirectoryPath);
    }

    [Fact]
    public void Scope_partitions_account_drafts_and_installations_without_changing_root_normalization()
    {
        var a = Store(A);
        var b = Store(B);
        var otherGame = Path.Combine(_root.FullName, "other");
        var other = new AccountWorkspaceStore(Work, A, otherGame);
        Assert.NotEqual(a.DirectoryPath, b.DirectoryPath);
        Assert.Equal(a.DirectoryPath, other.DirectoryPath);
        var workspace = new WorkspaceStateStore(Path.Combine(a.DirectoryPath, "workspace_state.json"));
        var draft = new WorkspaceStateSnapshot { DraftOverrides = Switch(true) };
        Assert.True(workspace.TrySaveForInstallation(Game, draft, workspace.LoadForInstallation(Game).Baseline).Succeeded);
        Assert.Empty(workspace.LoadForInstallation(otherGame).Snapshot!.DraftOverrides);
        var second = new WorkspaceStateStore(Path.Combine(b.DirectoryPath, "workspace_state.json"));
        Assert.Empty(second.LoadForInstallation(Game).Snapshot!.DraftOverrides);
        a.Save(a.Read(), Switch(false));
        Assert.False(other.Read().HasKnownOwner);
        other.Save(other.Read(), Switch(true));
        var alias = new AccountWorkspaceStore(Work, A, Game.ToUpperInvariant() + Path.DirectorySeparatorChar);
        Assert.False(alias.Read().Switches["workshop:123"]);
        Assert.True(other.Read().Switches["workshop:123"]);
        Assert.True(workspace.LoadForInstallation(Game).Snapshot!.DraftOverrides["workshop:123"]);
    }

    [Fact]
    public void Stale_read_or_different_scope_cannot_claim_or_replace_a_library()
    {
        var a = Store(A);
        var b = Store(B);
        var empty = a.Read();
        Assert.Throws<IOException>(() => b.ConfirmOwner(empty));
        Assert.Throws<IOException>(() => new AccountWorkspaceStore(Work, A, Game + "-2").Save(empty, Switch(true)));
        Assert.Throws<IOException>(() => new AccountWorkspaceStore(Work + "-2", A, Game).ConfirmOwner(empty));
        a.Save(empty, Switch(false));
        var beforeSwitch = a.Read();
        b.ConfirmOwner(b.Read());
        Assert.Throws<IOException>(() => a.Save(beforeSwitch, Switch(true)));
        Assert.Throws<IOException>(() => a.ConfirmOwner(beforeSwitch));
        Assert.True(b.Read().IsCurrentOwner);
        Assert.False(a.Read().Switches["workshop:123"]);
        Assert.Throws<ArgumentException>(() => b.Save(b.Read(), new Dictionary<string, bool> { ["  "] = true }));
        Assert.False(b.Read().HasSavedSwitches);
    }

    [Fact]
    public void Same_revision_external_edit_invalidates_the_review_even_when_only_another_account_changed()
    {
        var a = Store(A);
        var b = Store(B);
        a.Save(a.Read(), Switch(true));
        b.ConfirmOwner(b.Read());
        var reviewed = b.Read();
        var path = Record;
        var text = File.ReadAllText(path);
        var edited = text.Replace("true", "false", StringComparison.Ordinal);
        Assert.NotEqual(text, edited);
        File.WriteAllText(path, edited);
        Assert.Throws<IOException>(() => b.Save(reviewed, Switch(true)));
        Assert.Equal(edited, File.ReadAllText(path));
        Assert.False(a.Read().Switches["workshop:123"]);
        Assert.False(b.Read().HasSavedSwitches);
    }

    [Fact]
    public void Locked_or_unreadable_state_cannot_be_treated_as_a_new_library()
    {
        var store = Store(A);
        store.Save(store.Read(), Switch(true));
        var path = Record;
        var before = File.ReadAllBytes(path);
        var expected = store.Read();
        using (var held = WriteLock.TryAcquire(path, "test"))
        {
            Assert.True(held.IsHeld);
            Assert.Throws<IOException>(() => store.Save(expected, Switch(false)));
        }
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Read());
            Assert.ThrowsAny<IOException>(() => store.Save(expected, Switch(false)));
        }
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Version\":999}")]
    public void Damaged_or_deleted_state_preserves_the_remaining_backup(string? damage)
    {
        var store = Store(A);
        store.Save(store.Read(), Switch(true));
        store.Save(store.Read(), Switch(false));
        var path = Record;
        var expected = store.Read();
        var backup = File.ReadAllBytes(path + ".bak");
        if (damage is null) File.Delete(path);
        else File.WriteAllText(path, damage);
        Assert.Throws<IOException>(() => store.Read());
        Assert.Throws<IOException>(() => store.Save(expected, Switch(true)));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        if (damage is null) Assert.False(File.Exists(path));
        else Assert.Equal(damage, File.ReadAllText(path));
    }
}
