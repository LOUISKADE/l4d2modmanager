using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Optimization;

namespace L4D2Mods.Infrastructure.Profiles;

/// <summary>
/// 把保存的 MOD 方案解析成一份「对当前已安装 MOD 的完整期望状态」。
///
/// 方案的意义是「这一局要装、要启用哪些 MOD」，因此对方案保存后新装的 MOD 采取
/// 缺省关闭（deny-by-default），而不是让它保持磁盘上的开启状态混进联机局。
/// 否则方案卡会显示「当前正在使用」，实际却多加载了方案之外的新 MOD。
/// 同时统一处理本地硬链接代理 <c>_lm_&lt;id&gt;.vpk</c> 与 <c>workshop\&lt;id&gt;.vpk</c> 的身份等价映射，
/// 避免关闭代理后旧方案静默停用工坊 MOD，也避免代理生效期间把原包与代理同时启用。
/// </summary>
public static class ProfileStateResolver
{
    public static Dictionary<string, bool> NormalizeStates(IReadOnlyDictionary<string, bool>? states)
    {
        var normalized = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (states is null)
        {
            return normalized;
        }

        foreach (var (key, value) in states)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            normalized[AddonListDocument.Normalize(key)] = value;
        }

        // 若历史方案是在本地代理开启期间保存的（_lm_<id>.vpk = true，workshop/<id>.vpk = false），
        // 统一将逻辑启用态归并到标准键 workshop/<id>.vpk，确保关闭代理后切换旧方案绝不静默停用。
        var promotedWorkshopKeys = new List<string>();
        foreach (var (normKey, enabled) in normalized)
        {
            if (!enabled) continue;
            if (LocalStagingService.TryExtractWorkshopId(normKey) is { } stagedWid)
            {
                promotedWorkshopKeys.Add($"workshop/{stagedWid}.vpk");
            }
        }

        foreach (var wsKey in promotedWorkshopKeys)
        {
            normalized[wsKey] = true;
        }

        return normalized;
    }

    public static string CanonicalizeStorageKey(string addonListKey)
    {
        if (LocalStagingService.TryExtractWorkshopId(addonListKey) is { } stagedWid)
        {
            return $"workshop\\{stagedWid}.vpk";
        }

        return addonListKey;
    }

    public static bool ResolveDesired(
        IReadOnlyDictionary<string, bool> normalizedStates,
        string? addonListKey) =>
        ResolveDesired(normalizedStates, addonListKey, activeStagedWorkshopIds: null);

    public static bool ResolveDesired(
        IReadOnlyDictionary<string, bool> normalizedStates,
        string? addonListKey,
        IReadOnlySet<string>? activeStagedWorkshopIds)
    {
        ArgumentNullException.ThrowIfNull(normalizedStates);
        if (string.IsNullOrWhiteSpace(addonListKey))
        {
            return false;
        }

        var norm = AddonListDocument.Normalize(addonListKey);
        if (LocalStagingService.TryExtractWorkshopId(norm) is { } stagedWid)
        {
            return (normalizedStates.TryGetValue(norm, out var direct) && direct)
                   || (normalizedStates.TryGetValue($"workshop/{stagedWid}.vpk", out var wsEnabled) && wsEnabled);
        }

        if (activeStagedWorkshopIds is { Count: > 0 }
            && TryExtractStandardWorkshopVpkId(norm) is { } workshopId
            && activeStagedWorkshopIds.Contains(workshopId))
        {
            // 该工坊 MOD 当前由 _lm_<id>.vpk 本地代理接管，不重复启用 workshop\<id>.vpk
            return false;
        }

        return normalizedStates.TryGetValue(norm, out var enabled) && enabled;
    }

    /// <summary>标准工坊键和本地代理映射到同一个物理需求，避免把缺失项计作已生效。</summary>
    public static int CountMissingEnabled(IEnumerable<string?> installedKeys, IReadOnlyDictionary<string, bool> states)
    {
        static string Canonical(string key) => AddonListDocument.Normalize(CanonicalizeStorageKey(key));
        var installed = installedKeys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => Canonical(k!)).ToHashSet(StringComparer.Ordinal);
        return states.Where(p => p.Value && !string.IsNullOrWhiteSpace(p.Key))
            .Select(p => Canonical(p.Key)).Distinct(StringComparer.Ordinal).Count(k => !installed.Contains(k));
    }

    public static int CountDifferences(
        IEnumerable<(string? AddonListKey, bool DiskEnabled)> mods,
        IReadOnlyDictionary<string, bool>? profileStates)
    {
        var list = mods.ToList();
        var activeStaged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in list)
        {
            if (LocalStagingService.TryExtractWorkshopId(key) is { } wid)
            {
                activeStaged.Add(wid);
            }
        }

        var normalized = NormalizeStates(profileStates);
        var differences = 0;
        foreach (var (key, diskEnabled) in list)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (ResolveDesired(normalized, key, activeStaged) != diskEnabled)
            {
                differences++;
            }
        }

        return differences;
    }

    private static string? TryExtractStandardWorkshopVpkId(string normalizedAddonKey)
    {
        if (!normalizedAddonKey.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase)
            || !normalizedAddonKey.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(normalizedAddonKey);
        return stem.Length > 0 && stem.All(char.IsDigit) ? stem : null;
    }
}
