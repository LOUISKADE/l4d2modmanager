using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Mods;

namespace L4D2Mods.Infrastructure.Conflicts;

/// <summary>
/// 纯计算的冲突分组结果，不依赖任何 WPF 类型，可在后台线程生成并直接单元测试。
/// </summary>
public sealed record ConflictGroupData
{
    public required string GroupKey { get; init; }

    /// <summary>v2 路径集合指纹忽略键（语义：忽略该提供者组合在此类别下的当前路径集合）。</summary>
    public required string ConflictKey { get; init; }

    /// <summary>兼容旧版 v1 的首路径忽略键（{sortedKeys}|{firstNormPath}）。</summary>
    public required string LegacyConflictKey { get; init; }

    public required string EntryPath { get; init; }
    public required IReadOnlyList<string> EntryPaths { get; init; }
    public required string TopLevel { get; init; }
    public string PlainSummary { get; init; } = string.Empty;
    public required bool SameContent { get; init; }
    public required bool IsBenign { get; init; }

    /// <summary>v3.4：参与冲突的全部 MOD 均属于同一张多 Part 战役地图（自动识别或用户手动归组），默认折叠不按敌对冲突提醒。</summary>
    public bool IsCampaignPartOverlap { get; init; }

    /// <summary>所属同战役分 P 地图家族名称（例如 "Chernobyl: Chapter One"）。</summary>
    public string? CampaignFamilyLabel { get; init; }

    public required bool IsBlockedLogic { get; init; }
    public required bool IsOverridden { get; init; }
    public string? OverrideWinnerStableKey { get; init; }
    public string? OverrideWinnerDisplayName { get; init; }
    public required bool IsIgnored { get; init; }

    /// <summary>排序优先级：0 = 待处理实质冲突，1 = 已补丁兼容，2 = 通常无害，3 = 用户已忽略。</summary>
    public int SortBucket => IsIgnored ? 3 : (IsOverridden ? 1 : (IsBenign ? 2 : 0));

    public required IReadOnlyList<ResourceConflict> Items { get; init; }
    public required IReadOnlyList<ConflictProvider> Providers { get; init; }
}

/// <summary>
/// 冲突分组、无害路径判定、覆盖规则映射与忽略键（v2 路径集合指纹 + v1 旧键兼容）的纯函数集合。
/// </summary>
public static class ConflictGrouping
{
    public const string IgnoreKeyV2Prefix = "v2|";

    public static string NormalizeEntryPath(string path) =>
        string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>
    /// L4D2（自 The Last Stand 更新起）原生支持跨所有已启用 VPK 顺序链式执行 <c>scripts/vscripts/*_addon.nut</c>
    /// （如 <c>director_base_addon.nut</c>、<c>scriptedmode_addon.nut</c>、<c>mapspawn_addon.nut</c>），
    /// 它们不是传统意义的文件覆盖冲突，不应误报为红色阻断冲突。
    /// </summary>
    public static bool IsCoexistentVScriptHook(string path)
    {
        var lower = NormalizeEntryPath(path);
        return lower.StartsWith("scripts/vscripts/", StringComparison.Ordinal)
               && lower.EndsWith("_addon.nut", StringComparison.Ordinal);
    }

    public static bool IsBenignPath(string path)
    {
        var lower = NormalizeEntryPath(path);
        return lower == "sound/sound.cache"
               || lower.EndsWith(".cache", StringComparison.Ordinal)
               || lower.EndsWith("/thumbs.db", StringComparison.Ordinal)
               || lower == "thumbs.db"
               || lower.EndsWith("/desktop.ini", StringComparison.Ordinal)
               || lower.EndsWith("/.ds_store", StringComparison.Ordinal)
               || IsCoexistentVScriptHook(lower);
    }

