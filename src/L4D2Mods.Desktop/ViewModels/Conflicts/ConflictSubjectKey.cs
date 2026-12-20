using System.Text.RegularExpressions;
using L4D2Mods.Core.Mods;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>
/// 冲突混搭矩阵的「对象聚合键」（§6.7）：
/// 1. 优先调用 Phase 0 G3 <see cref="ModEffectAnalyzer.DetectConflictObject(string?)"/> 精准识别具体游戏对象；
/// 2. 兜底使用正则 <c>【(?&lt;obj&gt;.+?)】</c> 解析 <see cref="ConflictItemViewModel.PlainSummary"/>；
/// 3. 无明确对象时退化为「其它资源 + 相同提供者集合」，避免把无关 MOD 组合混聚到同一矩阵。
/// </summary>
public sealed record ConflictSubjectKey
{
    private static readonly Regex SummaryObjectRegex = new(@"【(?<obj>.+?)】", RegexOptions.Compiled);

    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required bool IsFallbackOther { get; init; }

    public static bool TryParsePlainSummary(string? plainSummary, out string objectLabel)
    {
        objectLabel = string.Empty;
        if (string.IsNullOrWhiteSpace(plainSummary))
        {
            return false;
        }

        var match = SummaryObjectRegex.Match(plainSummary);
        if (!match.Success)
        {
            return false;
        }

        var value = match.Groups["obj"].Value.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        objectLabel = value;
        return true;
    }

    public static ConflictSubjectKey Resolve(ConflictItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Resolve(
            item.EntryPath,
            item.PlainSummary,
            item.Providers.Select(p => p.StableKey));
    }

    public static ConflictSubjectKey Resolve(
        string? entryPath,
        string? plainSummary,
        IEnumerable<string>? providerStableKeys = null)
    {
        // 1) 优先复用 Core G3 精确对象识别（武器/角色/特感/道具/UI/tvanimstatic；sound.cache 返回 null）
        var detected = ModEffectAnalyzer.DetectConflictObject(entryPath);
        if (!string.IsNullOrWhiteSpace(detected))
        {
            var clean = detected.Trim();
            return new ConflictSubjectKey
            {
                Key = $"obj:{clean}",
                DisplayName = clean,
                IsFallbackOther = false,
            };
        }

        // 2) 正则兜底解析 PlainSummary 内的【对象名】
        if (TryParsePlainSummary(plainSummary, out var parsed))
        {
            return new ConflictSubjectKey
            {
                Key = $"obj:{parsed}",
                DisplayName = parsed,
                IsFallbackOther = false,
            };
        }

        // 3) 无法识别对象时，按规范化提供者集合隔离聚合
        var providerSig = providerStableKeys is null
            ? "unknown"
            : string.Join(
                "+",
                providerStableKeys
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(k => k, StringComparer.Ordinal));

        if (string.IsNullOrEmpty(providerSig))
        {
            providerSig = "unknown";
        }

        return new ConflictSubjectKey
        {
            Key = $"other:{providerSig}",
            DisplayName = "其它资源",
            IsFallbackOther = true,
        };
    }
}
