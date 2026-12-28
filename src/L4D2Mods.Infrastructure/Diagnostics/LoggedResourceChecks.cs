using System.Text;
using System.Text.RegularExpressions;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Scanning;
using ValveKeyValue;
using ValvePak;

namespace L4D2Mods.Infrastructure.Diagnostics;

public enum ResourceWarningKind
{
    MissingBrace, FullWidthBrace, DuplicateMaterialKey, ParticleReference, MissingParticleFiles,
    MapRendering, FileCollision, MapEntityTargets, MapMaterials, MeshFormat,
    UnclosedQuote, UnquotedVector, NumericMaterialKey, MatchesLimited,
}

public sealed record ResourceWarning(ResourceWarningKind Kind, string Path, string? Symbol = null, string? Provider = null)
{
    public static string FormatGroup(IReadOnlyList<ResourceWarning> findings, bool english)
    {
        if (findings.Count <= 5) return string.Join("\n", findings.Select(f => f.Explain(english)));
        return string.Join("\n", findings.GroupBy(f => (f.Kind, f.Symbol, f.Provider)).Select(g =>
        {
            var issue = g.First();
            var count = g.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (count == 1) return issue.Explain(english);
            var label = english ? $"{count} files including {issue.Path}" : $"{issue.Path} 等 {count} 个文件";
            return (issue with { Path = label }).Explain(english);
        }));
    }

    public string Explain(bool english) => (Kind, english) switch
    {
        (ResourceWarningKind.MissingBrace, false) => $"{Path} 中存在未闭合的配置块。可停用对应 MOD 或向作者反馈括号位置。",
        (ResourceWarningKind.MissingBrace, true) => $"{Path} contains an unclosed block. Disable this mod for comparison or report the missing brace to its author.",
        (ResourceWarningKind.FullWidthBrace, false) => $"{Path} 中使用了全角括号。游戏的 KeyValues 需要半角括号。",
        (ResourceWarningKind.FullWidthBrace, true) => $"{Path} uses a full-width brace. KeyValues expects ASCII braces.",
        (ResourceWarningKind.DuplicateMaterialKey, false) => $"{Path} 重复声明了 {Symbol}。可先停用此项对照材质显示。",
        (ResourceWarningKind.DuplicateMaterialKey, true) => $"{Path} declares {Symbol} more than once. Disable the item to compare the material.",
        (ResourceWarningKind.ParticleReference, false) => $"{Path} 引用了游戏未识别的粒子 {Symbol}。" +
            (Provider is null ? "请核对模型的粒子依赖。" : $"停用的 {Provider} 内也有这个名称，请核对粒子依赖。"),
        (ResourceWarningKind.ParticleReference, true) => $"{Path} refers to the unrecognized particle {Symbol}. " +
            (Provider is null ? "Check the model’s particle requirements." : $"The same name occurs in disabled {Provider}. Check the particle requirements."),
        (ResourceWarningKind.MissingParticleFiles, false) => $"粒子清单声明了 {Symbol} 个游戏报告缺失的文件。请检查配套资源，单独启用清单无法提供这些文件。",
        (ResourceWarningKind.MissingParticleFiles, true) => $"The manifest lists {Symbol} files reported missing by the game. Check the related particle packs. A manifest alone does not provide those files.",
        (ResourceWarningKind.MapRendering, false) => $"运行 {Path} 时，引擎报告顶点格式切换过多，部分场景可能未绘制。请只启用此战役复测，并核对画面。",
        (ResourceWarningKind.MapRendering, true) => $"During {Path}, the engine reported too many vertex format changes. Parts of the scene may be missing. Retest with only this campaign enabled.",
        (ResourceWarningKind.FileCollision, false) => $"游戏报告了同名资源冲突。可在冲突页核对 {Path} 的各个来源，单独启用后对照效果。",
        (ResourceWarningKind.FileCollision, true) => $"The game reported a collision for {Path}. Check its providers in Conflicts and compare them separately.",
        (ResourceWarningKind.MapEntityTargets, false) => $"加载 {Path} 时，游戏未找到模板引用的 {Symbol} 个实体目标。若关卡事件异常，请单独启用此战役复测，并向作者提供关卡名和触发步骤。",
        (ResourceWarningKind.MapEntityTargets, true) => $"During {Path}, the game could not find {Symbol} distinct entity targets referenced by templates. If an event fails, retest with only this campaign and report the map and steps to the author.",
        (ResourceWarningKind.MapMaterials, false) => $"游戏报告 {Path} 的 {Symbol} 个地图材质参数类型不符。请对照该关的实际画面，记录异常位置。",
        (ResourceWarningKind.MapMaterials, true) => $"The engine reported a texture type mismatch for {Symbol} distinct map materials on {Path}. Check the scene and note any visible artifacts.",
        (ResourceWarningKind.MeshFormat, false) => $"引擎报告 {Path} 与网格顶点格式不匹配，这部分模型可能不显示。单独停用对应 MOD 对照画面。",
        (ResourceWarningKind.MeshFormat, true) => $"The engine reported a mesh vertex format mismatch for {Path}. Part of the model may be invisible. Disable the matching mod for comparison.",
        (ResourceWarningKind.UnclosedQuote, false) => $"{Path} 中的引号未闭合，请向作者反馈该资源路径。",
        (ResourceWarningKind.UnclosedQuote, true) => $"{Path} contains an unclosed quote. Report the resource path to the author.",
        (ResourceWarningKind.UnquotedVector, false) => $"{Path} 中存在未加引号的数值向量。游戏在读取这些文件时报告了条件表达式错误。",
        (ResourceWarningKind.UnquotedVector, true) => $"The engine reported a conditional expression error in {Path}. An unquoted numeric vector occurs in the file.",
        (ResourceWarningKind.NumericMaterialKey, false) => $"游戏将 {Path} 中的数字 {Symbol} 读作重复的键名。请核对原始材质里的引号、注释和参数格式。",
        (ResourceWarningKind.NumericMaterialKey, true) => $"The game interpreted {Symbol} as a repeated material key in {Path}. Check quotes, comments and parameter formatting.",
        (ResourceWarningKind.MatchesLimited, false) => $"此包命中较多，仅列出前 {Symbol} 个资源路径。请结合原始日志核对其余项目。",
        (ResourceWarningKind.MatchesLimited, true) => $"Showing the first {Symbol} matching paths for this package. Check the original log for other items.",
        _ => Path,
    };
}

