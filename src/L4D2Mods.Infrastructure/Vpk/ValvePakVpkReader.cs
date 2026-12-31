using System.Globalization;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using System.Security.Cryptography;
using System.Text;
using ValveKeyValue;
using ValvePak;

namespace L4D2Mods.Infrastructure.Vpk;

/// <summary>
/// 用 ValvePak 读取 Source VPK。单包损坏只影响自身：错误写进 <see cref="VpkSummary.Error"/>，不抛。
/// </summary>
public sealed class ValvePakVpkReader : IVpkSnapshotReader
{
    private const string AddonInfoName = "addoninfo.txt";
    private const int MaxAddonInfoBytes = 1024 * 1024; // Optional display metadata, not a payload.
    // ValvePak stores the archive span and the preload separately. Never add them in UInt32.
    internal static uint CheckedEntryLength(PackageEntry entry)
    {
        ulong length = (ulong)entry.Length + (uint)(entry.SmallData?.Length ?? 0);
        if (length > uint.MaxValue) throw new InvalidDataException("VPK 条目长度超出可表示范围。");
        return (uint)length;
    }

    private const ushort EmbeddedArchiveIndex = 0x7FFF;

    public VpkSummary Read(string vpkPath, CancellationToken cancellationToken = default) =>
        ReadWithEntries(vpkPath, cancellationToken).Summary;

    /// <summary>
    /// 在单次 <see cref="Package.Open"/> 内同时生成目录摘要 <see cref="VpkSummary"/> 与条目列表 <see cref="VpkEntryRef"/>，
    /// 并在读写前后比对主文件大小与修改时间以发现读取期间的并发变更。
    /// </summary>
    public VpkDirectorySnapshot ReadWithEntries(string vpkPath, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(vpkPath))
            {
                return Failed("文件不存在");
            }

            var beforeStat = TryCaptureFileStat(vpkPath);

