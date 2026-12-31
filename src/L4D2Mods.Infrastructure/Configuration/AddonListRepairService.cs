using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Operations;

namespace L4D2Mods.Infrastructure.Configuration;

/// <summary>Only the inspected edit may be committed. The public preview never exposes its writable buffer.</summary>
public sealed class AddonListRepairPlan
{
    internal AddonEditResult? Edit { get; init; }
    internal AddonListDocument? RepairedDocument { get; init; }
    public bool MatchesRepaired(AddonListDocument? document) =>
        RepairedDocument?.MatchesSnapshot(document) == true;

    public bool CanAutoRepair => Edit is not null;
    public string? RefusalReason { get; init; }
    public byte[] RepairedBytes => Edit?.Bytes.ToArray() ?? [];
    public string OutputEncodingName { get; init; } = "unknown";
    public bool ConvertedFromAnsi { get; init; }
    public int RemovedDuplicates { get; init; }
    public int SkippedLines => 0;
    public int EnabledCount { get; init; }
    public int DisabledCount { get; init; }

    public string PreviewSummary => Describe(english: false);

    public string Describe(bool english)
    {
        if (!CanAutoRepair) return RefusalReason ?? "无法自动修复此清单。";
        var parts = new List<string>();
        if (ConvertedFromAnsi)
            parts.Add(english ? $"Remove the incorrect UTF-8 BOM, keep {OutputEncodingName}" : $"仅移除错误的 UTF-8 BOM，保留 {OutputEncodingName} 正文");
        if (RemovedDuplicates > 0)
            parts.Add(english ? $"Comment out {RemovedDuplicates} earlier duplicate rows. Keep the last value and position"
                : $"将较早的 {RemovedDuplicates} 条重复记录改为注释，保留最后一条的值和位置");
        if (EnabledCount + DisabledCount == 0)
            parts.Add(english ? "Create an empty list" : "补建空清单");
        parts.Add(english ? $"{EnabledCount} enabled, {DisabledCount} disabled" : $"启用 {EnabledCount} 项、停用 {DisabledCount} 项");
        return string.Join(" · ", parts);
    }
}

public sealed record AddonListRepairResult(
    bool Succeeded, string? BackupPath = null, string? NewSha256 = null, string? ErrorMessage = null, string? JournalPath = null);

/// <summary>Prepare a minimal, explicit edit. All disk changes go through the normal configuration transaction.</summary>
public static class AddonListRepairService
{
    public static AddonListRepairPlan InspectRepair(AddonListDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        static AddonListRepairPlan Refuse(string message) => new() { RefusalReason = message };

        if (!document.Exists || document.Problem is null || document.Sha256.Length != 64)
            return Refuse("仅能修复已完整读取且存在问题的清单。");

        var source = document;
        var removeBom = source.EncodingName == "unknown" && source.RawBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        if (removeBom)
        {
            // Never interpret the Latin-1 diagnostic placeholder as a decoded or empty file.
            source = AddonListReader.Parse(document.Path, document.RawBytes[Encoding.UTF8.Preamble.Length..]);
            if (!NativeAnsiCodec.TryParseAnsiCodePage(source.EncodingName, out _) ||
                source.AmbiguousComments || source.Entries.Count == 0)
                return Refuse("无法确认 UTF-8 BOM 后的正文编码或条目，请手动核对。");
        }
        if (source.EncodingName == "unknown")
            return Refuse("无法确认原编码或文件名，请手动核对，未更改任何内容。");

        string text;
        var duplicateCount = 0;
        if (source.Text.All(c => c is ' ' or '\r' or '\n' or '\t'))
        {
            var nl = source.NewlineStyle == "LF" ? "\n" : "\r\n";
            text = source.Text + "\"AddonList\"" + nl + "{" + nl + "}" + nl;
        }
        else if (source.OnlyDuplicateKeys)
        {
            var lines = source.Text.Split('\n');
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = source.Entries.Count - 1; i >= 0; i--)
            {
                var entry = source.Entries[i];
                if (seen.Add(entry.NormalizedKey)) continue;
                // Retain the entire superseded row, including its indentation, inline notes and CR.
                var index = entry.LineNumber - 1;
                lines[index] = "// " + lines[index];
                duplicateCount++;
            }
            text = string.Join('\n', lines);
        }
        else if (removeBom && source.Problem is null)
            text = source.Text;
        else
            return Refuse("清单结构或条目有歧义。为保留全部原文，请手动检查后刷新。");

        if (!AddonListEditor.TryEncode(text, source.EncodingName, out var bytes))
            return Refuse("修复结果无法以原编码无损保存。");
        var check = AddonListReader.Parse(document.Path, bytes);
        if (check.Problem is not null || check.Text != text ||
            check.Entries.Count != source.Entries.Count - duplicateCount)
            return Refuse("修复结果未通过编码或条目复核。");

        var enabled = check.Entries.Count(e => e.Enabled);
        return new AddonListRepairPlan
        {
            Edit = new AddonEditResult
            {
                Changed = true, Text = text, Bytes = bytes, RepairSource = document,
                BaselineSha256 = document.Sha256, NewSha256 = check.Sha256,
                Changes = check.Entries.Select(e => new AddonChange
                {
                    Key = e.Key, To = e.Enabled, Kind = AddonChangeKind.NoOp,
                }).ToArray(),
            },
            RepairedDocument = check,
            OutputEncodingName = check.EncodingName,
            ConvertedFromAnsi = removeBom,
            RemovedDuplicates = duplicateCount,
            EnabledCount = enabled,
            DisabledCount = check.Entries.Count - enabled,
        };
    }

    public static AddonListRepairResult ApplyRepair(
        GameInstallation installation, AddonListDocument baseline, AddonListRepairPlan plan, string workDirectory)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Edit is not { } edit || !ReferenceEquals(edit.RepairSource, baseline) ||
            !string.Equals(baseline.Path, installation.AddonListPath, StringComparison.OrdinalIgnoreCase))
            return new(false, ErrorMessage: plan.RefusalReason ?? "修复预览与当前清单不一致，请刷新后重试。");

        var result = new AddonListApplier(workDirectory).Apply(installation, edit, requireGameStopped: true);
        return new(result.Success, result.SnapshotPath, result.AfterSha256, result.Error, result.JournalPath);
    }
}
