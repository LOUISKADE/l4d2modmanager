using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace L4D2Mods.Infrastructure.Configuration;

/// <summary>addonlist.txt 中的一条记录，保留其词法位置以便后续最小修改写回。</summary>
public sealed record AddonListEntry
{
    /// <summary>原始键，例如 <c>workshop\3254847741.vpk</c>（保留反斜杠原样）。</summary>
    public required string Key { get; init; }

    /// <summary>标准化键（反斜杠统一为 <c>/</c>，小写），用于查找。</summary>
    public required string NormalizedKey { get; init; }

    /// <summary>原始值文本，<c>"0"</c> 或 <c>"1"</c>。</summary>
    public required string RawValue { get; init; }

    public required bool Enabled { get; init; }

    /// <summary>1 基行号，用于写回时定位。</summary>
    public required int LineNumber { get; init; }

    /// <summary>值在行内的起始列（0 基），写回时只替换这一段。</summary>
    public int ValueColumn { get; init; }

    /// <summary>值的原始长度。</summary>
    public int ValueLength { get; init; }
}

/// <summary>
/// addonlist.txt 的只读快照。保留原始字节与摘要，写回时以它们做基线与差异合并。
/// </summary>
public sealed class AddonListDocument
{
    public required string Path { get; init; }

    public required bool Exists { get; init; }

    public required byte[] RawBytes { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>检测到的编码：utf-8 / utf-8-bom / utf-16le / utf-16be / ascii / ansi-{codePage} / unknown。</summary>
    public required string EncodingName { get; init; }

    /// <summary>换行风格：CRLF / LF / MIXED / NONE。</summary>
    public required string NewlineStyle { get; init; }

    public required IReadOnlyList<AddonListEntry> Entries { get; init; }

    /// <summary>解码后的完整文本。写回时以它为基线做行级最小修改。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>解析失败或发现歧义时的说明。只读阶段不改写，故仅提示。</summary>
    public string? Problem { get; init; }

    internal bool OnlyDuplicateKeys { get; init; }
    internal bool AmbiguousComments { get; init; }
    // With no matching non-ASCII names, UTF-8 is a display choice only.
    internal bool UnconfirmedNames { get; init; }
    internal const string EncodingHelp = "请恢复对应 MOD 后刷新，或核对文件名并将清单另存为带 BOM 的 UTF-8。";
    internal string? FileIdentity { get; set; }
    internal long? LastWriteUtcTicks { get; set; }

    /// <summary>相同字节在不同的文件库存下可能解出不同键。授权检查还须另外核对文件摘要。</summary>
    public bool HasSameSemantics(AddonListDocument? other)
    {
        if (other is null || Problem is not null || other.Problem is not null || Exists != other.Exists ||
            EncodingName != other.EncodingName || UnconfirmedNames != other.UnconfirmedNames ||
            Entries.Count != other.Entries.Count) return false;
        for (var i = 0; i < Entries.Count; i++)
        {
            var a = Entries[i];
            var b = other.Entries[i];
            if (a.NormalizedKey != b.NormalizedKey || a.Enabled != b.Enabled) return false;
        }
        return true;
    }

    internal bool MatchesSnapshot(AddonListDocument? other) =>
        other is not null && Sha256 == other.Sha256 && HasSameSemantics(other);

    private Dictionary<string, AddonListEntry>? _index;

    /// <summary>按标准化键查启停状态。</summary>
    public AddonListEntry? Find(string key)
    {
        _index ??= BuildIndex();
        return _index.TryGetValue(Normalize(key), out var entry) ? entry : null;
    }

    private Dictionary<string, AddonListEntry> BuildIndex()
    {
        var dict = new Dictionary<string, AddonListEntry>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            // 重复键仍由 Problem 阻止写入，预览与显式修复均保留末项。
            dict[entry.NormalizedKey] = entry;
        }

        return dict;
    }

    // Validate the logical key after unescaping. A single backslash is a separator,
    // while a doubled one in the file may be its escaped representation.
    internal static bool IsValidKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var separator = true;
        foreach (var c in key)
        {
            if (c == '"' || char.IsControl(c)) return false;
            var nextSeparator = c is '/' or '\\';
            if (separator && nextSeparator) return false;
            separator = nextSeparator;
        }
        return !separator;
    }

    public static string Normalize(string key) =>
        key.Replace('\\', '/').Trim().ToLowerInvariant();
}