            using var package = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);

            var topLevel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var entryCount = 0;
            var hasMissions = false;
            string? addonInfoRaw = null;
            var digestEntries = new List<(string Path, uint Crc, uint Length, string? PreloadHash)>();
            var entryRefs = new List<VpkEntryRef>();
            var archiveIndices = new SortedSet<int>();

            foreach (var (_, entries) in package.Entries ?? throw new InvalidDataException("VPK 缺少目录索引"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    entryCount++;
                    var rawPath = entry.GetFullPath();
                    var fullPath = (rawPath ?? string.Empty).Replace('\\', '/');
                    var length = CheckedEntryLength(entry);
                    var preloadHash = ComputePreloadHash(entry.SmallData);
                    digestEntries.Add((fullPath, entry.CRC32, length, preloadHash));

                    if (!string.IsNullOrEmpty(rawPath))
                    {
                        entryRefs.Add(new VpkEntryRef
                        {
                            Path = fullPath,
                            Crc32 = entry.CRC32,
                            Length = length,
                            PreloadHash = preloadHash,
                        });
                    }

                    if (entry.ArchiveIndex != EmbeddedArchiveIndex)
                    {
                        archiveIndices.Add(entry.ArchiveIndex);
                    }

                    var slash = fullPath.IndexOf('/', StringComparison.Ordinal);
                    var top = slash > 0 ? fullPath[..slash] : "(root)";
                    topLevel[top] = topLevel.GetValueOrDefault(top) + 1;

                    if (top.Equals("missions", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMissions = true;
                    }

                    if (addonInfoRaw is null && fullPath.Equals(AddonInfoName, StringComparison.OrdinalIgnoreCase))
                    {
                        addonInfoRaw = TryReadText(package, entry, length);
                    }
                }
            }

            var title = string.IsNullOrWhiteSpace(addonInfoRaw) ? null : ParseAddonTitle(addonInfoRaw);
            var summary = new VpkSummary
            {
                EntryCount = entryCount,
                DirectoryDigest = ComputeDirectoryDigest(digestEntries, cancellationToken),
                AddonInfoRaw = addonInfoRaw,
                AddonTitle = title,
                HasMissions = hasMissions,
                TopLevelCounts = topLevel,
                ReferencedArchiveIndices = archiveIndices.ToList(),
            };

            var afterStat = TryCaptureFileStat(vpkPath);
            var changedDuringRead = !beforeStat.HasValue || !afterStat.HasValue || beforeStat.Value != afterStat.Value;

            return new VpkDirectorySnapshot
            {
                Summary = summary,
                Entries = entryRefs,
                FileChangedDuringRead = changedDuringRead,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed($"{ex.GetType().Name}: {ex.Message}");
        }

        static VpkDirectorySnapshot Failed(string error) => new()
        {
            Summary = new VpkSummary { Error = error },
            Entries = Array.Empty<VpkEntryRef>(),
            FileChangedDuringRead = false,
        };
    }

    internal static (long Length, long LastWriteUtcTicks)? TryCaptureFileStat(string vpkPath)
    {
        try
        {
            var info = new FileInfo(vpkPath);
            if (!info.Exists)
            {
                return null;
            }

            return (info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> ListEntries(string vpkPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<string>();
        using var package = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);

        foreach (var (_, entries) in package.Entries ?? throw new InvalidDataException("VPK 缺少目录索引"))
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = entry.GetFullPath();
                if (!string.IsNullOrEmpty(fullPath))
                {
                    result.Add(fullPath.Replace('\\', '/'));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 目录摘要：条目按路径排序后编码「路径|CRC32|长度」，再取 SHA-256。
    /// 只读目录；不读正文。用于在元数据（名字/大小/mtime）没变时做二次确认。
    /// </summary>
    internal static string? ComputeDirectoryDigest(List<(string Path, uint Crc, uint Length, string? PreloadHash)> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var normalized = entries
            .Select(e => (Path: e.Path.ToLowerInvariant(), e.Crc, e.Length, e.PreloadHash))
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToList();

        // 沿用原有 UTF-8 格式，分块计算，避免整份目录同时驻留为字符、字符串和字节数组。
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new StringBuilder(Math.Min(normalized.Count, 64) * 64);
        foreach (var (lower, crc, length, preloadHash) in normalized)
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Append(CultureInfo.InvariantCulture, $"{lower.Length}:{lower}|{crc:X8}|{length:D12}|{preloadHash ?? "-"}\n");
            if (buffer.Length >= 4096) Flush();
        }

        if (buffer.Length > 0) Flush();
        return Convert.ToHexString(hash.GetHashAndReset());

        void Flush()
        {
            hash.AppendData(Encoding.UTF8.GetBytes(buffer.ToString()));
            buffer.Clear();
        }
    }

    public IReadOnlyList<VpkEntryRef> ListEntryDetails(string vpkPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<VpkEntryRef>();
        using var package = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);

        foreach (var (_, entries) in package.Entries ?? throw new InvalidDataException("VPK 缺少目录索引"))
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = entry.GetFullPath();
                if (string.IsNullOrEmpty(fullPath))
                {
                    continue;
                }

                result.Add(new VpkEntryRef
                {
                    Path = fullPath.Replace('\\', '/'),
                    Crc32 = entry.CRC32,
                    // Length 是 archive 段长度，不含 preload；冲突的「大小」必须用 TotalLength。
                    Length = CheckedEntryLength(entry),
                    PreloadHash = ComputePreloadHash(entry.SmallData),
                });
            }
        }

        return result;
    }

    private static string? ComputePreloadHash(byte[]? smallData)
    {
        if (smallData is null || smallData.Length == 0)
        {
            return null;
        }

        return Convert.ToHexString(SHA256.HashData(smallData)).ToLowerInvariant();
    }

    private static string? TryReadText(Package package, PackageEntry entry, uint length)
    {
        if (length is 0 or > MaxAddonInfoBytes) return null;
        try
        {
            package.ReadEntry(entry, out var data, validateCrc: false);
            if (data is null || data.Length == 0)
            {
                return null;
            }

            if (data.Length >= 2)
            {
                if (data[0] == 0xFF && data[1] == 0xFE)
                {
                    return System.Text.Encoding.Unicode.GetString(data, 2, data.Length - 2);
                }

                if (data[0] == 0xFE && data[1] == 0xFF)
                {
                    return System.Text.Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
                }
            }

            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                return System.Text.Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }

            return System.Text.Encoding.UTF8.GetString(data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    // A missing closing quote can make the KV reader consume the following
    // field name. Only strip a separate metadata line, never a word in the title.
    internal static string CleanAddonTitle(string title)
    {
        var last = title.AsSpan().LastIndexOfAny('\r', '\n');
        if (last < 0) return title;
        var next = title[(last + 1)..].Trim().ToLowerInvariant();
        return next is "addonversion" or "addonauthor" or "addondescription" or "addonsteamappid"
            or "addonauthorsteamid" or "addonurl0" or "addontagline"
            || next.StartsWith("addoncontent_", StringComparison.Ordinal)
                ? title[..last].TrimEnd() : title;
    }

    /// <summary>Read KV1 first. A damaged title must end before the next line.</summary>
    internal static string? ParseAddonTitle(string raw)
    {
        try
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw));
            var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            var document = kv.Deserialize(stream);
            var root = document.Root;
            var container = root.Children.FirstOrDefault(c => c.Key.Equals("AddonInfo", StringComparison.OrdinalIgnoreCase)).Value ?? root;
            var titleNode = container.Children.FirstOrDefault(c => c.Key.Equals("addonTitle", StringComparison.OrdinalIgnoreCase)).Value;
            var title = titleNode?.ToString(CultureInfo.InvariantCulture)?.Trim();
            if (!string.IsNullOrWhiteSpace(title))
            {
                return CleanAddonTitle(title);
            }
        }
        catch
        {
            // 落到正则
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            raw,
            @"^[ \t]*(?:(?:""?addoninfo""?[ \t]*)?\{[ \t]*)?""?addonTitle""?[ \t]+""([^""\r\n]*)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        return match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value) ? match.Groups[1].Value.Trim() : null;
    }
}
