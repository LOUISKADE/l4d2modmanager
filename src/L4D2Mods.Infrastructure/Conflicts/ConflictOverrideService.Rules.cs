using L4D2Mods.Infrastructure.Configuration;

namespace L4D2Mods.Infrastructure.Conflicts;

public sealed partial class ConflictOverrideService
{
    private static List<OverrideRuleRecord> DeduplicateAndOrderRules(IEnumerable<OverrideRuleRecord> rules)
    {
        var deduped = new Dictionary<string, OverrideRuleRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            deduped[r.ConflictPath] = r;
        }

        return deduped.Values
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.ConflictPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Apply, batch apply and remove must make the same decision about each surviving rule.
    // A lost source can be recovered from the old patch only as a whole. ExtractRuleBytes
    // checks the complete set of entries and the read budget before any commit starts.
    private static List<OverrideRuleRecord> PreserveRules(
        IReadOnlyList<OverrideRuleRecord> existingRules,
        HashSet<string> replacedPaths,
        out HashSet<string> fromPatch,
        List<string> warnings)
    {
        var preserved = new List<OverrideRuleRecord>();
        fromPatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in existingRules)
        {
            var paths = SplitConflictPaths(rule.ConflictPath);
            var remaining = paths.Where(path => !replacedPaths.Contains(path)).ToList();
            if (remaining.Count == 0) continue;

            if (!string.IsNullOrWhiteSpace(rule.WinnerVpkPath) && File.Exists(rule.WinnerVpkPath))
            {
                foreach (var path in remaining)
                {
                    var files = ResolveDependencyPaths(rule.WinnerVpkPath, path, ClassifyTier(path), throwOnReadError: true);
                    preserved.Add(rule with { ConflictPath = path, BundledFiles = files });
                }
                continue;
            }

            if (remaining.Count != paths.Count)
                throw new IOException($"旧版分组规则「{rule.ConflictPath}」缺少原 VPK，无法安全拆分。请补回原文件或移除整组规则。");
            if (rule.BundledFiles is not { Count: > 0 } || rule.BundledFiles.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException($"历史规则「{rule.ConflictPath}」缺少有效的资源清单，无法从现有补丁恢复。");

            var key = string.Join("|", remaining);
            fromPatch.Add(key);
            preserved.Add(rule with { ConflictPath = key });
            warnings.Add($"历史规则「{key}」（{rule.WinnerDisplayName}）的原 VPK 不可用，已沿用现有补丁副本。");
        }

        return preserved;
    }

    private static Dictionary<string, byte[]> ExtractRuleBytes(
        OverrideRuleRecord rule,
        string patchPath,
        HashSet<string>? fallbackFromExistingPatch,
        PatchReads reads)
    {
        var usePatchFallback = (fallbackFromExistingPatch is not null && fallbackFromExistingPatch.Contains(rule.ConflictPath))
                               || string.IsNullOrWhiteSpace(rule.WinnerVpkPath);
        var source = usePatchFallback ? patchPath : rule.WinnerVpkPath!;
        if (!File.Exists(source))
        {
            throw new IOException($"找不到规则所需的源 VPK：{source}");
        }

        if (rule.BundledFiles.Any(path => ClassifyTier(path) == OverrideTier.BlockedLogic))
        {
            throw new InvalidDataException($"历史规则包含禁止覆盖的资源，请先移除该规则：{rule.ConflictPath}");
        }

        var ruleFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var expectedDistinctCount = rule.BundledFiles
            .Select(NormalizeEntryPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (ExtractEntries(source, rule.BundledFiles, ruleFiles, reads) != expectedDistinctCount)
        {
            throw new IOException($"无法提取规则的全部文件：{rule.ConflictPath}");
        }

        return ruleFiles;
    }

    private Dictionary<string, byte[]> ExtractMergedFiles(
        IReadOnlyList<OverrideRuleRecord> finalRules,
        string patchPath,
        HashSet<string> fallbackFromExistingPatch,
        Dictionary<string, Dictionary<string, byte[]>>? verifiedIncoming = null,
        PatchReads? reads = null)
    {
        reads ??= new PatchReads(MaxPatchBytes);
        var mergedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var ownerByPath = new Dictionary<string, OverrideRuleRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in finalRules)
        {
            // 只合并刚才核对过的字节，避免校验完成后重新打开已被替换的来源。
            var ruleFiles = verifiedIncoming?.GetValueOrDefault(rule.ConflictPath)
                ?? ExtractRuleBytes(rule, patchPath, fallbackFromExistingPatch, reads);
            foreach (var (entryPath, data) in ruleFiles)
            {
                if (mergedFiles.TryGetValue(entryPath, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(data))
                    {
                        var prevOwner = ownerByPath[entryPath];
                        throw new InvalidOperationException(
                            $"共享依赖冲突：依赖文件「{entryPath}」在规则「{prevOwner.ConflictPath}」({prevOwner.WinnerDisplayName}) 与「{rule.ConflictPath}」({rule.WinnerDisplayName}) 中内容不一致，无法同时混盖；请统一胜出方或手动处理。");
                    }

                    continue;
                }

                mergedFiles[entryPath] = data;
                ownerByPath[entryPath] = rule;
            }
        }

        return mergedFiles;
    }
}
