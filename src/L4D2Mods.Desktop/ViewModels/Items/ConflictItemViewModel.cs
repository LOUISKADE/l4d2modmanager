using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class ConflictItemViewModel
{
    public ConflictItemViewModel(
        ConflictGroupData groupData,
        IReadOnlyDictionary<string, ModItemViewModel> modsByKey,
        bool isIgnorePersisted = true)
    {
        ArgumentNullException.ThrowIfNull(groupData);
        ArgumentNullException.ThrowIfNull(modsByKey);

        EntryPaths = groupData.EntryPaths;
        EntryPath = groupData.EntryPath;
        TopLevel = groupData.TopLevel;
        SameContent = groupData.SameContent;
        IsCampaignPartOverlap = groupData.IsCampaignPartOverlap;
        CampaignFamilyLabel = groupData.CampaignFamilyLabel;
        IsBlockedLogic = groupData.IsBlockedLogic;
        IsMetadata = groupData.Items.Count > 0 && groupData.Items[0].IsMetadata;
        PlainSummary = !string.IsNullOrWhiteSpace(groupData.PlainSummary)
            ? groupData.PlainSummary
            : ModEffectAnalyzer.DescribeConflictPath(groupData.EntryPath);

        IsOverridden = groupData.IsOverridden;
        OverrideWinnerStableKey = groupData.OverrideWinnerStableKey;
        OverrideWinnerDisplayName = groupData.OverrideWinnerDisplayName;
        ConflictKey = groupData.ConflictKey;
        LegacyConflictKey = groupData.LegacyConflictKey;
        IsIgnored = groupData.IsIgnored;
        IsIgnorePersisted = isIgnorePersisted;

        var catLabel = CategoryLabel;
        var totalCompeting = groupData.Providers.Count;

        Providers = groupData.Providers
            .Select(p =>
            {
                modsByKey.TryGetValue(p.StableKey, out var modVm);
                var isWinner = IsOverridden
                               && !string.IsNullOrEmpty(OverrideWinnerStableKey)
                               && string.Equals(p.StableKey, OverrideWinnerStableKey, StringComparison.OrdinalIgnoreCase);
                var isLoser = IsOverridden && !isWinner;
                return new ConflictProviderViewModel
                {
                    StableKey = p.StableKey,
                    DisplayName = modVm?.DisplayName ?? p.DisplayName,
                    EffectSubtitle = modVm?.EffectSubtitle ?? "未能读取详细效果",
                    PreviewPath = modVm?.PreviewPath,
                    WorkshopId = modVm?.WorkshopId,
                    ScopeText = modVm?.ScopeText ?? "-",
                    ModTotalSizeText = modVm?.SizeText ?? "-",
                    CrcHex = $"0x{p.Crc32:X8}",
                    EntrySizeText = p.Length >= 1024 * 1024
                        ? $"{p.Length / 1024.0 / 1024.0:F1} MB"
                        : p.Length >= 1024 ? $"{p.Length / 1024.0:F1} KB" : $"{p.Length} B",
                    IsCurrentlyEnabled = modVm?.DraftEnabled ?? true,
                    IsOverrideWinner = isWinner,
                    IsOverriddenByOther = isLoser,
                    TotalCompetingCount = totalCompeting,
                    ResourceCategoryLabel = catLabel,
                };
            }).ToList();
    }

    public ConflictItemViewModel(
        IReadOnlyList<ResourceConflict> group,
        IReadOnlyDictionary<string, ModItemViewModel> modsByKey,
        IReadOnlyDictionary<string, OverrideRuleRecord>? activeOverridesByPath = null,
        IReadOnlySet<string>? ignoredConflictKeys = null,
        bool isIgnorePersisted = true)
    {
        var first = group[0];
        EntryPaths = group
            .Select(c => ConflictGrouping.NormalizeEntryPath(c.EntryPath))
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        EntryPath = first.EntryPath;
        TopLevel = first.TopLevel;
        SameContent = group.All(c => c.SameContent);
        IsBlockedLogic = group.Any(c => ConflictOverrideService.ClassifyTier(c.EntryPath) == OverrideTier.BlockedLogic);
        IsMetadata = first.IsMetadata;
        PlainSummary = ModEffectAnalyzer.DescribeConflictPath(first.EntryPath);

        // 检查该组内所有冲突路径是否均已通过无损覆盖补丁强行兼容
        if (activeOverridesByPath is { Count: > 0 } && EntryPaths.Count > 0)
        {
            var matchedRules = new List<OverrideRuleRecord>();
            foreach (var p in EntryPaths)
            {
                var norm = ConflictGrouping.NormalizeEntryPath(p);
                if (activeOverridesByPath.TryGetValue(norm, out var rule))
                {
                    matchedRules.Add(rule);
                }
            }

            if (matchedRules.Count == EntryPaths.Count)
            {
                IsOverridden = true;
                var distinctWinners = matchedRules
                    .Select(r => r.WinnerStableKey)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (distinctWinners.Count == 1)
                {
                    OverrideWinnerStableKey = distinctWinners[0];
                    OverrideWinnerDisplayName = modsByKey.TryGetValue(OverrideWinnerStableKey, out var winMod)
                        ? winMod.DisplayName
                        : matchedRules[0].WinnerDisplayName;
                }
                else
                {
                    OverrideWinnerDisplayName = "多项自定义补丁规则";
                }
            }
        }

        var sortedKeys = first.Providers
            .Select(p => p.StableKey)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        ConflictKey = ConflictGrouping.ComputeIgnoreKey(sortedKeys, TopLevel, EntryPaths);
        LegacyConflictKey = ConflictGrouping.ComputeLegacyIgnoreKey(sortedKeys, EntryPaths);
        IsIgnored = ConflictGrouping.IsGroupIgnored(sortedKeys, TopLevel, EntryPaths, ignoredConflictKeys);
        IsIgnorePersisted = isIgnorePersisted;

        var catLabel = CategoryLabel;
        var totalCompeting = first.Providers.Count;

        Providers = first.Providers
            .Select(p =>
            {
                modsByKey.TryGetValue(p.StableKey, out var modVm);
                var isWinner = IsOverridden
                               && !string.IsNullOrEmpty(OverrideWinnerStableKey)
                               && string.Equals(p.StableKey, OverrideWinnerStableKey, StringComparison.OrdinalIgnoreCase);
                var isLoser = IsOverridden && !isWinner;
                return new ConflictProviderViewModel
                {
                    StableKey = p.StableKey,
                    DisplayName = modVm?.DisplayName ?? p.DisplayName,
                    EffectSubtitle = modVm?.EffectSubtitle ?? "未能读取详细效果",
                    PreviewPath = modVm?.PreviewPath,
                    WorkshopId = modVm?.WorkshopId,
                    ScopeText = modVm?.ScopeText ?? "-",
                    ModTotalSizeText = modVm?.SizeText ?? "-",
                    CrcHex = $"0x{p.Crc32:X8}",
                    EntrySizeText = p.Length >= 1024 * 1024
                        ? $"{p.Length / 1024.0 / 1024.0:F1} MB"
                        : p.Length >= 1024 ? $"{p.Length / 1024.0:F1} KB" : $"{p.Length} B",
                    IsCurrentlyEnabled = modVm?.DraftEnabled ?? true,
                    IsOverrideWinner = isWinner,
                    IsOverriddenByOther = isLoser,
                    TotalCompetingCount = totalCompeting,
                    ResourceCategoryLabel = catLabel,
                };
            }).ToList();
    }

    public string ConflictKey { get; }
    public string LegacyConflictKey { get; }
    public bool IsIgnored { get; }
    public bool IsIgnorePersisted { get; }
    public string IgnoreButtonText => IsIgnored ? "取消忽略" : "忽略此冲突";
    public int CardColumnCount => Providers.Count >= 3 ? 3 : 2;

    public IReadOnlyList<string> EntryPaths { get; }
    public int FileCount => EntryPaths.Count;
    public string EntryPath { get; }
    public string EntryPathSummary => FileCount > 1 ? $"{EntryPath} 等 {FileCount} 个文件" : EntryPath;
    public string AllPathsJoined => string.Join("，", EntryPaths.Select(System.IO.Path.GetFileName));
    public string TopLevel { get; }
    public bool SameContent { get; }
    public bool IsCampaignPartOverlap { get; }
    public string? CampaignFamilyLabel { get; }
    public bool IsBlockedLogic { get; }
    public bool IsMetadata { get; }

    /// <summary>是否已通过无损覆盖补丁强行兼容并正在生效。</summary>
    public bool IsOverridden { get; }
    public string? OverrideWinnerStableKey { get; }
    public string? OverrideWinnerDisplayName { get; }

    /// <summary>是否全部为 L4D2 原生链式多插件脚本钩子（*_addon.nut）。</summary>
    public bool IsCoexistentScriptHook => EntryPaths.Count > 0 && EntryPaths.All(ConflictGrouping.IsCoexistentVScriptHook);

    /// <summary>通常无害、可安全折叠的冲突（sound.cache 缓存、*_addon.nut 链式钩子、同内容重叠或同战役地图分 P 内部共用资源）。</summary>
    public bool IsBenign => !IsOverridden && (SameContent || IsCampaignPartOverlap || EntryPaths.All(IsBenignPath));

    /// <summary>排序优先级：0 = 待处理实质冲突，1 = 已补丁兼容，2 = 通常无害，3 = 用户已忽略。</summary>
    public int SortBucket => IsIgnored ? 3 : (IsOverridden ? 1 : (IsBenign ? 2 : 0));

    public string PlainSummary { get; }
    public string DisplayHeadline => FileCount > 1 ? $"{PlainSummary}（共 {FileCount} 个文件）" : PlainSummary;
    public IReadOnlyList<ConflictProviderViewModel> Providers { get; }

    /// <summary>v3.0 冲突状态语义色调。</summary>
    public Tone ConflictTone => IsIgnored
        ? Tone.Neutral
        : (IsOverridden ? Tone.Patched : (IsBenign ? Tone.Ok : (IsBlockedLogic ? Tone.Danger : Tone.Pending)));

    /// <summary>v3.0 严重度语义色调。</summary>
    public Tone SeverityTone => SameContent ? Tone.Neutral : Tone.Danger;

    public string FocusGuidanceText => IsIgnored
        ? (IsIgnorePersisted
            ? "已手动忽略此冲突（已持久化保存，不再红标提醒）。如需重新处理，可点击右侧「取消忽略」或直接操作下方卡片。"
            : "已手动忽略此冲突（草稿待保存或保存未成功，当前仅本次运行有效）。如需重新处理，可点击右侧「取消忽略」或直接操作下方卡片。")
        : IsOverridden
            ? $"已通过无损补丁兼容：当前「{CategoryLabel}」采用「{OverrideWinnerDisplayName}」的版本，其余 MOD 的其他内容不受影响。如需换边，点击另一列即可无损切换。"
            : IsCampaignPartOverlap
                ? $"同战役地图分 P 共用资源（{CampaignFamilyLabel ?? "配套分包"}）：同一张第三方地图的多个分 P 引用相同材质/模型属正常打包结构，通常无需手动打覆盖补丁，保持分 P 共同启用即可。"
            : IsCoexistentScriptHook
                ? "L4D2 原生多插件链式脚本钩子（*_addon.nut）：引擎会依次执行所有已启用 MOD 的该脚本，通常可安全共存，无需停用任何一方（仅在两者修改同一导演变量时才可能互相影响）。"
                : IsBenign
                    ? "通常无害（可安全忽略）：这是作者打包时附带的缓存/重复文件（如 sound.cache），一般不影响游玩，无需停用任何 MOD，直接忽略即可。"
                : Providers.Count >= 3
                    ? $"提示：共 {Providers.Count} 个 MOD 竞争同一组「{CategoryLabel}」。可在矩阵中逐类选择胜出项，或在列头停用不需要的 MOD。"
                    : $"提示：以下 {Providers.Count} 个 MOD 修改了同一组「{CategoryLabel}」，只能生效其一。可在矩阵中选择胜出项，或在列头选择「只留这个」。";

    public string ProviderSummary => IsIgnored
        ? Loc.Pick($"已忽略 · 共 {Providers.Count} 个 MOD（不计入冲突提醒）", $"Ignored · {Providers.Count} mods")
        : IsOverridden
            ? Loc.Pick($"已补丁兼容 · 优先「{OverrideWinnerDisplayName}」（其余 MOD 保留）", $"Patched · Winner: {OverrideWinnerDisplayName}")
            : IsCampaignPartOverlap
                ? Loc.Pick($"同地图分 P 共用资源 · {Providers.Count} 个配套分包（已自动折叠）", $"Campaign part overlap · {Providers.Count} companion parts (folded)")
            : IsCoexistentScriptHook
                ? Loc.Pick($"多插件链式脚本钩子 · {Providers.Count} 个 MOD 可顺序共存", $"Coexistent VScript hook · {Providers.Count} mods")
                : IsBenign
                    ? Loc.Pick($"通常无害 · {Providers.Count} 个 MOD 均含此缓存文件（可直接忽略）", $"Benign cache overlap · {Providers.Count} mods")
                : FileCount > 1
                    ? Loc.Pick($"{Providers.Count} 个 MOD 竞争 {FileCount} 个同类文件（已自动合并）", $"{Providers.Count} mods compete on {FileCount} files")
                    : Loc.Pick($"{Providers.Count} 个 MOD 竞争同一资源", $"{Providers.Count} mods compete on the same asset");

    internal static bool IsBenignPath(string path) => ConflictGrouping.IsBenignPath(path);
    public string SeverityLabel => SameContent
        ? Loc.Pick("内容可能相同（可折叠）", "Identical content (foldable)")
        : Loc.Pick("内容不同 · 仅会生效其一", "Different content · one winner");

    public string CategoryLabel
    {
        get
        {
            var top = TopLevel.ToLowerInvariant();
            if (top == "sound")
            {
                if (EntryPaths.All(p => p.Contains("/gunfire/", StringComparison.OrdinalIgnoreCase)
                                        || p.Contains("_fire", StringComparison.OrdinalIgnoreCase)
                                        || p.Contains("shoot", StringComparison.OrdinalIgnoreCase)))
                {
                    return Loc.Pick("开火音效", "Gunfire SFX");
                }

                if (EntryPaths.All(p => p.Contains("/gunother/", StringComparison.OrdinalIgnoreCase)
                                        || p.Contains("reload", StringComparison.OrdinalIgnoreCase)
                                        || p.Contains("deploy", StringComparison.OrdinalIgnoreCase)
                                        || p.Contains("clip", StringComparison.OrdinalIgnoreCase)))
                {
                    return Loc.Pick("换弹 / 机械音效", "Reload / Foley SFX");
                }

                if (EntryPaths.All(p => p.StartsWith("sound/music/", StringComparison.OrdinalIgnoreCase)))
                {
                    return Loc.Pick("背景音乐", "Music / BGM");
                }

                if (EntryPaths.All(p => p.Contains("/voice/", StringComparison.OrdinalIgnoreCase)))
                {
                    return Loc.Pick("角色语音", "Voice Lines");
                }

                return Loc.Pick("音效 / 语音", "Audio / Voice");
            }

            if (top == "materials")
            {
                if (EntryPaths.All(p => p.StartsWith("materials/vgui/", StringComparison.OrdinalIgnoreCase)))
                {
                    return Loc.Pick("图标 / 界面贴图", "UI / Icons");
                }

                return Loc.Pick("贴图 / 材质", "Textures");
            }

            return top switch
            {
                "models" => Loc.Pick("3D 模型", "3D Model"),
                "scripts" => IsCoexistentScriptHook
                    ? Loc.Pick("链式脚本钩子", "VScript Hook")
                    : Loc.Pick("脚本 / 数值", "Scripts / Logic"),
                "maps" => Loc.Pick("地图", "Maps"),
                "missions" => Loc.Pick("战役任务", "Campaign Missions"),
                "particles" => Loc.Pick("粒子特效", "Particles"),
                "resource" => Loc.Pick("界面 / HUD", "UI / HUD"),
                _ => TopLevel,
            };
        }
    }
}
