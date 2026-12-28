using System.Globalization;
using System.Text.RegularExpressions;

namespace L4D2Mods.Infrastructure.Diagnostics;

// These messages also occur in stock campaigns. Show them as context only for
// maps provided by an enabled add-on, never as fatal evidence or a repair order.
internal sealed class LoggedMapChecks
{
    private const RegexOptions Rules = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex MapStart = new(@"^(?:Host_NewGame on map |Map:\s+)([A-Za-z0-9_.-]{1,128})\s*$", Rules);
    private static readonly Regex MissingTarget = new(
        @"^Couldn't find any entities named ([A-Za-z0-9_.-]{1,128}), which point_template [A-Za-z0-9_.-]{1,128} is specifying\.\s*$", Rules);
    private static readonly Regex Texture = new(
        @"^Requesting texture value from var ""\$[A-Za-z0-9_]+"" which is not a texture value \(material: maps/([A-Za-z0-9_.-]+)/([A-Za-z0-9_./+-]+)\)\s*$", Rules);
    private readonly Dictionary<string, HashSet<string>> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _materials = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _pendingMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rendering = new(StringComparer.OrdinalIgnoreCase);
    private string? _current;
    private bool _loading;

    public IEnumerable<string> Paths => _targets.Keys.Concat(_materials.Keys).Concat(_rendering);

    public void Reset()
    {
        _pendingTargets.Clear();
        _pendingMaterials.Clear();
        _current = null;
        _loading = false;
    }

    public void Observe(string line)
    {
        if (line.StartsWith("---- Host_", StringComparison.Ordinal))
        {
            Reset();
            _loading = line is "---- Host_Changelevel ----" or "---- Host_NewGame ----";
            return;
        }
        if (line.StartsWith("Map:", StringComparison.Ordinal) || line.StartsWith("Host_NewGame on map ", StringComparison.Ordinal))
        {
            var match = MapStart.Match(line);
            var name = match.Groups[1].Value;
            if (!match.Success || name.Contains("..", StringComparison.Ordinal)) { Reset(); return; }
            _current = name;
            if (_pendingTargets.Count != 0)
            {
                Values(_targets, name).UnionWith(_pendingTargets);
                _pendingTargets.Clear();
            }
            // A load can log materials for multiple maps before the engine
            // announces its destination. Keep only that destination's evidence.
            if (_pendingMaterials.TryGetValue($"maps/{name}.bsp", out var pending))
                Values(_materials, name).UnionWith(pending);
            _pendingMaterials.Clear();
            _loading = false;
            return;
        }

        // On a changelevel the engine logs template names before it prints the
        // destination map. No destination in this block means no attribution.
        if (MissingTarget.Match(line) is { Success: true } target)
        {
            if (_loading) _pendingTargets.Add(target.Groups[1].Value);
            else if (_current is not null) Values(_targets, _current).Add(target.Groups[1].Value);
        }
        if (_current is not null && line.StartsWith("Too many vertex format changes in frame", StringComparison.OrdinalIgnoreCase))
            _rendering.Add($"maps/{_current}.bsp");
        if ((_loading || _current is not null) && Texture.Match(line) is { Success: true } material)
        {
            var map = material.Groups[1].Value;
            if (_loading) Values(_pendingMaterials, map).Add(material.Groups[2].Value);
            else if (string.Equals(map, _current, StringComparison.OrdinalIgnoreCase))
                Values(_materials, map).Add(material.Groups[2].Value);
        }
    }

    public IEnumerable<ResourceWarning> ForPath(string path)
    {
        if (_rendering.Contains(path)) yield return new(ResourceWarningKind.MapRendering, path);
        if (_targets.TryGetValue(path, out var targets))
            yield return new(ResourceWarningKind.MapEntityTargets, path, targets.Count.ToString(CultureInfo.InvariantCulture));
        if (_materials.TryGetValue(path, out var materials))
            yield return new(ResourceWarningKind.MapMaterials, path, materials.Count.ToString(CultureInfo.InvariantCulture));
    }

    private static HashSet<string> Values(Dictionary<string, HashSet<string>> records, string map)
    {
        var path = $"maps/{map}.bsp";
        if (!records.TryGetValue(path, out var values)) records.Add(path, values = new(StringComparer.OrdinalIgnoreCase));
        return values;
    }
}
