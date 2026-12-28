using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Infrastructure.Configuration;

public sealed record WorkshopListReview(
    int MissingCount,
    AddonEditResult? Repair = null,
    DateTimeOffset? CapturedAt = null,
    bool HistoryUnavailable = false,
    int SwitchedOnCount = 0)
{
    public IReadOnlyList<string> RestoredOrder { get; init; } = [];
    public bool HasOrderChange => RestoredOrder.Count > 0;
    public bool HasExternalChoices => HasOrderChange || SwitchedOnCount > 0;
    public bool MissingOverride { get; init; }
}

/// <summary>
/// L4D2 may temporarily write only local entries and disabled Workshop items.
/// This stores one complete list per installation in application data only.
/// Never copy the old file back. Derive a reviewed edit on the current document.
/// </summary>
public sealed class WorkshopListContinuity(string workDirectory)
{
    private sealed record Checkpoint(string Root, string Inventory, DateTimeOffset At, byte[] Bytes, string Digest);
    private const int MaxDocumentBytes = 2 * 1024 * 1024;
    private static readonly WorkshopListReview Empty = new(0);

    // A live sample never authorizes a write. Open with delete and write sharing so
    // observing the game's own rewrite cannot prevent it from finishing.
    public static WorkshopListReview? SampleRunning(AddonListDocument baseline)
    {
        if (!baseline.Exists || baseline.Problem is not null) return null;
        try
        {
            using var stream = new FileStream(baseline.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            if (size <= 0 || size > MaxDocumentBytes) return null;
            var bytes = new byte[(int)size];
            stream.ReadExactly(bytes);
            if (stream.Length != size) return null;
            var live = AddonListReader.Parse(baseline.Path, bytes);
            if (live.Problem is not null) return null;
            var missing = 0;
            var changed = 0;
            foreach (var before in baseline.Entries)
            {
                var after = live.Find(before.Key);
                if (!before.Enabled && after?.Enabled == true) changed++;
                if (after is null && before.NormalizedKey.StartsWith("workshop/", StringComparison.Ordinal)) missing++;
            }
            return new(missing, SwitchedOnCount: changed)
            {
                RestoredOrder = ChangedActiveOrder(baseline, live),
                MissingOverride = baseline.Find(ConflictOverrideService.PatchFileName) is not null &&
                    live.Find(ConflictOverrideService.PatchFileName) is null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public WorkshopListReview Inspect(GameInstallation game, AddonListDocument current,
        IReadOnlyList<CachedMod> mods, bool rememberComplete, string? acknowledgedDigest = null,
        IReadOnlyDictionary<string, bool>? acknowledgedSwitches = null)
    {
        if (!current.Exists || current.Problem is not null ||
            !string.Equals(current.Path, game.AddonListPath, StringComparison.OrdinalIgnoreCase))
            return Empty;

        var workshop = new Dictionary<string, CachedMod>(StringComparer.Ordinal);
        foreach (var mod in mods)
        {
            if (mod.Source != ModSource.Workshop || string.IsNullOrWhiteSpace(mod.AddonListKey)) continue;
            var key = AddonListDocument.Normalize(mod.AddonListKey);
            if (!workshop.TryAdd(key, mod)) return Empty;
        }

        var localPatch = mods.FirstOrDefault(m => m.Source == ModSource.Local &&
            string.Equals(m.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase));
        if (workshop.Count == 0 && localPatch is null) return Empty;
        var missing = workshop.Where(p => current.Find(p.Key) is null).ToArray();
        var warning = new WorkshopListReview(missing.Length)
        {
            MissingOverride = localPatch is not null && current.Find(ConflictOverrideService.PatchFileName) is null,
        };
        if (current.RawBytes.Length > MaxDocumentBytes)
            return warning;

        try
        {
            var root = WorkspaceStateStore.NormalizeInstallRoot(game.InstallRoot);
            var directory = Path.Combine(workDirectory, "workshop-lists");
            var file = Path.Combine(directory, Hash(root) + ".json");
            var inventory = Hash(JsonSerializer.Serialize(mods.OrderBy(m => m.StableKey, StringComparer.Ordinal)
                .Select(m => new { m.StableKey, m.StatFingerprint, m.DirectoryDigest, m.Problem })));
            Checkpoint? old;
            try { old = Load(file, root, inventory); }
            catch (JsonException) when (missing.Length == 0) { old = null; }
            var acknowledged = rememberComplete && current.Sha256 == acknowledgedDigest;
            var acceptedWholeList = acknowledged && acknowledgedSwitches is null;
            var reference = old;
            if (old is not null && old.Digest != current.Sha256 && acknowledged && acknowledgedSwitches is not null)
                reference = WithReviewedSwitches(old, current, acknowledgedSwitches);

            // A merge only confirms the submitted switches. Keep the complete reference
            // when another writer's changes remain unresolved or the game dropped rows.
            WorkshopListReview? changes = null;
            if (reference is not null && reference.Digest != current.Sha256 && !acceptedWholeList)
                changes = ReviewExternalChanges(game, current, mods, reference);

            if (missing.Length == 0 && !warning.MissingOverride && changes is null)
            {
                if (rememberComplete && old?.Digest != current.Sha256 &&
                    new AddonListReader().Read(game.AddonListPath).Sha256 == current.Sha256)
                {
                    Directory.CreateDirectory(directory);
                    Save(file, new Checkpoint(root, inventory, DateTimeOffset.UtcNow, current.RawBytes, current.Sha256));
                }
                return Empty;
            }

            if (reference is null)
                return warning with { HistoryUnavailable = acceptedWholeList && warning.MissingOverride };
            if (acceptedWholeList && warning.MissingOverride && missing.Length == 0)
            {
                // Keep confirms only visible rows. Remember the prior override in the local
                // reference, never write it into the game until its separate preview is accepted.
                var pending = ReviewMissingOverride(game, current, localPatch!, reference, warning,
                    acceptVisibleRows: true);
                if (pending.Repair is not { } completed || completed.Bytes.Length > MaxDocumentBytes ||
                    new AddonListReader().Read(game.AddonListPath).Sha256 != current.Sha256)
                    return warning with { HistoryUnavailable = true };
                var now = DateTimeOffset.UtcNow;
                Save(file, new Checkpoint(root, inventory, now, completed.Bytes, completed.NewSha256));
                return pending with { CapturedAt = now };
            }

            if (reference.Digest != old?.Digest &&
                new AddonListReader().Read(game.AddonListPath).Sha256 == current.Sha256)
                Save(file, reference);
            // A partial list may already show an external switch or reordering. Keep
            // these warnings, but never offer a one-click edit against ambiguous gaps.
            if (changes is not null) return changes with
            {
                MissingOverride = warning.MissingOverride,
                MissingCount = warning.MissingCount,
                Repair = missing.Length == 0 ? changes.Repair : null,
            };
            if (warning.MissingOverride)
                return missing.Length == 0 ? ReviewMissingOverride(game, current, localPatch!, reference, warning) : warning;
            return ReviewMissingWorkshopItems(game, current, reference, workshop, missing, warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return warning with { HistoryUnavailable = true };
        }
    }

    private static WorkshopListReview ReviewMissingWorkshopItems(GameInstallation game, AddonListDocument current,
        Checkpoint old, Dictionary<string, CachedMod> workshop, KeyValuePair<string, CachedMod>[] missing,
        WorkshopListReview warning)
    {
        // Only restore a known deletion pattern. Surviving entries must be identical in value and order.
        if (workshop.Keys.Any(k => current.Find(k)?.Enabled == true)) return warning;
        var previous = AddonListReader.Parse(current.Path, old.Bytes);
        if (previous.Problem is not null || previous.Entries.Count != current.Entries.Count + missing.Length ||
            !previous.Entries.Where(e => current.Find(e.Key) is not null).Select(e => (e.NormalizedKey, e.Enabled))
                .SequenceEqual(current.Entries.Select(e => (e.NormalizedKey, e.Enabled)))) return warning;

        var additions = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (key, mod) in missing)
        {
            if (previous.Find(key) is not { Enabled: true } prior || !IsCurrentWorkshopFile(game, key, mod)) return warning;
            // Never suggest enabling a rejected package while restoring the other rows.
            additions.Add(prior.Key, !mod.IsBroken && mod.EntryCount > 0);
        }
        var editor = new AddonListEditor();
        var added = editor.Compute(current, additions);
        if (!added.Changed || added.Warnings.Count != 0) return warning;
        var expanded = AddonListReader.Parse(current.Path, added.Bytes);
        var ordered = editor.ComputeReorder(expanded, previous.Entries.Select(e => e.Key).ToArray());
        var final = AddonListReader.Parse(current.Path, ordered.Bytes);
        if (ordered.Warnings.Count != 0 || final.Problem is not null ||
            !previous.Entries.Select(e => e.NormalizedKey).SequenceEqual(final.Entries.Select(e => e.NormalizedKey)) ||
            current.Entries.Any(e => final.Find(e.Key)?.Enabled != e.Enabled) ||
            additions.Any(p => final.Find(p.Key)?.Enabled != p.Value)) return warning;
        return new(missing.Length, added with
        {
            Text = ordered.Text, Bytes = ordered.Bytes, NewSha256 = ordered.NewSha256,
        }, old.At);
    }

    // The checkpoint is for comparison only. A scoped approval never accepts
    // someone else's switch or changes the relative priority of existing active mods.
    private static Checkpoint WithReviewedSwitches(Checkpoint previous, AddonListDocument current,
        IReadOnlyDictionary<string, bool> choices)
    {
        var baseline = AddonListReader.Parse(current.Path, previous.Bytes);
        if (baseline.Problem is not null || choices.Count == 0) return previous;
        var updates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, desired) in choices)
        {
            if (baseline.Find(key) is { } row && row.Enabled != desired && current.Find(key)?.Enabled == desired)
                updates[row.Key] = desired;
        }
        if (updates.Count == 0) return previous;
        var editor = new AddonListEditor();
        var edit = editor.Compute(baseline, updates);
        if (edit.Warnings.Count != 0 || edit.Changes.Count != updates.Count ||
            edit.Changes.Any(change => change.Kind != AddonChangeKind.Set)) return previous;

        if (updates.ContainsValue(true))
        {
            // The game moves disabled rows freely. Newly enabled rows have no old
            // priority: keep their written slots while preserving the old active order.
            var updated = AddonListReader.Parse(current.Path, edit.Bytes);
            if (updated.Problem is not null) return previous;
            var retained = SharedActiveOrder(baseline, current);
            var written = SharedActiveOrder(current, updated);
            var approved = FillSlots(written, retained);
            var target = FillSlots(updated.Entries.Select(e => e.NormalizedKey), approved);
            edit = editor.ComputeReorder(updated, target);
            if (edit.Warnings.Count != 0) return previous;
        }
        return previous with { Bytes = edit.Bytes, Digest = edit.NewSha256 };
    }

    private static string[] SharedActiveOrder(AddonListDocument source, AddonListDocument other) =>
        source.Entries.Where(e => e.Enabled && e.NormalizedKey.StartsWith("workshop/", StringComparison.Ordinal)
            && other.Find(e.Key)?.Enabled == true).Select(e => e.NormalizedKey).ToArray();

    // Use the same comparison while mounted and after exit. Local, disabled and
    // newly enabled rows may move without changing the priority of shared active mods.
    private static string[] ChangedActiveOrder(AddonListDocument previous, AddonListDocument current)
    {
        var original = SharedActiveOrder(previous, current);
        return original.Length > 1 && !original.SequenceEqual(SharedActiveOrder(current, previous)) ? original : [];
    }

    // Both inputs have unique normalized keys. Only permute the selected subset,
    // leaving all other positions (including local and disabled entries) intact.
    private static string[] FillSlots(IEnumerable<string> keys, string[] order)
    {
        var slots = order.ToHashSet(StringComparer.Ordinal);
        var result = keys.ToArray();
        var next = 0;
        for (var i = 0; i < result.Length; i++)
            if (slots.Contains(result[i])) result[i] = order[next++];
        return result;
    }

    private static WorkshopListReview ReviewMissingOverride(GameInstallation game, AddonListDocument current,
        CachedMod patch, Checkpoint old, WorkshopListReview warning, bool acceptVisibleRows = false)
    {
        var previous = AddonListReader.Parse(current.Path, old.Bytes);
        const string name = ConflictOverrideService.PatchFileName;
        if (previous.Problem is not null || previous.Find(name) is not { } prior ||
            previous.Entries.Count != current.Entries.Count + 1 ||
            current.Entries.Any(e => previous.Find(e.Key) is not { } row ||
                (!acceptVisibleRows && row.Enabled != e.Enabled)) ||
            !MatchesFile(Path.Combine(game.AddonsRoot, name), patch)) return warning;
        var restoreOn = prior.Enabled && !patch.IsBroken && patch.EntryCount > 0;
        var editor = new AddonListEditor();
        var added = editor.Compute(current, new Dictionary<string, bool> { [name] = restoreOn });
        if (!added.Changed || added.Warnings.Count > 0) return warning;
        var keys = current.Entries.Select(e => e.Key).ToList();
        keys.Insert(previous.Entries.TakeWhile(e => e.NormalizedKey != name).Count(), name);
        var ordered = editor.ComputeReorder(AddonListReader.Parse(current.Path, added.Bytes), keys);
        var result = AddonListReader.Parse(current.Path, ordered.Bytes);
        if (ordered.Warnings.Count != 0 || result.Problem is not null || result.Find(name)?.Enabled != restoreOn ||
            !keys.Select(AddonListDocument.Normalize).SequenceEqual(result.Entries.Select(e => e.NormalizedKey)) ||
            current.Entries.Any(e => result.Find(e.Key)?.Enabled != e.Enabled)) return warning;
        return warning with { Repair = added with { Bytes = ordered.Bytes, Text = ordered.Text, NewSha256 = ordered.NewSha256 },
            CapturedAt = old.At };
    }

    // In a real partial Workshop refresh the game restored all rows, but changed 70
    // disabled records to enabled. Never count rows alone or overwrite that checkpoint.
    private static WorkshopListReview? ReviewExternalChanges(GameInstallation game, AddonListDocument current,
        IReadOnlyList<CachedMod> mods, Checkpoint old)
    {
        var previous = AddonListReader.Parse(current.Path, old.Bytes);
        if (previous.Problem is not null) return null;
        var switched = current.Entries.Where(e => e.Enabled && previous.Find(e.Key)?.Enabled == false &&
            (e.NormalizedKey.StartsWith("workshop/", StringComparison.Ordinal) ||
             e.NormalizedKey == ConflictOverrideService.PatchFileName)).ToArray();
        var original = ChangedActiveOrder(previous, current);
        if (switched.Length == 0 && original.Length == 0) return null;

        var warning = new WorkshopListReview(0, CapturedAt: old.At, SwitchedOnCount: switched.Length)
        {
            RestoredOrder = original,
        };
        var indexed = new Dictionary<string, CachedMod>(StringComparer.Ordinal);
        foreach (var mod in mods)
            if (!string.IsNullOrWhiteSpace(mod.AddonListKey) && !indexed.TryAdd(AddonListDocument.Normalize(mod.AddonListKey), mod))
                return warning;
        foreach (var key in switched.Select(e => e.NormalizedKey).Concat(warning.RestoredOrder))
        {
            if (!indexed.TryGetValue(key, out var mod)) return warning;
            if (mod.Source == ModSource.Workshop)
            {
                if (!IsCurrentWorkshopFile(game, key, mod)) return warning;
            }
            else if (Path.GetFileName(key) != key || !key.EndsWith(".vpk", StringComparison.Ordinal) ||
                !MatchesFile(Path.Combine(game.AddonsRoot, key), mod)) return warning;
        }
        var desired = switched.ToDictionary(e => e.Key, _ => false, StringComparer.OrdinalIgnoreCase);
        var editor = new AddonListEditor();
        var edit = editor.Compute(current, desired);
        if (edit.Warnings.Count > 0 || edit.Changes.Count != switched.Length) return warning;
        var target = FillSlots(current.Entries.Select(e => e.NormalizedKey), original);
        if (warning.HasOrderChange)
        {
            var ordered = editor.ComputeReorder(AddonListReader.Parse(current.Path, edit.Bytes), target);
            if (!ordered.Changed || ordered.Warnings.Count > 0) return warning;
            edit = ordered with { BaselineSha256 = current.Sha256, Changes = edit.Changes };
        }
        var result = AddonListReader.Parse(current.Path, edit.Bytes);
        if (!edit.Changed || result.Problem is not null || !target.SequenceEqual(result.Entries.Select(e => e.NormalizedKey)) ||
            current.Entries.Any(e => result.Find(e.Key)?.Enabled != (e.Enabled && !desired.ContainsKey(e.Key)))) return warning;
        return warning with { Repair = edit };
    }

    private static bool IsCurrentWorkshopFile(GameInstallation game, string key, CachedMod mod)
    {
        if (string.IsNullOrWhiteSpace(mod.WorkshopId) || !mod.WorkshopId.All(char.IsAsciiDigit)
            || key != $"workshop/{mod.WorkshopId}.vpk" || mod.Members.Count != 1) return false;
        return MatchesFile(Path.Combine(game.WorkshopAddonsRoot, mod.WorkshopId + ".vpk"), mod);
    }

    private static bool MatchesFile(string path, CachedMod mod)
    {
        if (mod.Members.Count != 1) return false;
        var file = new FileInfo(path);
        var member = mod.Members[0];
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && file.Length == member.Bytes && file.LastWriteTimeUtc == member.LastWriteUtc.UtcDateTime;
    }

    private static Checkpoint? Load(string path, string root, string inventory)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if (info.Length > MaxDocumentBytes * 2 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Invalid workshop list checkpoint.");
        var data = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllBytes(path));
        if (data?.Bytes is null || data.Bytes.Length > MaxDocumentBytes ||
            data.Digest != Convert.ToHexString(SHA256.HashData(data.Bytes))) return null;
        return data.Root == root && data.Inventory == inventory ? data : null;
    }

    private static void Save(string path, Checkpoint data)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(writer, data);
                writer.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