    /// <summary>
    /// 按覆盖补丁是否对当前报告生效（磁盘报告按 DiskEnabled，草稿报告按预检快照）展开路径到规则的映射。
    /// </summary>
    public static IReadOnlyDictionary<string, OverrideRuleRecord> BuildActiveOverrideMap(
        IEnumerable<OverrideRuleRecord>? rules,
        bool patchEnabled)
    {
        var map = new Dictionary<string, OverrideRuleRecord>(StringComparer.OrdinalIgnoreCase);
        if (!patchEnabled || rules is null)
        {
            return map;
        }

        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.ConflictPath))
            {
                continue;
            }

            foreach (var rawPath in rule.ConflictPath.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var norm = NormalizeEntryPath(rawPath);
                if (!string.IsNullOrEmpty(norm))
                {
                    map[norm] = rule;
                }
            }
        }

        return map;
    }

    /// <summary>
    /// 计算旧版 v1 忽略键：<c>{sortedProviders}|{firstSortedNormPath}</c>。
    /// 仅用于读取兼容旧版用户记录与取消忽略时的清理。
    /// </summary>
    public static string ComputeLegacyIgnoreKey(
        IEnumerable<string> providerStableKeys,
        IEnumerable<string> entryPaths)
    {
        var sortedProviders = NormalizeProviders(providerStableKeys);
        var sortedPaths = NormalizePaths(entryPaths);
        var firstPath = sortedPaths.Count > 0 ? sortedPaths[0] : string.Empty;
        return $"{string.Join("+", sortedProviders)}|{firstPath}";
    }

    /// <summary>
    /// 计算新版 v2 路径集合忽略键：<c>v2|{sortedProviders}|{category}|{pathsSha256_16}</c>。
    /// 语义为“忽略这些路径”：顺序无关；当同一 MOD 组合新增冲突路径时，指纹变化，新冲突不会被静默吞掉。
    /// </summary>
    public static string ComputeIgnoreKey(
        IEnumerable<string> providerStableKeys,
        string topLevel,
        IEnumerable<string> entryPaths)
    {
        var sortedProviders = NormalizeProviders(providerStableKeys);
        var sortedPaths = NormalizePaths(entryPaths);
        var category = string.IsNullOrWhiteSpace(topLevel) ? "(root)" : topLevel.Trim().ToLowerInvariant();
        var hashHex = ComputePathsHashHex16(sortedPaths);
        return $"{IgnoreKeyV2Prefix}{string.Join("+", sortedProviders)}|{category}|{hashHex}";
    }

    /// <summary>
    /// 判断某个冲突组是否已被忽略：同时识别新版 v2 路径集合键与旧版 v1 首路径键，不静默丢失旧记录。
    /// </summary>
    public static bool IsGroupIgnored(
        IEnumerable<string> providerStableKeys,
        string topLevel,
        IEnumerable<string> entryPaths,
        IReadOnlySet<string>? ignoredKeys)
    {
        if (ignoredKeys is null || ignoredKeys.Count == 0)
        {
            return false;
        }

        var v2Key = ComputeIgnoreKey(providerStableKeys, topLevel, entryPaths);
        if (ignoredKeys.Contains(v2Key))
        {
            return true;
        }

        var legacyKey = ComputeLegacyIgnoreKey(providerStableKeys, entryPaths);
        return ignoredKeys.Contains(legacyKey);
    }

    /// <summary>
    /// 将某冲突组加入忽略集合：写入 v2 路径集合键，并顺带替换该组对应的旧版 v1 键（不碰其他组的记录）。
    /// </summary>
    public static bool AddIgnore(
        ISet<string> ignoredKeys,
        IEnumerable<string> providerStableKeys,
        string topLevel,
        IEnumerable<string> entryPaths)
    {
        ArgumentNullException.ThrowIfNull(ignoredKeys);

        var v2Key = ComputeIgnoreKey(providerStableKeys, topLevel, entryPaths);
        var legacyKey = ComputeLegacyIgnoreKey(providerStableKeys, entryPaths);
        var changed = ignoredKeys.Remove(legacyKey);
        if (ignoredKeys.Add(v2Key))
        {
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 取消忽略某冲突组时应移除的全部匹配键（含 v2 键、当前 v1 键以及该组已包含路径对应的旧 v1 键），
    /// 绝不影响无关冲突组的忽略记录。
    /// </summary>
    public static IReadOnlyList<string> GetKeysToRemoveOnUnignore(
        IEnumerable<string> providerStableKeys,
        string topLevel,
        IEnumerable<string> entryPaths,
        IReadOnlySet<string>? ignoredKeys)
    {
        if (ignoredKeys is null || ignoredKeys.Count == 0)
        {
            return Array.Empty<string>();
        }

        var sortedProviders = NormalizeProviders(providerStableKeys);
        var providerPrefix = string.Join("+", sortedProviders) + "|";
        var sortedPaths = NormalizePaths(entryPaths);

        var toRemove = new List<string>();
        var v2Key = ComputeIgnoreKey(sortedProviders, topLevel, sortedPaths);
        if (ignoredKeys.Contains(v2Key))
        {
            toRemove.Add(v2Key);
        }

        foreach (var path in sortedPaths)
        {
            var candidateLegacy = providerPrefix + path;
            if (ignoredKeys.Contains(candidateLegacy))
            {
                toRemove.Add(candidateLegacy);
            }
        }

        return toRemove;
    }

    public static bool RemoveIgnore(
        ISet<string> ignoredKeys,
        IEnumerable<string> providerStableKeys,
        string topLevel,
        IEnumerable<string> entryPaths)
    {
        ArgumentNullException.ThrowIfNull(ignoredKeys);

        var matches = GetKeysToRemoveOnUnignore(providerStableKeys, topLevel, entryPaths, ignoredKeys as IReadOnlySet<string> ?? new HashSet<string>(ignoredKeys, StringComparer.Ordinal));
        var changed = false;
        foreach (var key in matches)
        {
            if (ignoredKeys.Remove(key))
            {
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 将当前报告中已命中的旧版 v1 忽略键无损升级为 v2 路径集合键；
    /// 未在当前报告中出现的旧键（例如暂时停用的 MOD）原样保留，绝不静默丢弃。
    /// </summary>
    public static bool MigrateMatchedLegacyIgnoreKeys(
        IEnumerable<ConflictGroupData> groups,
        ISet<string> ignoredKeys)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(ignoredKeys);

        if (ignoredKeys.Count == 0)
        {
            return false;
        }

        var changed = false;
        foreach (var group in groups)
        {
            if (ignoredKeys.Contains(group.LegacyConflictKey))
            {
                ignoredKeys.Remove(group.LegacyConflictKey);
                ignoredKeys.Add(group.ConflictKey);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// 纯函数：将 <see cref="ConflictReport"/> 内的真实资源冲突按「提供者组合 + 资源类别 + 同内容/无害/脚本档位」分组并稳定排序。
    /// 保留模型、声音、贴图、逻辑资源的严格分组隔离。
    /// </summary>
    public static IReadOnlyList<ConflictGroupData> GroupConflicts(
        ConflictReport report,
        IReadOnlyDictionary<string, OverrideRuleRecord>? activeOverridesByPath = null,
        IReadOnlySet<string>? ignoredConflictKeys = null,
        IReadOnlyDictionary<string, string>? displayNameByKey = null,
        CampaignPartFamilyMap? campaignFamilies = null) =>
        GroupConflictsWithCancellation(report, activeOverridesByPath, ignoredConflictKeys, displayNameByKey, CancellationToken.None, campaignFamilies);

    /// <summary>支持后台线程异步计算与取消的冲突分组入口（供 C3 后台线程预计算调用）。</summary>
    public static Task<IReadOnlyList<ConflictGroupData>> GroupConflictsAsync(
        ConflictReport report,
        IReadOnlyDictionary<string, OverrideRuleRecord>? activeOverridesByPath = null,
        IReadOnlySet<string>? ignoredConflictKeys = null,
        IReadOnlyDictionary<string, string>? displayNameByKey = null,
        CancellationToken cancellationToken = default,
        CampaignPartFamilyMap? campaignFamilies = null) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<IReadOnlyList<ConflictGroupData>>(cancellationToken)
            : Task.Run(() => GroupConflictsWithCancellation(report, activeOverridesByPath, ignoredConflictKeys, displayNameByKey, cancellationToken, campaignFamilies), cancellationToken);

    /// <summary>支持取消令牌的同步纯函数冲突分组入口。</summary>
    public static IReadOnlyList<ConflictGroupData> GroupConflictsWithCancellation(
        ConflictReport report,
        IReadOnlyDictionary<string, OverrideRuleRecord>? activeOverridesByPath,
        IReadOnlySet<string>? ignoredConflictKeys,
        IReadOnlyDictionary<string, string>? displayNameByKey,
        CancellationToken cancellationToken,
        CampaignPartFamilyMap? campaignFamilies = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();

        var grouped = report.Conflicts
            .Where(c => !c.IsMetadata)
            .GroupBy(c =>
            {
                var sortedProviderKeys = c.Providers
                    .Select(p => p.StableKey)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                var modPair = string.Join("+", sortedProviderKeys);
                var category = (c.TopLevel ?? string.Empty).ToLowerInvariant();
                var isCoexistentHook = IsCoexistentVScriptHook(c.EntryPath);
                var isRawBlockedLogic = !isCoexistentHook
                                        && ConflictOverrideService.ClassifyTier(c.EntryPath) == OverrideTier.BlockedLogic;
                var isManualFamily = false;
                var inSameCampaignFamily = campaignFamilies is not null
                                           && campaignFamilies.AreAllSameCampaignFamily(sortedProviderKeys, out _, out isManualFamily);
                // R-06 安全守卫：按标题自动识别的同战役分 P 仅自动折叠贴图/模型/音效等纯资源共享；
                // 不同内容的逻辑脚本（BlockedLogic）绝不静默静音，除非用户通过「同地图分P」显式手动归组。
                var isCampaignOverlap = inSameCampaignFamily && (!isRawBlockedLogic || isManualFamily);
                var isBenign = c.SameContent || isCampaignOverlap || IsBenignPath(c.EntryPath);
                var isBlocked = isRawBlockedLogic && !isCampaignOverlap;
                return $"{modPair}|{category}|{c.SameContent}|{isCampaignOverlap}|{isBenign}|{isBlocked}";
            }, StringComparer.Ordinal);

        var result = new List<ConflictGroupData>();
        foreach (var g in grouped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = g
                .OrderBy(c => NormalizeEntryPath(c.EntryPath), StringComparer.Ordinal)
                .ToList();
            if (items.Count == 0)
            {
                continue;
            }

            var first = items[0];
            if (first.Providers.Count < 2)
            {
                continue;
            }

            var entryPaths = items
                .Select(c => NormalizeEntryPath(c.EntryPath))
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            var providerKeys = first.Providers
                .Select(p => p.StableKey)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            var sameContent = items.All(c => c.SameContent);
            var isCoexistentHookGroup = entryPaths.Count > 0 && entryPaths.All(IsCoexistentVScriptHook);
            var hasRawBlockedLogic = !isCoexistentHookGroup
                                     && items.Any(c => ConflictOverrideService.ClassifyTier(c.EntryPath) == OverrideTier.BlockedLogic);
            string? campaignFamilyLabel = null;
            var isManualFamily = false;
            var inSameCampaignFamily = campaignFamilies is not null
                                       && campaignFamilies.AreAllSameCampaignFamily(providerKeys, out campaignFamilyLabel, out isManualFamily);
            var isCampaignPartOverlap = inSameCampaignFamily && (!hasRawBlockedLogic || isManualFamily);
            if (!isCampaignPartOverlap)
            {
                campaignFamilyLabel = null;
            }
            var isBlocked = hasRawBlockedLogic && !isCampaignPartOverlap;

            var isOverridden = false;
            string? winnerStableKey = null;
            string? winnerDisplayName = null;

            if (activeOverridesByPath is { Count: > 0 } && entryPaths.Count > 0)
            {
                var matchedRules = new List<OverrideRuleRecord>(entryPaths.Count);
                foreach (var p in entryPaths)
                {
                    if (activeOverridesByPath.TryGetValue(p, out var rule))
                    {
                        matchedRules.Add(rule);
                    }
                }

                if (matchedRules.Count == entryPaths.Count)
                {
                    isOverridden = true;
                    var distinctWinners = matchedRules
                        .Select(r => r.WinnerStableKey)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (distinctWinners.Count == 1)
                    {
                        winnerStableKey = distinctWinners[0];
                        winnerDisplayName = displayNameByKey is not null && displayNameByKey.TryGetValue(winnerStableKey, out var knownName)
                            ? knownName
                            : matchedRules[0].WinnerDisplayName;
                    }
                    else
                    {
                        winnerDisplayName = "多项自定义补丁规则";
                    }
                }
            }

            var isBenign = !isOverridden && (sameContent || isCampaignPartOverlap || entryPaths.All(IsBenignPath));
            var conflictKey = ComputeIgnoreKey(providerKeys, first.TopLevel, entryPaths);
            var legacyKey = ComputeLegacyIgnoreKey(providerKeys, entryPaths);
            var isIgnored = ignoredConflictKeys is not null
                            && (ignoredConflictKeys.Contains(conflictKey) || ignoredConflictKeys.Contains(legacyKey));

            result.Add(new ConflictGroupData
            {
                GroupKey = g.Key,
                ConflictKey = conflictKey,
                LegacyConflictKey = legacyKey,
                EntryPath = first.EntryPath,
                EntryPaths = entryPaths,
                TopLevel = first.TopLevel,
                PlainSummary = ModEffectAnalyzer.DescribeConflictPath(first.EntryPath),
                SameContent = sameContent,
                IsBenign = isBenign,
                IsCampaignPartOverlap = isCampaignPartOverlap,
                CampaignFamilyLabel = campaignFamilyLabel,
                IsBlockedLogic = isBlocked,
                IsOverridden = isOverridden,
                OverrideWinnerStableKey = winnerStableKey,
                OverrideWinnerDisplayName = winnerDisplayName,
                IsIgnored = isIgnored,
                Items = items,
                Providers = first.Providers,
            });
        }

        result.Sort((a, b) =>
        {
            var byBucket = a.SortBucket.CompareTo(b.SortBucket);
            if (byBucket != 0)
            {
                return byBucket;
            }

            var byPath = string.CompareOrdinal(a.EntryPath, b.EntryPath);
            return byPath != 0 ? byPath : string.CompareOrdinal(a.ConflictKey, b.ConflictKey);
        });

        return result;
    }

    /// <summary>
    /// 仅汇总「真正需要玩家关注的实质异源冲突」路径（按 MOD 归类），
    /// 自动排除无害缓存、同内容重叠、同地图分 P 内部重叠与用户已忽略冲突，避免列表徽标刷屏误报。
    /// </summary>
    public static Dictionary<string, List<string>> BuildActionablePathsByMod(IEnumerable<ConflictGroupData> groups)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (groups is null)
        {
            return map;
        }

        foreach (var group in groups)
        {
            if (group.IsBenign || group.IsIgnored)
            {
                continue;
            }

            foreach (var provider in group.Providers)
            {
                if (!map.TryGetValue(provider.StableKey, out var list))
                {
                    map[provider.StableKey] = list = new List<string>();
                }

                foreach (var p in group.EntryPaths)
                {
                    list.Add(p);
                }
            }
        }

        return map;
    }

    private static List<string> NormalizeProviders(IEnumerable<string> providerStableKeys) =>
        providerStableKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

    private static List<string> NormalizePaths(IEnumerable<string> entryPaths) =>
        entryPaths
            .Select(NormalizeEntryPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

    private static string ComputePathsHashHex16(IReadOnlyList<string> sortedNormalizedPaths)
    {
        var sb = new StringBuilder();
        foreach (var path in sortedNormalizedPaths)
        {
            sb.Append(path.Length).Append(':').Append(path).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}
