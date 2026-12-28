using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;

namespace L4D2Mods.Infrastructure.Conflicts;

public sealed partial class ConflictOverrideService
{
    // 支持 Valve VMT 合法的有引号与无引号两种写法（实测 1,500+ 工坊 VMT 使用无引号 $basetexture / $bumpmap）
    private static readonly Regex VmtTextureRefRegex = new(
        @"(?:^|\s)""?\$(?:basetexture|basetexture2|bumpmap|bumpmap2|detail|selfillummask|envmapmask|phongexponenttexture|lightwarptexture|iris|corneatexture|envmap)""?\s+""?([^""\s\}]+)""?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex VmtIncludeRefRegex = new(
        @"(?:^|\s)""?include""?\s+""?([^""\s\}]+)""?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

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

                var text = DecodeTextWithBom(bytes);
                foreach (Match m in VmtTextureRefRegex.Matches(text))
                {
                    var rel = m.Groups[1].Value.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                    if (string.IsNullOrEmpty(rel)) continue;
                    if (!rel.StartsWith("materials/", StringComparison.Ordinal))
                    {
                        rel = "materials/" + rel;
                    }

                    if (!rel.EndsWith(".vtf", StringComparison.Ordinal))
                    {
                        rel += ".vtf";
                    }

                    if (allEntries.ContainsKey(rel))
                    {
                        result.Add(rel);
                    }
                }

                if (depth < 4)
                {
                    foreach (Match inc in VmtIncludeRefRegex.Matches(text))
                    {
                        var relInc = inc.Groups[1].Value.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                        if (string.IsNullOrEmpty(relInc)) continue;
                        if (!relInc.StartsWith("materials/", StringComparison.Ordinal))
                        {
                            relInc = "materials/" + relInc;
                        }

                        if (!relInc.EndsWith(".vmt", StringComparison.Ordinal))
                        {
                            relInc += ".vmt";
                        }

                        if (allEntries.ContainsKey(relInc) && visitedVmts.Add(relInc))
                        {
                            result.Add(relInc);
                            vmtQueue.Enqueue((relInc, depth + 1));
                        }
                    }
                }
            }
        }

        return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string DecodeTextWithBom(byte[] bytes)
    {
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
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
        var wanted = new HashSet<string>(paths.Select(p => p.Replace('\\', '/').TrimStart('/').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var count = 0;

        using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
        foreach (var (_, entries) in pkg.Entries ?? throw new InvalidDataException("VPK 缺少目录索引"))
        {
            foreach (var entry in entries)
            {
                var p = (entry.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                if (!wanted.Contains(p)) continue;

                target[p] = reads.Read(pkg, entry, p, retain: true);
                count++;
            }
        }

        return count;
    }
}