// Follow only identifiers from actual engine warnings. Resource paths in the log are never
// opened as filesystem paths. Inspect a bounded amount of local VPK data without executing it.
internal sealed class LoggedResourceChecks
{
    internal const string ParticleManifest = "particles/particles_manifest.txt";
    private const RegexOptions Rules = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Particle = new(@"unknown particle system\s+""([A-Za-z0-9_.-]{1,100})""", Rules);
    private static readonly Regex Duplicate = new(@"(?:flag|variable)\s+""(\$[A-Za-z0-9_]{1,80}|-?[0-9.]{1,16})""\s+is multiply defined in material\s+""([^""]+)""", Rules);
    private static readonly Regex Parameter = new(@"(?m)^[ \t]*""?(\$[A-Za-z0-9_]{1,80})(?:[ \t""])", Rules);
    private static readonly Regex Vector = new(@"(?m)^[ \t]*""?\$[A-Za-z0-9_]+""?[ \t]+\[[0-9eE.+-]+(?:[ \t]+[0-9eE.+-]+)+\]", Rules);
    private static readonly Regex Mesh = new(@"^Material\s+([a-z0-9_+./\\-]+) does not support vertex format used by the mesh\b", Rules);
    private readonly HashSet<string> _keyValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _conditionals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _materials = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MeshPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _symbols = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingParticles = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CollisionPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(ModGroup Group, string Entry, string Symbol)> _references = [];
    private long _modelBytes = 32 * 1024 * 1024;
    private long _effectBytes = 16 * 1024 * 1024;
    private long _textBytes = 4 * 1024 * 1024;

    public LoggedResourceChecks(IReadOnlyList<string> lines, Regex resourcePath)
    {
        foreach (var line in lines)
        {
            if (CollisionPath(line) is { } path) CollisionPaths.Add(path);
            if (MissingParticlePath(line, resourcePath) is { } missingPath) _missingParticles.Add(missingPath);
            if (line.Contains("KeyValues Error", StringComparison.OrdinalIgnoreCase))
                foreach (Match match in resourcePath.Matches(line))
                {
                    var entry = match.Groups[1].Value.Replace('\\', '/');
                    _keyValues.Add(entry);
                    if (line.Contains("KV Conditional Evaluation Error", StringComparison.OrdinalIgnoreCase))
                        _conditionals.Add(entry);
                }
            if (Mesh.Match(line) is { Success: true } mesh)
                MeshPaths.Add(MaterialPath(mesh.Groups[1].Value));
            if (Duplicate.Match(line) is { Success: true } key)
            {
                var entry = MaterialPath(key.Groups[2].Value);
                if (!_materials.TryGetValue(entry, out var flags))
                    _materials.Add(entry, flags = new(StringComparer.OrdinalIgnoreCase));
                flags.Add(key.Groups[1].Value);
            }
            if (_symbols.Count < 8 && Particle.Match(line) is { Success: true } missing)
                _symbols.TryAdd(missing.Groups[1].Value, null);
        }
    }

