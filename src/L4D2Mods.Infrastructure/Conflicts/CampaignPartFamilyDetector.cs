using System.Text.RegularExpressions;
using L4D2Mods.Core.Mods;

namespace L4D2Mods.Infrastructure.Conflicts;

/// <summary>用于同战役多 Part（分 P）地图组识别的轻量 MOD 描述。</summary>
public sealed record CampaignPartDescriptor
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public bool HasMissions { get; init; }
    public bool HasMaps { get; init; }

    /// <summary>唯一生产映射入口：从已索引的 <c>HasMissions</c> 与 <see cref="ModEffectAnalysis"/> 构建描述符，杜绝魔法字符串漂移。</summary>
    public static CampaignPartDescriptor FromMod(
        string stableKey,
        string displayName,
        bool modHasMissions,
        ModEffectAnalysis? effectAnalysis) => new()
    {
        StableKey = stableKey,
        DisplayName = displayName,
        HasMissions = modHasMissions || effectAnalysis?.HasCampaignMissions == true,
        HasMaps = effectAnalysis?.HasMapBsp == true,
    };
}

/// <summary>
/// 同战役分 P 地图组映射表：
/// 判定参与某条资源冲突的全部 MOD 是否属于同一张多 Part 第三方战役地图（区分「自动识别」与「用户手动归组」）。
/// </summary>
public sealed class CampaignPartFamilyMap
{
    private readonly Dictionary<string, string> _familyIdByStableKey;
    private readonly Dictionary<string, string> _familyLabelById;
    private readonly IReadOnlyList<HashSet<string>> _manualGroupSets;
    private readonly Dictionary<string, string> _autoFamilyIdByStableKey;

    public static CampaignPartFamilyMap Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        Array.Empty<HashSet<string>>(),
        new Dictionary<string, string>(StringComparer.Ordinal));

    internal CampaignPartFamilyMap(
        Dictionary<string, string> familyIdByStableKey,
        Dictionary<string, string> familyLabelById,
        IReadOnlyList<HashSet<string>> manualGroupSets,
        Dictionary<string, string> autoFamilyIdByStableKey)
    {
        _familyIdByStableKey = familyIdByStableKey;
        _familyLabelById = familyLabelById;
        _manualGroupSets = manualGroupSets;
        _autoFamilyIdByStableKey = autoFamilyIdByStableKey;
    }

    public int FamilyCount => _familyLabelById.Count;

    /// <summary>返回参与冲突的全部提供者是否均隶属同一个多 Part 战役地图组。</summary>
    public bool AreAllSameCampaignFamily(IEnumerable<string> providerStableKeys, out string? familyLabel) =>
        AreAllSameCampaignFamily(providerStableKeys, out familyLabel, out _);

    /// <summary>
    /// 返回参与冲突的全部提供者是否均隶属同一个多 Part 战役地图组，并指示是否源自用户显式手动归组
    /// （自动归组默认仅折叠资源/贴图/模型/音效，不静默吞掉不同的逻辑脚本冲突；手动归组视为用户显式确认）。
    /// </summary>
    public bool AreAllSameCampaignFamily(
        IEnumerable<string> providerStableKeys,
        out string? familyLabel,
        out bool isManualFamily)
    {
        ArgumentNullException.ThrowIfNull(providerStableKeys);
        familyLabel = null;
        isManualFamily = false;
        string? firstFamily = null;
        var distinctKeys = new List<string>();

        foreach (var key in providerStableKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!_familyIdByStableKey.TryGetValue(key, out var fam))
            {
                return false;
            }

            if (firstFamily is null)
            {
                firstFamily = fam;
            }
            else if (!string.Equals(firstFamily, fam, StringComparison.Ordinal))
            {
                return false;
            }

            distinctKeys.Add(key);
        }

        if (distinctKeys.Count < 2 || firstFamily is null)
        {
            return false;
        }

        _familyLabelById.TryGetValue(firstFamily, out familyLabel);
        isManualFamily = _manualGroupSets.Any(set => distinctKeys.All(k => set.Contains(k)));
        return true;
    }

    /// <summary>判断一组提供者是否已命中自动归组规则（供 UI 取消手动标记时给出诚实提示）。</summary>
    public bool AreAllAutoGrouped(IEnumerable<string> providerStableKeys)
    {
        ArgumentNullException.ThrowIfNull(providerStableKeys);
        string? firstAuto = null;
        var count = 0;
        foreach (var key in providerStableKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (!_autoFamilyIdByStableKey.TryGetValue(key, out var autoFam)) return false;
            if (firstAuto is null) firstAuto = autoFam;
            else if (!string.Equals(firstAuto, autoFam, StringComparison.Ordinal)) return false;
            count++;
        }

        return count >= 2;
    }

    public string? GetFamilyLabel(string stableKey) =>
        _familyIdByStableKey.TryGetValue(stableKey, out var fam) && _familyLabelById.TryGetValue(fam, out var label)
            ? label
            : null;
}

