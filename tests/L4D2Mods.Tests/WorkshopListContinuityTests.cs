using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class WorkshopListContinuityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("continuity-").FullName;
    private readonly GameInstallation _game;
    private readonly WorkshopListContinuity _history;
    private readonly CachedMod[] _mods;
    private const string Full = "\"local.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"\n\"workshop\\22.vpk\" \"0\"\n\"workshop\\23.vpk\" \"1\"";
    private const string Short = "\"local.vpk\" \"1\" // keep\n\"workshop\\22.vpk\" \"0\"";

    public WorkshopListContinuityTests()
    {
        _game = Game("a");
        _history = new WorkshopListContinuity(Path.Combine(_root, "app"));
        _mods = [Mod("21"), Mod("22"), Mod("23", broken: true)];
    }

    private GameInstallation Game(string name)
    {
        var root = Path.Combine(_root, name);
        var game = new GameInstallation
        {
            SteamLibraryRoot = _root, InstallRoot = root, GameDataRoot = Path.Combine(root, "left4dead2"),
            InstallDirectoryName = name, IsUsable = true,
        };
        Directory.CreateDirectory(game.WorkshopAddonsRoot);
        return game;
    }

    private CachedMod Mod(string id, bool broken = false)
    {
        var path = Path.Combine(_game.WorkshopAddonsRoot, id + ".vpk");
        File.WriteAllText(path, id);
        return new CachedMod
        {
            Source = ModSource.Workshop, WorkshopId = id, StableKey = id, DisplayName = id, AddonListKey = $"workshop/{id}.vpk",
            Shape = ModPackageShape.SingleFile, Problem = broken ? "rejected" : null, EntryCount = broken ? 0 : 3,
            StatFingerprint = id, PrimaryPath = path,
            Members = [new CachedMember { RelativeName = id + ".vpk", Role = "vpk", Bytes = 2, LastWriteUtc = File.GetLastWriteTimeUtc(path) }],
        };
    }

    private AddonListDocument List(string body, GameInstallation? installation = null)
    {
        var path = (installation ?? _game).AddonListPath;
        File.WriteAllText(path, "\"AddonList\"\r\n{\r\n" + body.ReplaceLineEndings("\r\n") + "\r\n}\r\n", new UTF8Encoding(true));
        return new AddonListReader().Read(path);
    }

    private WorkshopListReview Observe(string body, bool save = true) => _history.Inspect(_game, List(body), _mods, save);

    [Fact]
    public void Partial_list_is_only_proposed_and_preserves_survivors_comments_encoding_and_order()
    {
        Assert.Equal(0, Observe(Full).MissingCount);
        var shortList = List(Short);
        var review = _history.Inspect(_game, shortList, _mods, true);
        Assert.Equal(2, review.MissingCount);
        Assert.NotNull(review.CapturedAt);
        var edit = Assert.IsType<AddonEditResult>(review.Repair);
        Assert.Equal(shortList.RawBytes, File.ReadAllBytes(_game.AddonListPath));
        Assert.Equal(shortList.Sha256, edit.BaselineSha256);
        Assert.Contains("// keep", edit.Text);
        Assert.True(edit.Bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var document = AddonListReader.Parse(shortList.Path, edit.Bytes);
        Assert.Null(document.Problem);
        Assert.Equal(["local.vpk", "workshop/21.vpk", "workshop/22.vpk", "workshop/23.vpk"],
            document.Entries.Select(e => e.NormalizedKey));
        Assert.Equal([true, true, false, false], document.Entries.Select(e => e.Enabled));
        Assert.Equal(edit.NewSha256, document.Sha256);
        Assert.Equal(edit.NewSha256, Observe(Short).Repair?.NewSha256);
    }

    [Fact]
    public void Incomplete_first_scan_or_read_only_scan_never_fabricates_a_previous_state()
    {
        Observe(Full, save: false);
        var r = Observe(Short);
        Assert.Equal(2, r.MissingCount);
        Assert.Null(r.Repair);
        Assert.False(Directory.Exists(Path.Combine(_root, "app")));
    }

    [Theory]
    [InlineData("\"local.vpk\" \"0\"\n\"workshop\\22.vpk\" \"0\"")]
    [InlineData("\"workshop\\22.vpk\" \"0\"")]
    [InlineData("\"local.vpk\" \"1\"")]
    [InlineData("\"workshop\\22.vpk\" \"0\"\n\"local.vpk\" \"1\"")]
    [InlineData("\"local.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"\n\"workshop\\22.vpk\" \"0\"")]
    [InlineData(Short + "\n\"new.vpk\" \"1\"")]
    [InlineData(Short + "\n\"workshop/22.vpk\" \"1\"")]
    public void Changed_surviving_or_disabled_rows_are_never_reinstated_silently(string changed)
    {
        Observe(Full);
        Assert.Null(Observe(changed).Repair);
    }

    [Fact]
    public void Different_game_changed_package_or_missing_file_invalidate_repair()
    {
        Observe(Full);
        var other = Game("b");
        Assert.Null(_history.Inspect(other, List(Short, other), _mods, true).Repair);
        var current = List(Short);
        Assert.Null(_history.Inspect(_game, current, [_mods[0] with { StatFingerprint = "changed" }, .. _mods.Skip(1)], false).Repair);
        File.Delete(_mods[0].PrimaryPath!);
        Assert.Null(_history.Inspect(_game, current, _mods, false).Repair);
    }

    [Fact]
    public void Live_samples_count_missing_and_reactivated_rows_without_writing_or_blocking_the_game()
    {
        var before = List(Full);
        var live = List("\"local.vpk\" \"1\"\n\"workshop\\22.vpk\" \"1\"");
        using var held = new FileStream(live.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var sample = WorkshopListContinuity.SampleRunning(before);
        Assert.Equal(2, sample?.MissingCount);
        Assert.Equal(1, sample?.SwitchedOnCount);
        Assert.Null(sample?.Repair);
        Assert.Equal(live.RawBytes.LongLength, held.Length);
        var after = new byte[live.RawBytes.Length];
        held.ReadExactly(after);
        Assert.Equal(live.RawBytes, after);
    }

    [Fact]
    public void Order352_live_sample_reports_only_jointly_active_workshop_reorders_without_a_repair()
    {
        var before = List(Full);
        List("""
            "workshop\22.vpk" "0"
            "workshop\21.vpk" "1"
            "local.vpk" "1"
            "workshop\23.vpk" "1"
            """);
        Assert.False(Assert.IsType<WorkshopListReview>(WorkshopListContinuity.SampleRunning(before)).HasExternalChoices);

        var mounted = List("""
            "workshop\22.vpk" "0"
            "workshop\23.vpk" "1"
            "local.vpk" "1"
            "workshop\21.vpk" "1"
            """);
        var sample = Assert.IsType<WorkshopListReview>(WorkshopListContinuity.SampleRunning(before));
        Assert.Equal(["workshop/21.vpk", "workshop/23.vpk"], sample.RestoredOrder);
        Assert.Equal(0, sample.MissingCount);
        Assert.Equal(0, sample.SwitchedOnCount);
        Assert.Null(sample.Repair);
        Assert.Equal(mounted.RawBytes, File.ReadAllBytes(mounted.Path));
    }

    [Fact]
    public void Equal_counts_do_not_hide_reactivation_and_only_unexpected_on_rows_are_proposed_for_disabling()
    {
        Observe(Full);
        const string changed = "\"workshop\\23.vpk\" \"0\"\n\"workshop\\22.vpk\" \"1\" // my notes\n\"local.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"";
        var now = List(changed);
        var review = _history.Inspect(_game, now, _mods, true);
        Assert.Equal(0, review.MissingCount);
        Assert.Equal(1, review.SwitchedOnCount);
        Assert.Equal(now.RawBytes, File.ReadAllBytes(now.Path));
        var edit = Assert.IsType<AddonEditResult>(review.Repair);
        Assert.False(Assert.Single(edit.Changes).To);
        Assert.Contains("\"workshop\\22.vpk\" \"0\" // my notes", edit.Text);
        Assert.Contains("\"workshop\\23.vpk\" \"0\"", edit.Text);
        Assert.Equal(now.Entries.Select(e => e.NormalizedKey), AddonListReader.Parse(now.Path, edit.Bytes).Entries.Select(e => e.NormalizedKey));
        Assert.NotNull(Observe(changed).Repair);
        Assert.NotNull(_history.Inspect(_game, now, _mods, true, "wrong-hash").Repair);
        Assert.Null(_history.Inspect(_game, now, _mods, true, now.Sha256).Repair);
        Assert.Null(Observe(changed).Repair);
        Assert.Equal(now.RawBytes, File.ReadAllBytes(now.Path));
    }

    [Fact]
    public void Scoped352_only_explicit_matching_switches_can_update_the_reference_for_an_unchanged_library()
    {
        var off = Full.Replace("\"1\"", "\"0\"", StringComparison.Ordinal);
        Observe(off);
        var now = List(Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var reviewed = new Dictionary<string, bool> { ["workshop/21.vpk"] = true, ["workshop/22.vpk"] = false, ["new.vpk"] = true };
        Assert.Equal(3, _history.Inspect(_game, now, _mods, true, "different", reviewed).SwitchedOnCount);
        Assert.Equal(3, _history.Inspect(_game, now, _mods, false, now.Sha256, reviewed).SwitchedOnCount);
        Assert.Equal(3, _history.Inspect(_game, now, _mods, false).SwitchedOnCount);
        var changes = _history.Inspect(_game, now, _mods, true, now.Sha256, reviewed);
        Assert.Equal(2, changes.SwitchedOnCount);
        var second = new WorkshopListContinuity(Path.Combine(_root, "app")).Inspect(_game, now, _mods, true);
        Assert.Equal(2, second.SwitchedOnCount);
        var repair = Assert.IsType<AddonEditResult>(second.Repair);
        Assert.Equal(2, repair.Changes.Count);
        Assert.DoesNotContain(repair.Changes, c => c.Key.Contains("21.vpk", StringComparison.Ordinal) || c.To);
        Assert.Equal(now.RawBytes, File.ReadAllBytes(now.Path));
    }

    private CachedMod[] WithLocalOverride()
    {
        const string patch = "_00_l4d2mods_override.vpk";
        var path = Path.Combine(_game.AddonsRoot, patch);
        File.WriteAllText(path, "legacy data");
        var local = new CachedMod
        {
            Source = ModSource.Local, StableKey = "local:legacy", DisplayName = "legacy", AddonListKey = patch,
            Shape = ModPackageShape.SingleFile, EntryCount = 1, StatFingerprint = "local", PrimaryPath = path,
            Members = [new CachedMember { RelativeName = patch, Role = "vpk", Bytes = new FileInfo(path).Length,
                LastWriteUtc = File.GetLastWriteTimeUtc(path) }],
        };
        return [.. _mods, local];
    }

    [Fact]
    public void Menu352_missing_local_override_is_recoverable_even_when_every_workshop_row_is_present()
    {
        var installation = WithLocalOverride();
        var patch = installation[^1].AddonListKey!;
        var path = installation[^1].PrimaryPath!;
        var initial = List($"\"{patch}\" \"1\"\n{Full}");
        _history.Inspect(_game, initial, installation, true);
        var now = List(Full);
        Assert.True(WorkshopListContinuity.SampleRunning(initial)?.MissingOverride);
        var proposed = _history.Inspect(_game, now, installation, true);
        Assert.True(proposed.MissingOverride);
        Assert.Equal(0, proposed.MissingCount);
        var edit = Assert.IsType<AddonEditResult>(proposed.Repair);
        Assert.Equal(patch, Assert.Single(edit.Changes).Key);
        var result = AddonListReader.Parse(now.Path, edit.Bytes);
        Assert.Equal(patch, result.Entries[0].Key);
        Assert.True(result.Entries[0].Enabled);
        Assert.Equal(now.RawBytes, File.ReadAllBytes(now.Path));
        Assert.NotNull(_history.Inspect(_game, now, installation, false).Repair);
        File.AppendAllText(path, " changed");
        Assert.Null(_history.Inspect(_game, now, installation, false).Repair);
        var disabled = List($"\"{patch}\" \"0\"\n{Full}");
        _history.Inspect(_game, disabled, installation, true, disabled.Sha256);
        var stale = _history.Inspect(_game, List($"\"{patch}\" \"1\"\n{Full}"), installation, false);
        Assert.Equal(1, stale.SwitchedOnCount);
        Assert.Null(stale.Repair);
    }

    [Fact]
    public void A_partial_list_reports_reactivation_without_offering_to_write_incomplete_data()
    {
        Observe(Full);
        var partial = List(Short.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var review = _history.Inspect(_game, partial, _mods, true);
        Assert.Equal(2, review.MissingCount);
        Assert.Equal(1, review.SwitchedOnCount);
        Assert.Null(review.Repair);
        Assert.Equal(partial.RawBytes, File.ReadAllBytes(partial.Path));
        Assert.False(Observe(Full).HasExternalChoices);
    }

    [Fact]
    public void Keeping_workshop_changes_does_not_accept_a_missing_override_as_deleted()
    {
        var mods = WithLocalOverride();
        var patch = mods[^1].AddonListKey!;
        _history.Inspect(_game, List($"\"{patch}\" \"0\"\n{Full}"), mods, true);
        var current = List(Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var both = _history.Inspect(_game, current, mods, true);
        Assert.True(both.MissingOverride);
        Assert.Equal(1, both.SwitchedOnCount);
        Assert.Equal("workshop\\22.vpk", Assert.Single(both.Repair!.Changes).Key);

        var accepted = _history.Inspect(_game, current, mods, true, current.Sha256);
        Assert.False(accepted.HistoryUnavailable);
        Assert.False(accepted.HasExternalChoices);
        Assert.True(accepted.MissingOverride);
        var edit = Assert.IsType<AddonEditResult>(accepted.Repair);
        Assert.Equal(patch, Assert.Single(edit.Changes).Key);
        var restored = AddonListReader.Parse(current.Path, edit.Bytes);
        Assert.False(restored.Find(patch)!.Enabled);
        Assert.True(restored.Find("workshop/22.vpk")!.Enabled);
        var restart = new WorkshopListContinuity(Path.Combine(_root, "app"));
        Assert.Equal(edit.NewSha256, restart.Inspect(_game, current, mods, false).Repair?.NewSha256);
        Assert.Equal(current.RawBytes, File.ReadAllBytes(current.Path));
    }

    [Fact]
    public void A_stale_keep_request_with_missing_override_cannot_advance_the_reference()
    {
        var mods = WithLocalOverride();
        var patch = mods[^1].AddonListKey!;
        _history.Inspect(_game, List($"\"{patch}\" \"0\"\n{Full}"), mods, true);
        var current = List(Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var newer = List(Full + "\n// outside writer");
        Assert.True(_history.Inspect(_game, current, mods, true, current.Sha256).HistoryUnavailable);
        Assert.True(_history.Inspect(_game, current, mods, false).HasExternalChoices);
        Assert.Equal(newer.RawBytes, File.ReadAllBytes(newer.Path));
    }

    [Fact]
    public void Scoped352_approved_switches_survive_a_missing_override_without_accepting_its_removal()
    {
        var mods = WithLocalOverride();
        var patch = mods[^1].AddonListKey!;
        _history.Inspect(_game, List($"\"{patch}\" \"0\"\n{Full}"), mods, true);
        var written = List(Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var review = _history.Inspect(_game, written, mods, true, written.Sha256,
            new Dictionary<string, bool> { ["workshop/22.vpk"] = true });
        Assert.True(review.MissingOverride);
        var repair = Assert.IsType<AddonEditResult>(review.Repair);
        var restored = AddonListReader.Parse(written.Path, repair.Bytes);
        Assert.False(restored.Find(patch)!.Enabled);
        Assert.True(restored.Find("workshop/22.vpk")!.Enabled);
        Assert.Equal(repair.NewSha256, _history.Inspect(_game, written, mods, false).Repair?.NewSha256);
        Assert.Equal(written.RawBytes, File.ReadAllBytes(written.Path));
    }

    [Fact]
    public void Scoped352_approved_switch_in_a_partial_list_survives_the_return_of_the_missing_rows()
    {
        Observe(Full.Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
        var written = List("\"local.vpk\" \"0\"\n\"workshop\\22.vpk\" \"1\"");
        var review = _history.Inspect(_game, written, _mods, true, written.Sha256,
            new Dictionary<string, bool> { ["workshop/22.vpk"] = true });
        Assert.Equal(2, review.MissingCount);
        Assert.Null(review.Repair);
        var complete = List("\"local.vpk\" \"0\"\n\"workshop\\21.vpk\" \"1\"\n\"workshop\\22.vpk\" \"1\"\n\"workshop\\23.vpk\" \"0\"");
        var restart = new WorkshopListContinuity(Path.Combine(_root, "app"));
        var after = restart.Inspect(_game, complete, _mods, true);
        Assert.Equal(1, after.SwitchedOnCount);
        var repair = Assert.IsType<AddonEditResult>(after.Repair);
        Assert.Equal("workshop\\21.vpk", Assert.Single(repair.Changes).Key);
        Assert.Equal(complete.RawBytes, File.ReadAllBytes(complete.Path));
    }

    [Fact]
    public void Ambiguous_sources_prevent_repair_without_silently_accepting_an_external_switch()
    {
        var local = _mods[0] with { Source = ModSource.Local, StableKey = "local:one", AddonListKey = "one.vpk" };
        CachedMod[] mods = [.. _mods, local, local with { StableKey = "local:other", AddonListKey = "ONE.VPK" }];
        _history.Inspect(_game, List(Full), mods, true);
        var now = List(Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal));
        var changed = _history.Inspect(_game, now, mods, true);
        Assert.Equal(1, changed.SwitchedOnCount);
        Assert.Null(changed.Repair);
        Assert.Equal(1, _history.Inspect(_game, now, mods, false).SwitchedOnCount);
        Assert.Equal(now.RawBytes, File.ReadAllBytes(now.Path));
    }

    [Fact]
    public void Scoped352_a_newly_enabled_item_keeps_its_written_slot_and_only_the_subsequent_game_sort_is_reported()
    {
        const string old = "\"workshop\\21.vpk\" \"1\"\n\"workshop\\22.vpk\" \"0\"\n\"workshop\\23.vpk\" \"0\"";
        const string applied = "\"workshop\\23.vpk\" \"0\"\n\"workshop\\22.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"";
        const string mounted = "\"workshop\\23.vpk\" \"0\"\n\"workshop\\21.vpk\" \"1\"\n\"workshop\\22.vpk\" \"1\"";
        Observe(old);
        var written = List(applied);
        var review = _history.Inspect(_game, written, _mods, true, written.Sha256,
            new Dictionary<string, bool> { ["workshop/22.vpk"] = true });
        Assert.False(review.HasExternalChoices);
        Assert.False(Observe(applied).HasExternalChoices);
        var reordered = Observe(mounted);
        Assert.Equal(["workshop/22.vpk", "workshop/21.vpk"], reordered.RestoredOrder);
        Assert.Equal(written.Sha256, reordered.Repair?.NewSha256);
    }

    [Fact]
    public void Scoped352_mixed_switches_keep_the_new_slot_and_only_undo_the_unrelated_reactivation()
    {
        const string old = """
            "workshop\21.vpk" "1"
            "workshop\22.vpk" "0"
            "workshop\23.vpk" "0"
            "workshop\24.vpk" "1"
            """;
        var mods = _mods.Append(Mod("24")).ToArray();
        _history.Inspect(_game, List(old), mods, true);
        var written = List("""
            "workshop\24.vpk" "0"
            "workshop\23.vpk" "1"
            "workshop\22.vpk" "1" // newly enabled
            "local.vpk" "1"
            "workshop\21.vpk" "1"
            """);
        var choices = new Dictionary<string, bool> { ["WORKSHOP/22.vpk"] = true, ["workshop/24.vpk"] = false };
        var review = _history.Inspect(_game, written, mods, true, written.Sha256, choices);
        Assert.False(review.HasOrderChange);
        Assert.Equal(1, review.SwitchedOnCount);
        var edit = Assert.IsType<AddonEditResult>(review.Repair);
        Assert.Equal("workshop\\23.vpk", Assert.Single(edit.Changes).Key);
        var restart = new WorkshopListContinuity(Path.Combine(_root, "app"));
        Assert.Equal(edit.NewSha256, restart.Inspect(_game, written, mods, false).Repair?.NewSha256);
        var repaired = AddonListReader.Parse(written.Path, edit.Bytes);
        Assert.Equal(written.Entries.Select(e => e.Key), repaired.Entries.Select(e => e.Key));
        Assert.Equal([false, false, true, true, true], repaired.Entries.Select(e => e.Enabled));
        Assert.Contains("// newly enabled", repaired.Text);
        Assert.Equal(written.RawBytes, File.ReadAllBytes(written.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scoped352_old_active_rows_still_require_review_when_the_new_row_moved(bool keep)
    {
        Observe(Full);
        var written = List("\"workshop\\22.vpk\" \"1\"\n\"workshop\\23.vpk\" \"1\"\n\"local.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"");
        var review = _history.Inspect(_game, written, _mods, true, written.Sha256,
            new Dictionary<string, bool> { ["workshop/22.vpk"] = true });
        Assert.Equal(["workshop/22.vpk", "workshop/21.vpk", "workshop/23.vpk"], review.RestoredOrder);
        var edit = Assert.IsType<AddonEditResult>(review.Repair);
        Assert.Empty(edit.Changes);
        Assert.Equal(edit.NewSha256, _history.Inspect(_game, written, _mods, false).Repair?.NewSha256);
        if (keep)
        {
            var accepted = _history.Inspect(_game, written, _mods, true, written.Sha256);
            Assert.False(accepted.HasExternalChoices);
        }
        else
        {
            var writer = new AddonListApplier(Path.Combine(_root, "app"));
            var applied = writer.Apply(_game, edit, requireGameStopped: false, TestContext.Current.CancellationToken);
            Assert.True(applied.Success, applied.Error);
            var restored = new AddonListReader().Read(written.Path);
            Assert.Equal(["workshop/22.vpk", "workshop/21.vpk", "local.vpk", "workshop/23.vpk"],
                restored.Entries.Select(e => e.NormalizedKey));
            Assert.False(_history.Inspect(_game, restored, _mods, true, applied.AfterSha256).HasExternalChoices);
            var reverted = writer.Revert(applied.JournalPath!, TestContext.Current.CancellationToken, written.Path);
            Assert.True(reverted.Success, reverted.Error);
            Assert.False(_history.Inspect(_game, written, _mods, true, reverted.AfterSha256).HasExternalChoices);
        }
        Assert.Equal(written.RawBytes, File.ReadAllBytes(written.Path));
        Assert.False(_history.Inspect(_game, written, _mods, true).HasExternalChoices);
    }

    [Fact]
    public void Scoped352_two_new_switches_take_their_written_order_without_hiding_a_later_sort()
    {
        var initial = Full.Replace("\"1\"", "\"0\"", StringComparison.Ordinal);
        Observe(initial);
        var written = List("\"workshop\\22.vpk\" \"1\"\n\"workshop\\23.vpk\" \"0\"\n\"workshop\\21.vpk\" \"1\"");
        var choices = new Dictionary<string, bool> { ["workshop/21.vpk"] = true, ["workshop/22.vpk"] = true };
        Assert.False(_history.Inspect(_game, written, _mods, true, written.Sha256, choices).HasExternalChoices);
        var moved = Observe("\"workshop\\21.vpk\" \"1\"\n\"workshop\\23.vpk\" \"0\"\n\"workshop\\22.vpk\" \"1\"");
        Assert.Equal(written.Sha256, moved.Repair?.NewSha256);
    }

    [Fact]
    public void Order352_only_the_relative_order_of_jointly_active_workshop_rows_is_restored()
    {
        var original = Full.Replace("22.vpk\" \"0", "22.vpk\" \"1", StringComparison.Ordinal)
            .Replace("23.vpk\" \"1", "23.vpk\" \"0", StringComparison.Ordinal);
        Observe(original);
        const string moved = "\"workshop\\22.vpk\" \"1\"\n\"local.vpk\" \"1\"\n\"workshop\\23.vpk\" \"0\"\n\"workshop\\21.vpk\" \"1\" // info";
        var review = Observe(moved);
        Assert.True(review.HasOrderChange);
        Assert.Equal(0, review.SwitchedOnCount);
        var edit = Assert.IsType<AddonEditResult>(review.Repair);
        var document = AddonListReader.Parse(_game.AddonListPath, edit.Bytes);
        Assert.Equal(["workshop/21.vpk", "local.vpk", "workshop/23.vpk", "workshop/22.vpk"],
            document.Entries.Select(e => e.NormalizedKey));
        Assert.Contains("// info", edit.Text);
        Assert.Equal([true, true, false, true], document.Entries.Select(e => e.Enabled));
        var retainedOrder = _history.Inspect(_game, document, _mods, false);
        Assert.Null(retainedOrder.Repair);
        Assert.False(retainedOrder.HasOrderChange);
    }

    [Fact]
    public void Order352_combined_switch_and_order_repair_only_disables_reactivated_items()
    {
        Observe(Full);
        var result = Observe("\"workshop\\23.vpk\" \"1\"\n\"workshop\\22.vpk\" \"1\"\n\"local.vpk\" \"1\"\n\"workshop\\21.vpk\" \"1\"");
        Assert.True(result.HasOrderChange);
        Assert.Equal(1, result.SwitchedOnCount);
        var edit = Assert.IsType<AddonEditResult>(result.Repair);
        Assert.False(Assert.Single(edit.Changes).To);
        var doc = AddonListReader.Parse(_game.AddonListPath, edit.Bytes);
        Assert.Equal(["workshop/21.vpk", "workshop/22.vpk", "local.vpk", "workshop/23.vpk"],
            doc.Entries.Select(e => e.NormalizedKey));
        Assert.False(doc.Find("workshop/22.vpk")!.Enabled);
    }

    [Fact]
    public void Damaged_history_never_writes_a_game_file()
    {
        Observe(Full);
        var path = Assert.Single(Directory.GetFiles(Path.Combine(_root, "app", "workshop-lists")));
        File.WriteAllText(path, "{");
        var doc = List(Short);
        var r = _history.Inspect(_game, doc, _mods, true);
        Assert.Null(r.Repair);
        Assert.True(r.HistoryUnavailable);
        Assert.Equal(doc.RawBytes, File.ReadAllBytes(_game.AddonListPath));
    }

    [Fact]
    public void External_edit_after_preview_is_rejected_by_transaction()
    {
        Observe(Full);
        var preview = Observe(Short);
        var edited = List(Short + "\n\"mine.vpk\" \"1\"");
        var writer = new AddonListApplier(Path.Combine(_root, "app"));
        var result = writer.Apply(_game, preview.Repair!, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(edited.RawBytes, File.ReadAllBytes(_game.AddonListPath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
