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

    /// <summary>检测到的编码：utf-8 / utf-8-bom / utf-16le / utf-16be / ascii / unknown。</summary>
    public required string EncodingName { get; init; }

    /// <summary>换行风格：CRLF / LF / MIXED / NONE。</summary>
    public required string NewlineStyle { get; init; }

    public required IReadOnlyList<AddonListEntry> Entries { get; init; }

    /// <summary>解码后的完整文本。写回时以它为基线做行级最小修改。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>解析失败或发现歧义时的说明。只读阶段不改写，故仅提示。</summary>
    public string? Problem { get; init; }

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
            // 重复键属于必须提示的歧义，保留首条但记录问题
            dict.TryAdd(entry.NormalizedKey, entry);
        }

        return dict;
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

    private static readonly Regex InlineCommentRegex = new(@"//.*$", RegexOptions.Compiled);

    public AddonListDocument Read(string path)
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

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (Exception ex)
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

        return Parse(path, raw);
    }

    internal static AddonListDocument Parse(string path, byte[] raw)
    {
        var (text, encodingName, decodeProblem) = Decode(raw);
        var newlineStyle = text.Contains("\r\n", StringComparison.Ordinal)
            ? (text.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal) ? "MIXED" : "CRLF")
            : (text.Contains('\n', StringComparison.Ordinal) ? "LF" : "NONE");

        var entries = new List<AddonListEntry>();
        var duplicates = new List<string>();
        var problems = new List<string>();
        if (decodeProblem is not null)
        {
            problems.Add(decodeProblem);
        }

        var structureProblem = ValidateStructure(text);
        if (structureProblem is not null)
        {
            problems.Add(structureProblem);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = text.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var withoutComment = InlineCommentRegex.Replace(line, string.Empty);
            var match = EntryRegex.Match(withoutComment);
            if (!match.Success)
            {
                var trimmed = withoutComment.TrimStart();
                if (trimmed.StartsWith('"') && !trimmed.StartsWith("\"AddonList\"", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"第 {i + 1} 行的键值不完整，已暂停自动写入。");
                continue;
            }

            var key = match.Groups["key"].Value.Replace("\\\\", "\\", StringComparison.Ordinal);
            var rawValue = match.Groups["value"].Value.Trim();
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)
                || rawValue is not ("0" or "1") || withoutComment.AsSpan(match.Index + match.Length).Trim().Length != 0)
                problems.Add($"第 {i + 1} 行的条目格式不明确，已暂停自动写入。");
            var normalized = AddonListDocument.Normalize(key);

            if (!seen.Add(normalized))
            {
                duplicates.Add($"第 {i + 1} 行重复键: {key}");
            }

            entries.Add(new AddonListEntry
            {
                Key = key,
                NormalizedKey = normalized,
                RawValue = rawValue,
                Enabled = rawValue == "1",
                LineNumber = i + 1,
                ValueColumn = match.Groups["value"].Index,
                ValueLength = match.Groups["value"].Length,
            });
        }

        var allProblems = problems.Concat(duplicates).ToList();
        return new AddonListDocument
        {
            Path = path,
            Exists = true,
            RawBytes = raw,
            Sha256 = Convert.ToHexString(SHA256.HashData(raw)),
            EncodingName = encodingName,
            NewlineStyle = newlineStyle,
            Entries = entries,
            Text = text,
            Problem = allProblems.Count > 0 ? string.Join("; ", allProblems) : null,
        };
    }

    private static (string Text, string EncodingName, string? Problem) Decode(byte[] raw)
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

        var isAscii = Array.TrueForAll(raw, b => b < 0x80);
        try
        {
            // 严格解码：无 BOM 的 GBK/ANSI 文件不能静默替换成 U+FFFD 后再按 UTF-8 写回。
            return (StrictUtf8.GetString(raw), isAscii ? "ascii" : "utf-8", null);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1.GetString(raw), "unknown",
                "文件不是有效 UTF-8（可能是 GBK/ANSI 编码）；为避免破坏原编码，仅只读展示并拒绝自动写回");
        }
    }

    /// <summary>
    /// 最小结构校验：根节点、括号配对、字符串闭合。半写/截断文件即使前几行可解析，
    /// 也不能被当成「其余条目都不存在」的可信状态。未知文本行仍按原契约忽略。
    /// </summary>
    private static string? ValidateStructure(string text)
    {
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            return "文件为空（可能正在写入）";
        }

        if (!trimmed.StartsWith("\"AddonList\"", StringComparison.OrdinalIgnoreCase))
        {
            return "缺少 AddonList 根节点";
        }

        var inString = false;
        var escaped = false;
        var depth = 0;
        var sawBlock = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                if (sawBlock) return "配置存在多个块或嵌套块，无法确认条目所属位置。";
                depth++;
                sawBlock = true;
            }
            else if (c == '}')
            {
                depth--;
                if (depth < 0)
                {
                    return "右花括号多于左花括号";
                }
            }
        }

        if (inString)
        {
            return "存在未闭合的字符串（文件可能被截断）";
        }

        if (depth != 0)
        {
            return "花括号未配对（文件可能被截断）";
        }

        return sawBlock ? null : "缺少根块";
    }
}