/// <summary>
/// 同战役多 Part（分 P）地图组识别器：
/// 大型第三方战役地图常因 Steam 工坊单包体积限制被拆分为 Part 1 / Part 2 / Part 3 或「地图主体 + 贴图/模型/音效包」，
/// 它们之间共享材质、模型或脚本属于配套设计而非敌对冲突。
///
/// 防误判边界：
/// - 必须提取出有效的分 P 尾缀/角色标记且剩余核心标题长度足够；
/// - 自动归组要求同组内至少有一项包含 <c>missions/</c> 或 <c>maps/</c>（确认是战役地图家族），绝不误吞原版武器/人物替换 MOD 的真冲突；
/// - 用户手动标记的配套组无条件生效并持久化。
/// </summary>
public static class CampaignPartFamilyDetector
{
    private static readonly Regex BracketPartRegex = new(
        @"(?:\s*[\(\[\{（【]\s*(?:(?:part|pt\.?|p|vol\.?|disc|disk|chapter|ch\.?|pack|chunk|file|section|episode|ep\.?|分p|分包|卷|第)\s*[\d一二三四五六七八九十ivx]+|\d+\s*(?:/|of|共)\s*\d+|[上中下前后]|maps?|assets?|models?|textures?|materials?|sounds?|audio|content|resources?|scripts?|data|core|base|nav|fix|patch|地图包?|材质包?|贴图包?|模型包?|音效包?|资源包?|本体|主体)\s*[\)\]\}）】])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingPartRegex = new(
        @"(?:[\s\-_:\.·|]+(?:(?:part|pt\.?|vol\.?|disc|disk|chapter|ch\.?|pack|chunk|file|section|episode|ep\.?|分p|分包)\s*[\d一二三四五六七八九十ivx]+(?:\s*(?:/|of)\s*\d+)?|\bp\s*\d{1,2}\b|第\s*[\d一二三四五六七八九十]+\s*(?:部分|包|卷|章|期)|\d+\s*(?:/|of)\s*\d+|#\s*\d{1,2}|(?:maps?|assets?|models?|textures?|materials?|sounds?|audio|content|resources?|scripts?|data|core|base|nav|地图包?|材质包?|贴图包?|模型包?|音效包?|资源包?|本体|主体))(?:\s*[\d一二三四五六七八九十]+)?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WhitespaceAndPunctRegex = new(@"[\s\-_:\.·|/\\,\(\)\[\]\{\}（）【】]+", RegexOptions.Compiled);

    /// <summary>尝试从 MOD 显示名提取「同系列核心基名」；仅在确实识别到分 P / 分包标记时返回 true。</summary>
    public static bool TryExtractPartFamilyBase(string? displayName, out string normalizedBase, out string readableBase)
    {
        normalizedBase = string.Empty;
        readableBase = string.Empty;
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        var working = displayName.Trim();
        var strippedAny = false;

        // 反复剥离末尾/括号里的分 P 与角色标记（例如 "Chernobyl: Chapter One (Part 2/4) [Textures]" -> "Chernobyl: Chapter One"）
        for (var round = 0; round < 4; round++)
        {
            var next = BracketPartRegex.Replace(working, " ").Trim();
            if (!string.Equals(next, working, StringComparison.Ordinal))
            {
                strippedAny = true;
                working = next;
                continue;
            }

            next = TrailingPartRegex.Replace(working, string.Empty).Trim(' ', '-', '_', ':', '.', '·', '|', '/', '(', ')', '[', ']', '（', '）', '【', '】');
            if (!string.Equals(next, working, StringComparison.Ordinal))
            {
                strippedAny = true;
                working = next;
                continue;
            }

            break;
        }

        if (!strippedAny || string.IsNullOrWhiteSpace(working))
        {
            return false;
        }

        var norm = WhitespaceAndPunctRegex.Replace(working, " ").Trim().ToLowerInvariant();
        var compactLen = norm.Replace(" ", string.Empty, StringComparison.Ordinal).Length;
        if (compactLen < 3)
        {
            return false;
        }

        normalizedBase = norm;
        readableBase = working.Trim();
        return true;
    }

    /// <summary>标准化一对/一组用户手动标记的配套 MOD 键（按字典序以 + 拼接）。</summary>
    public static string NormalizeManualGroupKey(IEnumerable<string> stableKeys) =>
        string.Join("+", stableKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal));

    /// <summary>构建完整的同战役分 P 地图组映射表（自动识别 + 用户手动标记合并）。</summary>
    public static CampaignPartFamilyMap Build(
        IEnumerable<CampaignPartDescriptor> descriptors,
        IEnumerable<string>? manualFamilyGroups = null)
    {
        var list = descriptors?.ToList() ?? new List<CampaignPartDescriptor>();
        var manualList = manualFamilyGroups?.ToList();
        if (list.Count == 0 && (manualList is null || manualList.Count == 0))
        {
            return CampaignPartFamilyMap.Empty;
        }

        // Union-Find 合并自动识别家族与用户手动标记家族
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string x)
        {
            if (!parent.TryGetValue(x, out var p))
            {
                parent[x] = x;
                return x;
            }

            var root = p;
            while (parent[root] != root) root = parent[root];
            while (x != root)
            {
                var next = parent[x];
                parent[x] = root;
                x = next;
            }
            return root;
        }

