using System.Security.Cryptography;
using System.Text;

namespace L4D2Mods.Infrastructure.Configuration;

public enum AddonChangeKind
{
    NoOp = 0,
    /// <summary>条目已存在，只改值。</summary>
    Set = 1,
    /// <summary>条目不存在，需要追加。</summary>
    Add = 2,
}

/// <summary>一条准备写入的变更。</summary>
public sealed record AddonChange
{
    public required string Key { get; init; }

    /// <summary>原值；条目原本不存在时为 null。</summary>
    public bool? From { get; init; }

    public required bool To { get; init; }

    public required AddonChangeKind Kind { get; init; }

    public override string ToString() =>
        Kind switch
        {
            AddonChangeKind.Add => $"+ {Key} = {(To ? 1 : 0)}",
            AddonChangeKind.Set => $"~ {Key}: {(From == true ? 1 : 0)} → {(To ? 1 : 0)}",
            _ => $"= {Key}",
        };
}

/// <summary>一次计算的结果。**不写盘**，只产出新内容。</summary>
public sealed record AddonEditResult
{
    public required bool Changed { get; init; }

    public required string Text { get; init; }

    public required byte[] Bytes { get; init; }

    public required IReadOnlyList<AddonChange> Changes { get; init; }

    // Exact lines written by this edit, retained only for managed plugin entries.
    internal IReadOnlyDictionary<string, string> InsertedLines { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<string> RemovedKeys { get; init; } = [];
    internal AddonListDocument? RepairSource { get; init; }
    public string? BaselineSha256 { get; init; }
    public required string NewSha256 { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// addonlist.txt 的**最小改动**编辑器。
///
/// 设计约束（规格第 6 节「首次读取」）：
/// - 只替换值那一段字符，不重新序列化整个文件；
/// - 未知键、注释、键顺序、缩进、换行风格、编码与 BOM 全部原样保留；
/// - 新增条目追加在最后一个 <c>}</c> 之前，缩进模仿现有条目；
/// - 拿不准的行跳过并给出警告，绝不猜。
///
/// 本类只计算，不落盘。真正写入由上层在拿锁 + 快照之后做。
/// </summary>
public sealed class AddonListEditor
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    private static bool IsSupportedEncoding(string? encodingName) =>
        encodingName is "ascii" or "utf-8" or "utf-8-bom" or "utf-16le" or "utf-16be"
        || NativeAnsiCodec.TryParseAnsiCodePage(encodingName, out _);

    public AddonEditResult Compute(
        AddonListDocument document,
        IReadOnlyDictionary<string, bool> desired,
        string? newline = null,
        bool insertAtTop = false) =>
        ComputeCore(document, desired, newline, insertAtTop, null);

    internal AddonEditResult ComputeManagedRestore(
        AddonListDocument document,
        IReadOnlyDictionary<string, bool> desired,
        IReadOnlyDictionary<string, string> insertedLines) =>
        ComputeCore(document, desired, null, false, insertedLines);

    private static AddonEditResult ComputeCore(
        AddonListDocument document, IReadOnlyDictionary<string, bool> desired,
        string? newline, bool insertAtTop, IReadOnlyDictionary<string, string>? managedLines)
    {
        var warnings = new List<string>();
        var changes = new List<AddonChange>();

        if (!document.Exists)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = string.Empty,
                Bytes = Array.Empty<byte>(),
                Changes = Array.Empty<AddonChange>(),
                NewSha256 = string.Empty,
                Warnings = new[] { "addonlist.txt 不存在；本次不创建（创建缺失配置需要显式动作）。" },
            };
        }

        if (document.Problem is not null)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = Array.Empty<AddonChange>(),
                NewSha256 = document.Sha256,
                Warnings = new[] { $"配置文件存在未解决的解析问题，拒绝自动改写：{document.Problem}" },
            };
        }

        if (!IsSupportedEncoding(document.EncodingName))
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = Array.Empty<AddonChange>(),
                NewSha256 = document.Sha256,
                Warnings = new[] { $"配置文件编码不受安全写回支持（{document.EncodingName}），拒绝自动改写。" },
            };
        }

        var nl = newline ?? (document.NewlineStyle == "CRLF" ? "\r\n" : "\n");
        var lines = document.Text.Split('\n');
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < document.Entries.Count; i++)
        {
            indexByKey.TryAdd(document.Entries[i].NormalizedKey, i);
        }

        var replacement = new Dictionary<int, string>();
        var toAdd = new List<(string Key, bool Enabled)>();
        var insertedLines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var removeLines = new Dictionary<int, string>();

        // 校验整批请求。大小写及路径分隔符别名不得产生重复行或相互覆盖。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in desired.Keys)
        {
            if (!AddonListDocument.IsValidKey(key) || !seen.Add(AddonListDocument.Normalize(key)))
            {
                return new AddonEditResult
                {
                    Changed = false, Text = document.Text, Bytes = document.RawBytes,
                    Changes = Array.Empty<AddonChange>(), NewSha256 = document.Sha256,
                    BaselineSha256 = document.Sha256,
                    Warnings = new[] { "MOD 键含无效字符或有重复项，未更改配置。" },
                };
            }
        }

        foreach (var (key, want) in desired)
        {
            var normalized = AddonListDocument.Normalize(key);
            if (document.UnconfirmedNames && !Ascii.IsValid(key))
                return Rejected(document, "历史文件名编码尚未确认，暂时只能更改 ASCII 名称的条目。" + AddonListDocument.EncodingHelp);

            if (!indexByKey.TryGetValue(normalized, out var entryIndex))
            {
                if (document.AmbiguousComments && key.Any(c => c > 127))
                    return Rejected(document, "非 ASCII 注释的原编码不确定，无法安全添加此文件名。请先核对清单编码。");
                toAdd.Add((key, want));
                changes.Add(new AddonChange
                {
                    Key = key,
                    From = null,
                    To = want,
                    Kind = AddonChangeKind.Add,
                });
                continue;
            }

            var entry = document.Entries[entryIndex];
            // Never remove pre-existing entries, or entries the player annotated or rewrote.
            if (!want && managedLines is not null && managedLines.TryGetValue(key, out var insertedLine)
                && entry.LineNumber > 0 && entry.LineNumber <= lines.Length
                && string.Equals(lines[entry.LineNumber - 1], insertedLine, StringComparison.Ordinal)
                && !insertedLine.Contains("//", StringComparison.Ordinal))
            {
                removeLines.Add(entry.LineNumber - 1, entry.Key);
                continue;
            }
            if (entry.Enabled == want)
            {
                changes.Add(new AddonChange
                {
                    Key = entry.Key,
                    From = entry.Enabled,
                    To = want,
                    Kind = AddonChangeKind.NoOp,
                });
                continue;
            }

            var lineArrayIndex = entry.LineNumber - 1;
            if (lineArrayIndex < 0 || lineArrayIndex >= lines.Length)
            {
                warnings.Add($"{entry.Key}: 行号 {entry.LineNumber} 越界，跳过。");
                continue;
            }

            var line = lines[lineArrayIndex];
            if (entry.ValueColumn < 0 || entry.ValueColumn + entry.ValueLength > line.Length)
            {
                warnings.Add($"{entry.Key}: 值区间 {entry.ValueColumn}+{entry.ValueLength} 超出该行长度，跳过。");
                continue;
            }

            var newValue = want ? "1" : "0";
            var patched = line[..entry.ValueColumn] + newValue + line[(entry.ValueColumn + entry.ValueLength)..];
            replacement[lineArrayIndex] = patched;

            changes.Add(new AddonChange
            {
                Key = entry.Key,
                From = entry.Enabled,
                To = want,
                Kind = AddonChangeKind.Set,
            });
        }

        if (toAdd.Count == 0 && replacement.Count == 0 && removeLines.Count == 0)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = changes,
                NewSha256 = document.Sha256,
                Warnings = warnings,
            };
        }

        var sb = new StringBuilder(document.Text.Length + 64 * toAdd.Count);

        for (var i = 0; i < lines.Length; i++)
        {
            if (removeLines.ContainsKey(i)) continue;
            var line = replacement.TryGetValue(i, out var patched) ? patched : lines[i];
            sb.Append(line);
            if (i < lines.Length - 1)
            {
                sb.Append('\n');
            }
        }

        var text = sb.ToString();

        if (toAdd.Count > 0)
        {
            var warningCountBeforeInsert = warnings.Count;
            var inserted = InsertEntries(text, toAdd, document, nl, warnings, insertedLines, insertAtTop);
            if (warnings.Count > warningCountBeforeInsert)
            {
                // 内联/缺右花括号等紧凑 KV 无法安全追加时，不能返回「Changed=true」却把新键丢掉。
                return new AddonEditResult
                {
                    Changed = false,
                    Text = document.Text,
                    Bytes = document.RawBytes,
                    Changes = Array.Empty<AddonChange>(),
                    BaselineSha256 = document.Sha256,
                    NewSha256 = document.Sha256,
                    Warnings = warnings,
                };
            }

            text = inserted;
        }

        if (!TryEncode(text, document.EncodingName, out var bytes))
            return Rejected(document, EncodingWarning(document.EncodingName));

        return new AddonEditResult
        {
            Changed = true,
            Text = text,
            Bytes = bytes,
            Changes = changes,
            InsertedLines = insertedLines,
            RemovedKeys = removeLines.Values.ToArray(),
            BaselineSha256 = document.Sha256,
            NewSha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            Warnings = warnings,
        };
    }

    /// <summary>
    /// 按给定顺序重排 <c>addonlist.txt</c> 中已存在的条目行（其余未列出的条目保持原相对顺序跟在后面；
    /// 注释、头部、缩进、编码与 BOM 全部保留）。L4D2 越靠前的条目优先级越高。
    /// </summary>
    public AddonEditResult ComputeReorder(
        AddonListDocument document,
        IReadOnlyList<string> orderedKeys,
        string? newline = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(orderedKeys);
        if (document.UnconfirmedNames)
            return Rejected(document, "历史文件名编码尚未确认，无法重排清单。" + AddonListDocument.EncodingHelp);
        if (!document.Exists)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = string.Empty,
                Bytes = Array.Empty<byte>(),
                Changes = Array.Empty<AddonChange>(),
                NewSha256 = string.Empty,
                Warnings = new[] { "addonlist.txt 不存在，无法重排加载顺序。" },
            };
        }

        if (document.Problem is not null || !IsSupportedEncoding(document.EncodingName) || document.Entries.Count < 2 || orderedKeys.Count == 0)
        {
            var reorderWarnings = document.Problem is not null
                ? new[] { document.Problem }
                : (!IsSupportedEncoding(document.EncodingName)
                    ? new[] { $"配置文件编码不受安全写回支持（{document.EncodingName}），拒绝自动改写。" }
                    : Array.Empty<string>());

            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = Array.Empty<AddonChange>(),
                BaselineSha256 = document.Sha256,
                NewSha256 = document.Sha256,
                Warnings = reorderWarnings,
            };
        }

        var lines = document.Text.Split('\n');
        var entrySlots = new List<(int LineIndex, string NormalizedKey, string RawLine)>(document.Entries.Count);
        var seenLines = new HashSet<int>();
        foreach (var e in document.Entries)
        {
            var idx = e.LineNumber - 1;
            if (idx < 0 || idx >= lines.Length || !seenLines.Add(idx))
            {
                continue;
            }

            entrySlots.Add((idx, e.NormalizedKey, lines[idx]));
        }

        if (entrySlots.Count < 2)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = Array.Empty<AddonChange>(),
                BaselineSha256 = document.Sha256,
                NewSha256 = document.Sha256,
            };
        }

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < orderedKeys.Count; i++)
        {
            var norm = AddonListDocument.Normalize(orderedKeys[i]);
            rank.TryAdd(norm, i);
        }

        var sortedLines = entrySlots
            .Select((slot, originalPos) => (slot.RawLine, Rank: rank.TryGetValue(slot.NormalizedKey, out var r) ? r : int.MaxValue, OriginalPos: originalPos))
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.OriginalPos)
            .Select(x => x.RawLine)
            .ToList();

        var changed = false;
        for (var i = 0; i < entrySlots.Count; i++)
        {
            var lineIdx = entrySlots[i].LineIndex;
            // Split('\n') 会将 CR 留在线尾，换行符应跟随槽位而非被移动的条目。
            var content = sortedLines[i].TrimEnd('\r') + (lines[lineIdx].EndsWith('\r') ? "\r" : "");
            if (!string.Equals(lines[lineIdx], content, StringComparison.Ordinal))
            {
                lines[lineIdx] = content;
                changed = true;
            }
        }

        if (!changed)
        {
            return new AddonEditResult
            {
                Changed = false,
                Text = document.Text,
                Bytes = document.RawBytes,
                Changes = Array.Empty<AddonChange>(),
                BaselineSha256 = document.Sha256,
                NewSha256 = document.Sha256,
            };
        }

        var newText = string.Join('\n', lines);
        if (!TryEncode(newText, document.EncodingName, out var newBytes))
            return Rejected(document, EncodingWarning(document.EncodingName));
        return new AddonEditResult
        {
            Changed = true,
            Text = newText,
            Bytes = newBytes,
            Changes = Array.Empty<AddonChange>(),
            BaselineSha256 = document.Sha256,
            NewSha256 = Convert.ToHexString(SHA256.HashData(newBytes)),
        };
    }

    /// <summary>把新条目插到顶部（首对 <c>{</c> 后）或最后一个 <c>}</c> 之前，缩进与分隔符模仿现有条目。</summary>
    private static string InsertEntries(
        string text,
        IReadOnlyList<(string Key, bool Enabled)> toAdd,
        AddonListDocument document,
        string newline,
        List<string> warnings,
        Dictionary<string, string> insertedLines,
        bool insertAtTop = false)
    {
        var lines = text.Split('\n').ToList();

        // 从现成条目里学缩进与分隔符
        var indent = "\t";
        var separator = "\t\t";
        // 游戏自己写出来的 addonlist 通常不转义反斜杠；跟随现有风格，避免新旧条目不一致
        var escapeBackslash = false;
        var sample = document.Entries.FirstOrDefault();
        if (sample is not null)
        {
            var sampleLine = document.Text.Split('\n')[sample.LineNumber - 1];
            var leading = sampleLine.Length - sampleLine.TrimStart().Length;
            if (leading > 0)
            {
                indent = sampleLine[..leading];
            }

            // 键结束到值开始的中间部分。ValueColumn 指向值**引号内**的第一个字符，
            // 所以这段里还带着值的左引号，要剥掉，否则拼出来会变成 ""0""。
            escapeBackslash = sampleLine.Contains("\\\\", StringComparison.Ordinal);
            var keyEnd = sampleLine.IndexOf('"', sampleLine.IndexOf('"', StringComparison.Ordinal) + 1) + 1;
            if (keyEnd > 0 && sample.ValueColumn > keyEnd)
            {
                var between = sampleLine[keyEnd..sample.ValueColumn];
                separator = between.EndsWith("\"", StringComparison.Ordinal) ? between[..^1] : between;
            }
        }

        // 找最后一个只含 } 的行；若要求置顶插入，则找第一个含 { 的行
        static string BeforeComment(string line)
        {
            var pos = line.IndexOf("//", StringComparison.Ordinal);
            return (pos < 0 ? line : line[..pos]).Trim();
        }

        var cr = newline == "\r\n" ? "\r" : string.Empty;
        var closeIndex = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var block = BeforeComment(lines[i]);
            if (block == "}")
            {
                closeIndex = i;
                break;
            }
            // The reader accepts a compact, empty block only. Split before its } so
            // the existing spelling, spacing, trailing comment and final newline survive.
            if (document.Entries.Count == 0 && block.EndsWith('}') && block[..^1].TrimEnd().EndsWith('{'))
            {
                var close = lines[i].IndexOf('}');
                lines.Insert(i + 1, lines[i][close..]);
                lines[i] = lines[i][..close] + cr;
                closeIndex = i + 1;
                break;
            }
        }

        if (closeIndex < 0)
        {
            warnings.Add("找不到结尾的 `}`，本次不追加新条目。");
            return text;
        }

        var insertIndex = closeIndex;
        if (insertAtTop)
        {
            for (var i = 0; i < closeIndex; i++)
            {
                var header = BeforeComment(lines[i]);
                if (header == "{" || (header.StartsWith("\"AddonList\"", StringComparison.OrdinalIgnoreCase)
                    && header[11..].Trim() == "{"))
                {
                    insertIndex = i + 1;
                    break;
                }
                if (i == closeIndex - 1)
                {
                    warnings.Add("无法定位根块起始位置，未改变加载顺序。");
                    return text;
                }
            }
        }

        var additions = new List<string>(toAdd.Count);
        foreach (var (key, enabled) in toAdd)
        {
            var written = escapeBackslash ? key.Replace("\\", "\\\\", StringComparison.Ordinal) : key;
            additions.Add($"{indent}\"{written}\"{separator}\"{(enabled ? 1 : 0)}\"{cr}");
            insertedLines[key] = additions[^1];
        }

        lines.InsertRange(insertIndex, additions);
        return string.Join("\n", lines);
    }

    private static AddonEditResult Rejected(AddonListDocument document, string message) => new()
    {
        Changed = false, Text = document.Text, Bytes = document.RawBytes,
        Changes = [], BaselineSha256 = document.Sha256, NewSha256 = document.Sha256, Warnings = [message],
    };

    private static string EncodingWarning(string name) =>
        $"无法用清单原编码（{name}）无损表示文件名，已保留原文件。请检查文件名或手动核对编码。";

    internal static bool TryEncode(string text, string encodingName, out byte[] bytes)
    {
        try
        {
            bytes = Encode(text, encodingName);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or EncoderFallbackException)
        {
            bytes = [];
            return false;
        }
    }

    private static byte[] Encode(string text, string encodingName)
    {
        switch (encodingName)
        {
            case "ascii":
            case "utf-8":
                return StrictUtf8.GetBytes(text);

            case "utf-8-bom":
            {
                var body = StrictUtf8.GetBytes(text);
                var preamble = new UTF8Encoding(true).GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            case "utf-16le":
            {
                var body = StrictUtf16Le.GetBytes(text);
                var preamble = Encoding.Unicode.GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            case "utf-16be":
            {
                var body = StrictUtf16Be.GetBytes(text);
                var preamble = Encoding.BigEndianUnicode.GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            default:
                if (NativeAnsiCodec.TryParseAnsiCodePage(encodingName, out var codePage))
                {
                    if (NativeAnsiCodec.TryEncodeStrict(text, codePage, out var ansiBytes))
                        return ansiBytes;
                    throw new NotSupportedException($"新增内容包含无法用原编码（{encodingName}）无损表示的字符，已拒绝自动写回。");
                }
                throw new NotSupportedException($"Unsupported addonlist encoding '{encodingName}'.");
        }
    }
}
