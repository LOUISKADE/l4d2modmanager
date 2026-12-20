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
    public AddonEditResult Compute(
        AddonListDocument document,
        IReadOnlyDictionary<string, bool> desired,
        string? newline = null)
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

        var nl = newline ?? (document.NewlineStyle == "CRLF" ? "\r\n" : "\n");
        var lines = document.Text.Split('\n');
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < document.Entries.Count; i++)
        {
            indexByKey.TryAdd(document.Entries[i].NormalizedKey, i);
        }

        var replacement = new Dictionary<int, string>();
        var toAdd = new List<(string Key, bool Enabled)>();

        foreach (var (key, want) in desired)
        {
            var normalized = AddonListDocument.Normalize(key);

            if (!indexByKey.TryGetValue(normalized, out var entryIndex))
            {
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

        if (toAdd.Count == 0 && replacement.Count == 0)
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
            var inserted = InsertEntries(text, toAdd, document, nl, warnings);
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

        var bytes = Encode(text, document.EncodingName);

        return new AddonEditResult
        {
            Changed = true,
            Text = text,
            Bytes = bytes,
            Changes = changes,
            BaselineSha256 = document.Sha256,
            NewSha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            Warnings = warnings,
        };
    }

    /// <summary>把新条目插到最后一个 <c>}</c> 之前，缩进与分隔符模仿现有条目。</summary>
    private static string InsertEntries(
        string text,
        IReadOnlyList<(string Key, bool Enabled)> toAdd,
        AddonListDocument document,
        string newline,
        List<string> warnings)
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
            var keyEnd = sampleLine.IndexOf('"', sampleLine.IndexOf('"') + 1) + 1;
            if (keyEnd > 0 && sample.ValueColumn > keyEnd)
            {
                var between = sampleLine[keyEnd..sample.ValueColumn];
                separator = between.EndsWith("\"", StringComparison.Ordinal) ? between[..^1] : between;
            }
        }

        // 找最后一个只含 } 的行
        var closeIndex = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Trim() == "}")
            {
                closeIndex = i;
                break;
            }
        }

        if (closeIndex < 0)
        {
            warnings.Add("找不到结尾的 `}`，本次不追加新条目。");
            return text;
        }

        var cr = newline == "\r\n" ? "\r" : string.Empty;
        var additions = new List<string>(toAdd.Count);
        foreach (var (key, enabled) in toAdd)
        {
            var written = escapeBackslash ? key.Replace("\\", "\\\\") : key;
            additions.Add($"{indent}\"{written}\"{separator}\"{(enabled ? 1 : 0)}\"{cr}");
        }

        lines.InsertRange(closeIndex, additions);
        return string.Join("\n", lines);
    }

    private static byte[] Encode(string text, string encodingName)
    {
        switch (encodingName)
        {
            case "utf-8-bom":
            {
                var body = new UTF8Encoding(false).GetBytes(text);
                var preamble = new UTF8Encoding(true).GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            case "utf-16le":
            {
                var body = Encoding.Unicode.GetBytes(text);
                var preamble = Encoding.Unicode.GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            case "utf-16be":
            {
                var body = Encoding.BigEndianUnicode.GetBytes(text);
                var preamble = Encoding.BigEndianUnicode.GetPreamble();
                var result = new byte[preamble.Length + body.Length];
                preamble.CopyTo(result, 0);
                body.CopyTo(result, preamble.Length);
                return result;
            }

            default:
                return new UTF8Encoding(false).GetBytes(text);
        }
    }
}