    public bool HasParticleWarnings => _symbols.Count != 0;

    private static string? MissingParticlePath(string line, Regex resourcePath)
    {
        const string prefix = "Particles: Missing ";
        if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var value = line.AsSpan(prefix.Length).TrimStart();
        if (!value.IsEmpty && value[0] is '\'' or '"')
        {
            // Only a delimited filename can safely include spaces or precede a repeat count.
            var length = value[1..].IndexOf(value[0]);
            if (length <= 0) return null;
            var path = value.Slice(1, length).TrimStart("!*".AsSpan()).ToString().Replace('\\', '/');
            return path.StartsWith("particles/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith(".pcf", StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        var match = resourcePath.Match(line);
        return match.Success && match.Value.EndsWith(".pcf", StringComparison.OrdinalIgnoreCase)
            ? match.Value.Replace('\\', '/') : null;
    }

    private int CountMissingParticleFiles(string contents)
    {
        try
        {
            // Parse the decoded manifest in memory. Never supply a loader for external directives.
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contents));
            var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            var root = kv.Deserialize(stream, new KVSerializerOptions { HasEscapeSequences = false }).Root;
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in root.Children)
            {
                if (!string.Equals(field.Key, "file", StringComparison.OrdinalIgnoreCase) ||
                    field.Value?.ValueType != KVValueType.String) continue;
                var path = field.Value.ToString(System.Globalization.CultureInfo.InvariantCulture).TrimStart('!', '*').Replace('\\', '/');
                if (_missingParticles.Contains(path)) matches.Add(path);
            }
            return matches.Count;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed manifest cannot prove a dependency. Keep other findings from the package.
            return 0;
        }
    }

    private static string MaterialPath(string input)
    {
        var path = input.Replace('\\', '/').TrimStart('/');
        if (!path.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) path = "materials/" + path;
        return path.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase) ? path : path + ".vmt";
    }

    public static string? CollisionPath(string line)
    {
        const string marker = " collides in VPKs:";
        if (!line.StartsWith("File ", StringComparison.OrdinalIgnoreCase)) return null;
        var end = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (end is < 6 or > 520) return null;
        var path = line[5..end].Trim(' ', '"').Replace('\\', '/').ToLowerInvariant();
        return path.Contains('/') && !path.StartsWith('/') && !path.Contains("..", StringComparison.Ordinal) &&
            !path.Contains(':') && !path.Any(char.IsControl) && !ConflictGrouping.IsBenignPath(path) ? path : null;
    }
    public bool HasMissingParticles => _missingParticles.Count > 0;
    public bool NeedsTextCheck(string path) => _keyValues.Contains(path) || _materials.ContainsKey(path)
        || path == ParticleManifest && HasMissingParticles;

    private static byte[]? ReadLimited(Package package, PackageEntry entry, ref long budget, int maximum)
    {
        var size = (long)entry.Length + (entry.SmallData?.Length ?? 0);
        if (size <= 0 || size > budget || size > maximum) return null;
        budget -= size;
        package.ReadEntry(entry, out var data, validateCrc: true);
        return data?.LongLength == size ? data : null;
    }

    public List<ResourceWarning> CheckText(ModGroup group, IReadOnlyList<string> hits)
    {
        var found = new List<ResourceWarning>();
        if (_textBytes <= 0) return found;
        var targets = hits.Where(NeedsTextCheck).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return found;
        try
        {
            using var pkg = Package.Open(group.Primary.FullName, StringComparison.OrdinalIgnoreCase);
            if (pkg.Entries is null) return found;
            foreach (var item in pkg.Entries.Values.SelectMany(p => p))
            {
                var path = item.GetFullPath().Replace('\\', '/').ToLowerInvariant();
                if (!targets.Contains(path)) continue;
                var raw = ReadLimited(pkg, item, ref _textBytes, 512 * 1024);
                if (raw is null) continue;
                var contents = DecodeResource(raw);
                if (path == ParticleManifest && HasMissingParticles)
                {
                    var count = CountMissingParticleFiles(contents);
                    if (count > 0) found.Add(new(ResourceWarningKind.MissingParticleFiles, path,
                        count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                if (_keyValues.Contains(path) && InspectBraces(contents) is { } problem)
                    found.Add(new(problem, path));
                if (_conditionals.Contains(path) && Vector.IsMatch(contents))
                    found.Add(new(ResourceWarningKind.UnquotedVector, path));
                if (_materials.TryGetValue(path, out var flags))
                {
                    var duplicates = Parameter.Matches(contents).Select(m => m.Groups[1].Value)
                        .GroupBy(key => key, StringComparer.OrdinalIgnoreCase).Where(keys => keys.Skip(1).Any())
                        .Select(keys => keys.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var flag in flags)
                    {
                        if (duplicates.Contains(flag)) found.Add(new(ResourceWarningKind.DuplicateMaterialKey, path, flag));
                        else if (!flag.StartsWith('$') && flag.Any(char.IsAsciiDigit) && contents.Contains(flag, StringComparison.Ordinal))
                            found.Add(new(ResourceWarningKind.NumericMaterialKey, path, flag));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Path matches remain useful. */ }
        return found;
    }

    internal static string DecodeResource(byte[] raw)
    {
        try
        {
            using var stream = new StreamReader(new MemoryStream(raw), new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true);
            return stream.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            // Chinese workshop packages may still use GBK. Do not change the process-wide
            // encoding provider or reinterpret valid UTF-8.
            var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936, EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return gbk?.GetString(raw) ?? string.Empty;
        }
    }

    internal static ResourceWarningKind? InspectBraces(string text)
    {
        var depth = 0;
        var quoted = false;
        var fullWidth = false;
        var comment = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (comment)
            {
                if (c is '\n' or '\r') comment = false;
                continue;
            }
            if (quoted && c == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\') { ++i; continue; }
            if (c == '"') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { comment = true; continue; }
            if (c is '｝' or '｛') fullWidth = true;
            if (c == '{') ++depth;
            if (c == '}') --depth;
        }
        if (fullWidth) return ResourceWarningKind.FullWidthBrace;
        if (quoted) return ResourceWarningKind.UnclosedQuote;
        return depth > 0 ? ResourceWarningKind.MissingBrace : null;
    }

    public IReadOnlyDictionary<string, ResourceWarning[]> TraceParticles(IEnumerable<ModGroup> groups, AddonListDocument list)
    {
        if (!HasParticleWarnings) return new Dictionary<string, ResourceWarning[]>();
        foreach (var group in groups.Where(g => g.HasIndex)
                     .OrderByDescending(g => g.RelativeKey == ConflictOverrideService.PatchFileName).Take(512))
        {
            var on = list.Find(group.RelativeKey)?.Enabled;
            if (on is null || (on.Value ? _modelBytes : _effectBytes) <= 0) continue;
            try
            {
                using var pkg = Package.Open(group.Primary.FullName, StringComparison.OrdinalIgnoreCase);
                if (pkg.Entries is null || !pkg.Entries.TryGetValue(on.Value ? "mdl" : "pcf", out var entries)) continue;
                foreach (var entry in entries)
                {
                    var path = entry.GetFullPath().Replace('\\', '/').ToLowerInvariant();
                    if (!path.StartsWith(on.Value ? "models/" : "particles/", StringComparison.Ordinal)) continue;
                    var bytes = on.Value ? ReadLimited(pkg, entry, ref _modelBytes, 4 * 1024 * 1024)
                        : ReadLimited(pkg, entry, ref _effectBytes, 4 * 1024 * 1024);
                    if (bytes is null) continue;
                    foreach (var name in _symbols.Keys)
                    {
                        if (!ContainsToken(bytes, name, on.Value)) continue;
                        if (on.Value) _references.Add((group, path, name));
                        else _symbols[name] ??= group.RelativeKey;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* One unreadable VPK cannot suppress other results. */ }
        }
        return _references.GroupBy(r => r.Group.Key).ToDictionary(g => g.Key, g => g.Take(4).Select(r =>
            new ResourceWarning(ResourceWarningKind.ParticleReference, r.Entry, r.Symbol, _symbols[r.Symbol])).ToArray());
    }

    private static bool ContainsToken(byte[] bytes, string name, bool model)
    {
        var token = Encoding.ASCII.GetBytes(name);
        ReadOnlySpan<byte> data = bytes;
        var offset = 0;
        while (offset < data.Length)
        {
            var relative = data[offset..].IndexOf(token);
            if (relative < 0) break;
            var start = offset + relative;
            var end = start + token.Length;
            if ((start == 0 || data[start - 1] == 0) &&
                (end == data.Length || data[end] == 0 || model && data[end] is 32 or 9)) return true;
            offset = end;
        }
        return false;
    }
}
