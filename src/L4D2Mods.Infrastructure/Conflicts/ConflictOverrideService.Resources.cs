using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Vpk;
using ValveKeyValue;
using ValvePak;

namespace L4D2Mods.Infrastructure.Conflicts;

public sealed partial class ConflictOverrideService
{
    private static readonly HashSet<string> TextureParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "$basetexture", "$basetexture2", "$bumpmap", "$bumpmap2", "$detail", "$selfillummask",
        "$envmapmask", "$phongexponenttexture", "$lightwarptexture", "$iris", "$corneatexture", "$envmap",
    };

    private static List<string> ExtractNormalizedConflictPaths(OverridePreview preview)
    {
        if (preview.ConflictPaths is { Count: > 0 })
        {
            return preview.ConflictPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(NormalizeEntryPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return SplitConflictPaths(preview.ConflictPath);
    }

    private static List<string> SplitConflictPaths(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeEntryPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeEntryPath(string path) =>
        path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>
    /// 确定性依赖解析：
    /// - 若是 .vmt：解析其中的 $basetexture/$bumpmap 等引用，把同包 .vtf 一并纳入；
    /// - 若是 .vtf：若同路径存在同名 .vmt 也一并纳入；
    /// - 若是模型：把同前缀的 .mdl/.vvd/.dx90.vtx/.dx80.vtx/.sw.vtx/.phy 整套纳入。
    /// </summary>
    internal static IReadOnlyList<string> ResolveDependencyPaths(
        string vpkPath,
        string normalizedTarget,
        OverrideTier tier,
        bool throwOnReadError = false)
    {
        try
        {
            using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
            return ResolveDependencyPaths(pkg, IndexEntries(pkg), normalizedTarget, tier);
        }
        catch when (!throwOnReadError)
        {
            return [normalizedTarget];
        }
    }

    private sealed class PatchReads(long limit)
    {
        // 同路径资源可能属于不同来源。CRC 只用于缩小候选范围，必须完整读取、校验并逐字节比较才可复用。
        private readonly Dictionary<(string Path, uint Crc, long Length), List<byte[]>> _retained = new();
        private long _used;

        public byte[] Read(Package package, PackageEntry entry, string path, bool retain)
        {
            var length = CheckedLength(entry, path);
            var key = (path, entry.CRC32, length);
            _retained.TryGetValue(key, out var candidates);
            if (candidates is null) CheckCapacity(length);

            var data = ReadVerified(package, entry, path, length);
            if (candidates is not null)
            {
                foreach (var prior in candidates)
                {
                    if (data.AsSpan().SequenceEqual(prior)) return prior;
                }
                CheckCapacity(length);
            }

            _used += length;
            if (retain)
            {
                if (candidates is null) _retained.Add(key, [data]);
                else candidates.Add(data);
            }
            return data;
        }

        private void CheckCapacity(long length)
        {
            if (length > limit - _used)
                throw new InvalidDataException($"本次补丁资源超过内存预算（{limit / MiB} MiB）。请减少覆盖规则，或改为只保留一个冲突模组。");
        }

        // .vmt 会在发现依赖时先行解码为文本，限制必须在第一次 ReadEntry 前执行。
        public static byte[] ReadMaterial(Package package, PackageEntry entry, string path) =>
            ReadVerified(package, entry, path, CheckedLength(entry, path));

        private static long CheckedLength(PackageEntry entry, string path)
        {
            var length = (long)entry.Length + (entry.SmallData?.Length ?? 0);
            var maximum = path.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase) ? 4 * MiB : 512 * MiB;
            if (length > maximum)
                throw new InvalidDataException($"资源「{path}」超过单个文件的安全上限（{maximum / MiB} MiB）。请改为只保留一个冲突模组。");
            return length;
        }

        private static byte[] ReadVerified(Package package, PackageEntry entry, string path, long length)
        {
            package.ReadEntry(entry, out var bytes, validateCrc: true);
            if (bytes is null || bytes.LongLength != length)
                throw new InvalidDataException($"未能完整读取资源：{path}");
            return bytes;
        }
    }

    private sealed record Selection(
        Dictionary<string, IReadOnlyList<string>> Dependencies,
        List<string> Files,
        Dictionary<string, byte[]> Contents,
        string Digest)
    {
        public Dictionary<string, byte[]> BytesForRule(string path) =>
            Dependencies[path].ToDictionary(key => key, key => Contents[key], StringComparer.OrdinalIgnoreCase);
    }

    private static Selection VerifyPreview(OverridePreview preview, List<string> paths, PatchReads reads)
    {
        if (preview.SelectionDigest is null || paths.Count == 0
            || paths.Any(p => ClassifyTier(p) == OverrideTier.BlockedLogic)
            || paths.Max(ClassifyTier) != preview.Tier)
        {
            throw new InvalidDataException("该选择与安全预览不一致，请刷新模组库后重新预览。");
        }

        var selection = ReadSelection(preview.WinnerVpkPath, preview.WinnerStableKey, paths, reads, keepBytes: true);
        if (selection.Digest != preview.SelectionDigest)
        {
            throw new InvalidDataException($"「{preview.WinnerDisplayName}」的资源或依赖已变化，请刷新模组库后重新预览。");
        }

        return selection;
    }

    // 每组只打开一次包。仅核对实际将写入的资源，避免时间戳未变的替换或单纯正文损坏被漏掉。
    private static Selection ReadSelection(
        string path, string stableKey, List<string> targets, PatchReads reads, bool keepBytes = false)
    {
        using var guard = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pkg = Package.Open(path, StringComparison.OrdinalIgnoreCase);
        var entries = IndexEntries(pkg);
        var dependencies = targets.ToDictionary(p => p,
            p => ResolveDependencyPaths(pkg, entries, p, ClassifyTier(p)), StringComparer.OrdinalIgnoreCase);
        var files = dependencies.Values.SelectMany(group => group).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();

        var contents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { path, stableKey, dependencies }));
        foreach (var file in files)
        {
            if (ClassifyTier(file) == OverrideTier.BlockedLogic || !entries.TryGetValue(file, out var entry))
            {
                throw new InvalidDataException($"资源丢失或无法安全覆盖，请刷新后重新预览：{file}");
            }

            var bytes = reads.Read(pkg, entry, file, keepBytes);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
            if (keepBytes) contents.Add(file, bytes);
        }

        return new Selection(dependencies, files, contents, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static Dictionary<string, PackageEntry> IndexEntries(Package pkg)
    {
        var entries = new Dictionary<string, PackageEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in (pkg.Entries ?? throw new InvalidDataException("VPK 缺少目录索引")).Values)
        {
            foreach (var entry in group)
            {
                var path = NormalizeEntryPath(entry.GetFullPath() ?? string.Empty);
                if (path.Length > 0 && !entries.TryAdd(path, entry))
                    throw new InvalidDataException($"VPK 中存在同名资源，无法确定使用哪一份：{path}");
            }
        }

        return entries;
    }

    private static IReadOnlyList<string> ResolveDependencyPaths(
        Package pkg,
        Dictionary<string, PackageEntry> allEntries,
        string normalizedTarget,
        OverrideTier tier)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedTarget };
        if (tier == OverrideTier.ModelCaution)
        {
            var stem = StripModelExtensions(normalizedTarget);
            if (stem == normalizedTarget) return [normalizedTarget];
            foreach (var extension in ModelExtensions)
            {
                var path = stem + extension;
                if (allEntries.ContainsKey(path))
                {
                    result.Add(path);
                }
            }
        }
        else if (tier == OverrideTier.SafeCosmetic)
        {
            if (normalizedTarget.EndsWith(".vtf", StringComparison.Ordinal))
            {
                var twinVmt = normalizedTarget[..^4] + ".vmt";
                if (allEntries.ContainsKey(twinVmt)) result.Add(twinVmt);
            }

            var vmtQueue = new Queue<(string Path, int Depth)>();
            var visitedVmts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var vmtPath in result.Where(p => p.EndsWith(".vmt", StringComparison.Ordinal)).ToList())
            {
                if (visitedVmts.Add(vmtPath))
                {
                    vmtQueue.Enqueue((vmtPath, 0));
                }
            }

            while (vmtQueue.Count > 0)
            {
                var (vmtPath, depth) = vmtQueue.Dequeue();
                if (!allEntries.TryGetValue(vmtPath, out var entry)) continue;
                var bytes = PatchReads.ReadMaterial(pkg, entry, vmtPath);
                if (bytes.Length == 0) continue;

                foreach (var (path, include) in ReadMaterialReferences(bytes))
                {
                    if (!allEntries.ContainsKey(path)) continue;
                    if (include)
                    {
                        if (depth >= 4 || !visitedVmts.Add(path)) continue;
                        vmtQueue.Enqueue((path, depth + 1));
                    }
                    result.Add(path);
                }
            }
        }

        return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<(string Path, bool Include)> ReadMaterialReferences(byte[] bytes)
    {
        // 保留 Windows 路径中的反斜杠。只解析内存中的键值，禁止按 #include 加载外部文件。
        if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble))
            bytes = Encoding.Convert(Encoding.Unicode, Encoding.UTF8, bytes, 2, bytes.Length - 2);
        else if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble))
            bytes = Encoding.Convert(Encoding.BigEndianUnicode, Encoding.UTF8, bytes, 2, bytes.Length - 2);

        var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        using var stream = new MemoryStream(bytes, offset, bytes.Length - offset, writable: false);
        var pending = new Stack<KVObject>();
        try
        {
            var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            pending.Push(kv.Deserialize(stream, new KVSerializerOptions { HasEscapeSequences = false }).Root);
        }
        catch (KeyValueException)
        {
            // 非标准材质保留原文件，不依据无法解析的文本猜测应覆盖的其他资源。
            yield break;
        }

        while (pending.TryPop(out var node))
        {
            foreach (var (key, value) in node.Children)
            {
                if (value.ValueType == KVValueType.Collection)
                {
                    pending.Push(value);
                    continue;
                }
                if (value.ValueType != KVValueType.String) continue;
                var include = string.Equals(key, "include", StringComparison.OrdinalIgnoreCase);
                if (!include && !TextureParameters.Contains(key)) continue;
                var path = NormalizeEntryPath(value.ToString(CultureInfo.InvariantCulture).Trim());
                if (path.Length == 0) continue;
                if (!path.StartsWith("materials/", StringComparison.Ordinal)) path = "materials/" + path;
                var suffix = include ? ".vmt" : ".vtf";
                if (!path.EndsWith(suffix, StringComparison.Ordinal)) path += suffix;
                yield return (path, include);
            }
        }
    }

    // 先匹配复合扩展名，避免把 weapon.dx90.vtx 误识别成另一个模型 weapon.dx90。
    private static readonly string[] ModelExtensions =
        [".dx90.vtx", ".dx80.vtx", ".sw.vtx", ".vtx", ".mdl", ".vvd", ".phy", ".ani"];

    private static string StripModelExtensions(string path)
    {
        foreach (var suffix in ModelExtensions)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return path[..^suffix.Length];
            }
        }

        return path;
    }

    private static int ExtractEntries(string vpkPath, IReadOnlyList<string> paths, Dictionary<string, byte[]> target, PatchReads reads)
    {
        using var package = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
        var entries = IndexEntries(package);
        foreach (var path in paths.Select(NormalizeEntryPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!entries.TryGetValue(path, out var entry))
                throw new InvalidDataException($"补丁缺少所需资源：{path}");
            target.Add(path, reads.Read(package, entry, path, retain: true));
        }

        return target.Count;
    }
}