/// <summary>读取 addonlist.txt。只读：绝不写入。</summary>
public sealed class AddonListReader
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    private static readonly Regex EntryRegex = new(
        "^\\s*\"(?<key>(?:[^\"\\\\]|\\\\.)*)\"\\s+\"(?<value>[^\"]*)\"",
        RegexOptions.Compiled);

    internal const int MaxFileBytes = 8 * 1024 * 1024;

    internal static byte[] ReadBytes(FileStream file)
    {
        var length = file.Length;
        if (length > MaxFileBytes) throw new IOException("清单超过 8 MiB 上限，请先检查文件内容。");
        var raw = new byte[(int)length];
        file.ReadExactly(raw);
        return raw;
    }

    public AddonListDocument Read(string path) => Read(path, null);

    // The watcher only observes changes. It must never hold off a game save or
    // an editor's rename. These samples are not used to authorize writes.
    internal AddonListDocument Observe(string path) => ReadCore(path, null, false, observeOnly: true);

    internal AddonListDocument Read(string path, IEnumerable<string>? knownKeys, bool captureStamp = false) =>
        ReadCore(path, knownKeys, captureStamp, observeOnly: false);

    private static AddonListDocument ReadCore(string path, IEnumerable<string>? knownKeys, bool captureStamp, bool observeOnly)
    {
        if (!File.Exists(path))
        {
            return new AddonListDocument
            {
                Path = path,
                Exists = false,
                RawBytes = Array.Empty<byte>(),
                Sha256 = string.Empty,
                EncodingName = "none",
                NewlineStyle = "none",
                Entries = Array.Empty<AddonListEntry>(),
                Text = string.Empty,
            };
        }

        try
        {
            var share = observeOnly ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, share);
            if (observeOnly)
            {
                var start = File.GetLastWriteTimeUtc(file.SafeFileHandle);
                var bytes = ReadBytes(file);
                if (bytes.Length != file.Length || start != File.GetLastWriteTimeUtc(file.SafeFileHandle))
                    throw new IOException("清单正在写入，等待内容稳定。");
                return Parse(path, bytes, knownKeys);
            }
            var doc = Parse(path, ReadBytes(file), knownKeys);
            if (captureStamp || doc.Problem is not null)
            {
                if (captureStamp && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("无法校验重定向的配置文件。");
                // Bind explicit repair to the exact problem file, including a same-byte external rewrite.
                doc.FileIdentity = Optimization.LocalStagingService.IdentityOf(file.SafeFileHandle);
                doc.LastWriteUtcTicks = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
            }
            return doc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException or NotSupportedException)
        {
            return new AddonListDocument
            {
                Path = path,
                Exists = true,
                RawBytes = Array.Empty<byte>(),
                Sha256 = string.Empty,
                EncodingName = "unknown",
                NewlineStyle = "unknown",
                Entries = Array.Empty<AddonListEntry>(),
                Problem = $"读取失败: {ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    internal static AddonListDocument Parse(string path, byte[] raw, IEnumerable<string>? knownKeys = null,
        uint? ansiCodePage = null)
    {
        var (text, name, problem) = Decode(raw);
        var ambiguousComments = false;
        var unconfirmedNames = false;
        Parsed parsed;
        if (name is "utf-8" or "no-bom")
        {
            var acp = ansiCodePage ?? NativeAnsiCodec.ActiveCodePage;
            var candidates = new List<Parsed>(3);
            if (name == "utf-8") candidates.Add(ParseLines(text, name));
            foreach (var candidate in NativeAnsiCodec.DecodeCandidates(raw, acp))
                candidates.Add(ParseLines(candidate.Text, candidate.Name));

            if (candidates.Count == 0)
            {
                problem = "文件不是有效 UTF-8 或可无损还原的 ANSI/GBK，请核对原始编码。";
                parsed = ParseLines(Encoding.Latin1.GetString(raw), "unknown");
            }
            else
            {
                var first = candidates[0];
                // A malformed alternative cannot veto a well-formed list. Keep the primary
                // diagnostic if none of the reversible decodings is structurally usable.
                candidates.RemoveAll(c => c.Problem is not null && !c.OnlyDuplicates);
                if (candidates.Count == 0)
                    parsed = first;
                else if (ResolveEncoding(path, candidates, knownKeys, acp, out ambiguousComments, out unconfirmedNames) is { } resolved)
                    parsed = resolved;
                else
                {
                    problem = "清单文件名无法唯一匹配本地 MOD。" + AddonListDocument.EncodingHelp;
                    parsed = new Parsed(text, "unknown", [], null, false);
                }
            }
        }
        else parsed = ParseLines(text, name);

        var newlineStyle = parsed.Text.Contains("\r\n", StringComparison.Ordinal)
            ? (parsed.Text.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n') ? "MIXED" : "CRLF")
            : (parsed.Text.Contains('\n') ? "LF" : "NONE");
        return new AddonListDocument
        {
            Path = path, Exists = true, RawBytes = raw, Sha256 = Convert.ToHexString(SHA256.HashData(raw)),
            Text = parsed.Text, EncodingName = parsed.Encoding, NewlineStyle = newlineStyle,
            Entries = parsed.Entries, Problem = problem ?? parsed.Problem,
            OnlyDuplicateKeys = problem is null && parsed.OnlyDuplicates,
            AmbiguousComments = ambiguousComments,
            UnconfirmedNames = unconfirmedNames,
        };
    }

    private static Parsed? ResolveEncoding(string path, List<Parsed> candidates, IEnumerable<string>? knownKeys,
        uint acp, out bool ambiguousComments, out bool unconfirmedNames)
    {
        ambiguousComments = false;
        unconfirmedNames = false;
        var first = candidates[0];
        if (candidates.Any(c => c.Entries.Count != first.Entries.Count)) return null;

        var sameKeys = candidates.Count == 1 || candidates.Skip(1).All(c =>
            c.Entries.Select(e => e.Key).SequenceEqual(first.Entries.Select(e => e.Key)));
        if (sameKeys)
        {
            // UTF-8 is first if valid. Alternative interpretations of comments alone
            // do not prevent adding a UTF-8 key, since all existing bytes are preserved.
            if (first.Encoding == "utf-8") return first;
            ambiguousComments = candidates.Any(c => c.Text != first.Text);
            if (!first.Entries.Any(e => !Ascii.IsValid(e.Key))) return first;
        }

        HashSet<string> files;
        try
        {
            files = Inventory(path, first.Entries, knownKeys)
                .Select(AddonListDocument.Normalize).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (sameKeys)
        {
            // A mixed-encoding comment may exclude every candidate except an unrelated ACP.
            // Matching ASCII keys says nothing about the remaining non-ASCII interpretation.
            if (!first.Entries.Any(e => !Ascii.IsValid(e.Key) && files.Contains(e.NormalizedKey)) ||
                !NativeAnsiCodec.TryParseAnsiCodePage(first.Encoding, out var cp)) return null;

            // A genuine match on one ANSI row must not hide a different installed
            // filename on a mixed-encoding row. Only recheck unmatched non-ASCII rows.
            foreach (var entry in first.Entries)
            {
                if (Ascii.IsValid(entry.Key) || files.Contains(entry.NormalizedKey)) continue;
                if (!NativeAnsiCodec.TryEncodeStrict(entry.Key, cp, out var bytes)) return null;
                if (System.Text.Unicode.Utf8.IsValid(bytes) &&
                    files.Contains(AddonListDocument.Normalize(StrictUtf8.GetString(bytes)))) return null;
                if (NativeAnsiCodec.DecodeCandidates(bytes, acp).Any(c =>
                    c.Name != first.Encoding && files.Contains(AddonListDocument.Normalize(c.Text)))) return null;
            }
            return first;
        }

        // Only differences between candidates can identify an encoding.
        var possible = candidates.ToList();
        var hasEvidence = false;
        for (var i = 0; i < first.Entries.Count; i++)
        {
            if (candidates.All(c => c.Entries[i].Key == first.Entries[i].Key) ||
                !candidates.Any(c => files.Contains(c.Entries[i].NormalizedKey))) continue;
            hasEvidence = true;
            possible.RemoveAll(c => !files.Contains(c.Entries[i].NormalizedKey));
            if (possible.Count == 0) return null;
        }
        if (hasEvidence) return possible.Count == 1 ? possible[0] : null;

        // Deleted MODs need not block unrelated Workshop toggles. Preserve the
        // original bytes and restrict edits to ASCII rows shared by every parse.
        if (first.Encoding != "utf-8" || candidates.Any(c => c.Problem is not null) ||
            !first.Entries.Any(e => Ascii.IsValid(e.Key))) return null;
        unconfirmedNames = true;
        return first;
    }

    // Never use a key from the document as a path. Discovery already supplies all
    // VPKs (including split members), but unpacked MODs also have directory keys.
    private static IEnumerable<string> Inventory(string path, List<AddonListEntry> entries, IEnumerable<string>? knownKeys)
    {
        if (knownKeys is not null)
            foreach (var key in knownKeys) yield return key;

        var checkDirectories = entries.Any(e => !Ascii.IsValid(e.Key) &&
            !e.NormalizedKey.EndsWith(".vpk", StringComparison.Ordinal));
        if (knownKeys is not null && !checkDirectories) yield break;
        if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) is not { } folder) yield break;
        var addons = Path.Combine(folder, "addons");
        if (!Directory.Exists(addons)) yield break;

        foreach (var prefix in new[] { "", "workshop/" })
        {
            if (prefix.Length > 0 && !entries.Any(e => e.NormalizedKey.StartsWith(prefix, StringComparison.Ordinal)))
                continue;
            var root = Path.Combine(addons, prefix);
            if (prefix.Length > 0 && !Directory.Exists(root)) continue;
            if (knownKeys is null)
                foreach (var file in Directory.EnumerateFiles(root, "*.vpk"))
                    yield return prefix + Path.GetFileName(file);
            if (checkDirectories)
                foreach (var dir in Directory.EnumerateDirectories(root))
                    yield return prefix + Path.GetFileName(dir);
        }
    }

    private sealed record Parsed(string Text, string Encoding, List<AddonListEntry> Entries,
        string? Problem, bool OnlyDuplicates);

    private enum Section { Header, OpeningBrace, Entries, Done }

    private static Parsed ParseLines(string text, string name)
    {
        var entries = new List<AddonListEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? issue = null;
        var duplicates = 0;
        var section = Section.Header;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.Trim();
            if (line.Any(c => char.IsControl(c) && c != '\t'))
                issue ??= $"第 {i + 1} 行含有控制字符。";
            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;

            if (section == Section.Header)
            {
                const string header = "\"AddonList\"";
                if (!trimmed.StartsWith(header, StringComparison.OrdinalIgnoreCase))
                {
                    issue ??= "缺少 AddonList 根节点。";
                    continue;
                }
                section = Section.OpeningBrace;
                trimmed = trimmed[header.Length..].TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            }

            if (section == Section.OpeningBrace && trimmed[0] == '{')
            {
                section = Section.Entries;
                trimmed = trimmed[1..].TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            }
            if (section == Section.Entries && trimmed[0] == '}')
            {
                section = Section.Done;
                trimmed = trimmed[1..].TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            }
            if (section != Section.Entries)
            {
                issue ??= $"第 {i + 1} 行不在唯一的 AddonList 根块内。";
                continue;
            }

            // An opaque single token is preserved verbatim. Never ignore braces or a broken key/value.
            if (trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) continue;

            // Parse both quoted tokens before recognizing // as the start of a comment.
            var match = EntryRegex.Match(line);
            if (!match.Success)
            {
                issue ??= $"第 {i + 1} 行字符串未闭合或不是独立的键值行。";
                continue;
            }
            var tail = line.AsSpan(match.Length).TrimStart();
            var key = match.Groups["key"].Value.Replace("\\\\", "\\", StringComparison.Ordinal);
            var value = match.Groups["value"];
            var rawValue = value.Value.Trim();
            if ((!tail.IsEmpty && !tail.StartsWith("//", StringComparison.Ordinal)) ||
                !AddonListDocument.IsValidKey(key) || rawValue is not ("0" or "1"))
            {
                issue ??= $"第 {i + 1} 行条目格式不明确。";
                continue;
            }

            var normalized = AddonListDocument.Normalize(key);
            if (!seen.Add(normalized)) duplicates++;
            entries.Add(new AddonListEntry
            {
                Key = key, NormalizedKey = normalized, RawValue = rawValue, Enabled = rawValue == "1",
                LineNumber = i + 1, ValueColumn = value.Index, ValueLength = value.Length,
            });
        }

        if (section != Section.Done)
            issue ??= string.IsNullOrWhiteSpace(text) ? "文件为空（可能正在写入）" : "根块缺失或花括号未配对。";
        var onlyDuplicates = issue is null && duplicates > 0;
        if (onlyDuplicates) issue = $"清单含 {duplicates} 个重复键，已暂停自动写入。";
        return new Parsed(text, name, entries, issue, onlyDuplicates);
    }

    private static (string Text, string Name, string? Problem) Decode(byte[] raw)
    {
        // 先排除 UTF-32 BOM，避免 FF FE 00 00 被误判为 UTF-16LE BOM（FF FE）
        if (raw.Length >= 4
            && ((raw[0] == 0xFF && raw[1] == 0xFE && raw[2] == 0x00 && raw[3] == 0x00)
                || (raw[0] == 0x00 && raw[1] == 0x00 && raw[2] == 0xFE && raw[3] == 0xFF)))
        {
            return (Encoding.Latin1.GetString(raw), "unknown",
                "文件为 UTF-32 编码，暂不支持自动改写；为避免破坏原编码，仅只读展示并拒绝自动写回");
        }

        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            try
            {
                // 严格解码：带 UTF-8 BOM 但正文/注释混入 GBK 或非法字节时，绝不能静默替换为 U+FFFD 后写回。
                return (StrictUtf8.GetString(raw, 3, raw.Length - 3), "utf-8-bom", null);
            }
            catch (DecoderFallbackException)
            {
                return (Encoding.Latin1.GetString(raw, 3, raw.Length - 3), "unknown",
                    "文件带有 UTF-8 BOM，但内容不是有效 UTF-8（可能混入 GBK/ANSI 或非法字节）；为避免产生乱码，仅只读展示并拒绝自动写回");
            }
        }

        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            if ((raw.Length - 2) % 2 != 0)
            {
                return (Encoding.Latin1.GetString(raw, 2, raw.Length - 2), "unknown",
                    "文件带有 UTF-16LE BOM，但字节长度不完整；为避免产生乱码，仅只读展示并拒绝自动写回");
            }

            try
            {
                return (StrictUtf16Le.GetString(raw, 2, raw.Length - 2), "utf-16le", null);
            }
            catch (DecoderFallbackException)
            {
                return (Encoding.Latin1.GetString(raw, 2, raw.Length - 2), "unknown",
                    "文件带有 UTF-16LE BOM，但包含非法 UTF-16 序列（如孤立代理项）；为避免产生乱码，仅只读展示并拒绝自动写回");
            }
        }

        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            if ((raw.Length - 2) % 2 != 0)
            {
                return (Encoding.Latin1.GetString(raw, 2, raw.Length - 2), "unknown",
                    "文件带有 UTF-16BE BOM，但字节长度不完整；为避免产生乱码，仅只读展示并拒绝自动写回");
            }

            try
            {
                return (StrictUtf16Be.GetString(raw, 2, raw.Length - 2), "utf-16be", null);
            }
            catch (DecoderFallbackException)
            {
                return (Encoding.Latin1.GetString(raw, 2, raw.Length - 2), "unknown",
                    "文件带有 UTF-16BE BOM，但包含非法 UTF-16 序列（如孤立代理项）；为避免产生乱码，仅只读展示并拒绝自动写回");
            }
        }

        if (Array.TrueForAll(raw, b => b < 0x80))
            return (Encoding.ASCII.GetString(raw), "ascii", null);
        try { return (StrictUtf8.GetString(raw), "utf-8", null); }
        catch (DecoderFallbackException) { return (string.Empty, "no-bom", null); }
    }
}
