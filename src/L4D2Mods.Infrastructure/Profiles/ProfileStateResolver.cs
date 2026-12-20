using L4D2Mods.Infrastructure.Configuration;

namespace L4D2Mods.Infrastructure.Profiles;

/// <summary>
/// 把保存的 MOD 方案解析成一份「对当前已安装 MOD 的完整期望状态」。
///
/// 方案的意义是「这一局要装、要启用哪些 MOD」，因此对方案保存后新装的 MOD 采取
/// 缺省关闭（deny-by-default），而不是让它保持磁盘上的开启状态混进联机局。
/// 否则方案卡会显示「当前正在使用」，实际却多加载了方案之外的新 MOD。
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

        return normalized;
    }

    public static bool ResolveDesired(
        IReadOnlyDictionary<string, bool> normalizedStates,
        string? addonListKey)
    {
        if (string.IsNullOrWhiteSpace(addonListKey))
        {
            return false;
        }

        return normalizedStates.TryGetValue(AddonListDocument.Normalize(addonListKey), out var enabled) && enabled;
    }

    public static int CountDifferences(
        IEnumerable<(string? AddonListKey, bool DiskEnabled)> mods,
        IReadOnlyDictionary<string, bool>? profileStates)
    {
        var normalized = NormalizeStates(profileStates);
        var differences = 0;
        foreach (var (key, diskEnabled) in mods)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (ResolveDesired(normalized, key) != diskEnabled)
            {
                differences++;
            }
        }

        return differences;
    }
}
