using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Configuration;

/// <summary>
/// In-memory proof for one ordinary switch operation. It cannot bypass the
/// rollback transaction. It can only identify choices for a separate draft.
/// </summary>
public sealed class ReorderedSwitchUndo
{
    private readonly string _appliedDigest;
    private readonly string _target;
    private readonly string[] _keys;
    private readonly Dictionary<string, string> _files;
    private readonly Dictionary<string, string> _affected;
    private readonly Dictionary<string, bool> _original;

    private ReorderedSwitchUndo(AddonListDocument applied, IReadOnlyList<CachedMod> mods,
        Dictionary<string, string> affected, Dictionary<string, bool> original)
    {
        _target = applied.Path;
        _appliedDigest = applied.Sha256;
        _keys = applied.Entries.Select(e => e.Key).ToArray();
        _files = mods.ToDictionary(m => m.StableKey, m => m.StatFingerprint, StringComparer.Ordinal);
        _affected = affected;
        _original = original;
    }

    public static ReorderedSwitchUndo? Capture(AddonListDocument applied, IReadOnlyList<CachedMod> mods,
        IReadOnlyDictionary<string, bool> original)
    {
        if (!applied.Exists || applied.Problem is not null || original.Count == 0 ||
            applied.Entries.Count == 0 || applied.RawBytes.Length > 2 * 1024 * 1024) return null;
        var affected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in original)
        {
            var normalized = AddonListDocument.Normalize(key);
            if (applied.Find(key) is not { } entry || entry.Enabled == value ||
                !values.TryAdd(normalized, value)) return null;
        }
        foreach (var mod in mods)
        {
            if (mod.AddonListKey is not { } key) continue;
            var normalized = AddonListDocument.Normalize(key);
            if (!values.ContainsKey(normalized)) continue;
            if (mod.IsBroken || string.IsNullOrEmpty(mod.DirectoryDigest) || mod.Members.Count != 1 ||
                SafehousePluginService.IsManagedPluginFileName(key) || LocalStagingService.IsStagedProxyFileName(key) ||
                !affected.TryAdd(mod.StableKey, mod.DirectoryDigest)) return null;
        }
        return affected.Count == values.Count && mods.DistinctBy(m => m.StableKey).Count() == mods.Count
            ? new(applied, mods, affected, values) : null;
    }

    public AddonEditResult? Preview(GameInstallation game, AddonListDocument current, bool sameContentRewritten = false)
    {
        if (!string.Equals(_target, game.AddonListPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(current.Path, _target, StringComparison.OrdinalIgnoreCase) ||
            !current.Exists || current.Problem is not null || (current.Sha256 == _appliedDigest) != sameContentRewritten ||
            current.Entries.Count != _keys.Length || current.RawBytes.Length > 2 * 1024 * 1024) return null;
        var editor = new AddonListEditor();
        if (!sameContentRewritten)
        {
            // A single switch can be rewritten identically, but cannot be reordered.
            if (_keys.Length < 2) return null;
            var restoredOrder = editor.ComputeReorder(current, _keys);
            if (!restoredOrder.Changed || restoredOrder.Warnings.Count != 0 || restoredOrder.NewSha256 != _appliedDigest)
                return null;
        }
        try
        {
            var discovery = new ModScanner().DiscoverDetailed(game);
            if (!discovery.IsComplete || discovery.Groups.Count != _files.Count) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in discovery.Groups)
            {
                if (!seen.Add(group.Key) || !_files.TryGetValue(group.Key, out var stamp) || stamp != group.StatFingerprint)
                    return null;
                if (!_affected.TryGetValue(group.Key, out var expected)) continue;
                if (group.SingleFile is not { } file || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !_original.ContainsKey(AddonListDocument.Normalize(group.RelativeKey))) return null;
                var pack = new ValvePakVpkReader().Read(file.FullName);
                if (!pack.Succeeded || pack.DirectoryDigest != expected) return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        var inverse = editor.Compute(current, _original);
        return inverse.Changed && inverse.Warnings.Count == 0 && inverse.Changes.Count == _original.Count &&
            inverse.Changes.All(c => c.Kind == AddonChangeKind.Set) ? inverse : null;
    }
}