        void Union(string a, string b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (!string.Equals(ra, rb, StringComparison.Ordinal))
            {
                if (string.CompareOrdinal(ra, rb) < 0) parent[rb] = ra;
                else parent[ra] = rb;
            }
        }

        var labelHints = new Dictionary<string, string>(StringComparer.Ordinal);

        // 1) 自动识别：按提取出的核心基名分桶，但要求同桶内至少 2 项且至少 1 项是战役地图（HasMissions || HasMaps）
        var autoBuckets = new Dictionary<string, (string ReadableBase, List<CampaignPartDescriptor> Items)>(StringComparer.Ordinal);
        foreach (var desc in list)
        {
            if (string.IsNullOrWhiteSpace(desc.StableKey)) continue;
            if (!TryExtractPartFamilyBase(desc.DisplayName, out var normBase, out var readableBase)) continue;

            if (!autoBuckets.TryGetValue(normBase, out var bucket))
            {
                bucket = (readableBase, new List<CampaignPartDescriptor>());
                autoBuckets[normBase] = bucket;
            }

            bucket.Items.Add(desc);
        }

        // 同时纳入“没有写 Part 1 的主体包”，例如主包叫 "Silent Hill: Otherside"，附属包叫 "Silent Hill: Otherside (Part 2)"
        if (autoBuckets.Count > 0)
        {
            foreach (var desc in list)
            {
                if (string.IsNullOrWhiteSpace(desc.StableKey)) continue;
                var selfNorm = WhitespaceAndPunctRegex.Replace(desc.DisplayName.Trim(), " ").Trim().ToLowerInvariant();
                if (autoBuckets.TryGetValue(selfNorm, out var bucket)
                    && !bucket.Items.Any(i => string.Equals(i.StableKey, desc.StableKey, StringComparison.Ordinal)))
                {
                    bucket.Items.Add(desc);
                }
            }
        }

        var autoFamilyByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (normBase, (readableBase, items)) in autoBuckets)
        {
            if (items.Count < 2) continue;
            if (!items.Any(i => i.HasMissions || i.HasMaps)) continue;

            var anchor = items[0].StableKey;
            Find(anchor);
            autoFamilyByKey[anchor] = $"auto:{normBase}";
            for (var i = 1; i < items.Count; i++)
            {
                Union(anchor, items[i].StableKey);
                autoFamilyByKey[items[i].StableKey] = $"auto:{normBase}";
            }

            labelHints[Find(anchor)] = readableBase;
        }

        // 2) 用户手动标记的同地图/配套分 P 组
        var nameByKey = list
            .Where(d => !string.IsNullOrWhiteSpace(d.StableKey))
            .GroupBy(d => d.StableKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.Ordinal);

        var manualGroupSets = new List<HashSet<string>>();
        if (manualList is not null)
        {
            foreach (var rawGroup in manualList)
            {
                if (string.IsNullOrWhiteSpace(rawGroup)) continue;
                var keys = rawGroup
                    .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (keys.Count < 2) continue;

                manualGroupSets.Add(new HashSet<string>(keys, StringComparer.Ordinal));
                var anchor = keys[0];
                Find(anchor);
                for (var i = 1; i < keys.Count; i++)
                {
                    Union(anchor, keys[i]);
                }

                var root = Find(anchor);
                if (!labelHints.ContainsKey(root))
                {
                    var sampleName = nameByKey.TryGetValue(anchor, out var n) ? n : anchor;
                    labelHints[root] = TryExtractPartFamilyBase(sampleName, out _, out var baseName)
                        ? baseName
                        : sampleName;
                }
            }
        }

        // 3) 归并最终 familyId -> label（只保留 >= 2 成员的家族）
        var membersByRoot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var key in parent.Keys.ToList())
        {
            var root = Find(key);
            if (!membersByRoot.TryGetValue(root, out var members))
            {
                members = new List<string>();
                membersByRoot[root] = members;
            }

            members.Add(key);
        }

        var familyByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var familyLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (root, members) in membersByRoot)
        {
            if (members.Count < 2) continue;
            var familyId = $"fam:{root}";
            var label = labelHints.TryGetValue(root, out var hint) && !string.IsNullOrWhiteSpace(hint)
                ? hint
                : root;
            familyLabels[familyId] = label;
            foreach (var member in members)
            {
                familyByKey[member] = familyId;
            }
        }

        return familyByKey.Count == 0
            ? CampaignPartFamilyMap.Empty
            : new CampaignPartFamilyMap(familyByKey, familyLabels, manualGroupSets, autoFamilyByKey);
    }
}
