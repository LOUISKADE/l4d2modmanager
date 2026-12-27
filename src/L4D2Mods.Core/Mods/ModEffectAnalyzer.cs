namespace L4D2Mods.Core.Mods;

/// <summary>单个被替换/修改的游戏对象及其效果标注（纯本地规则解析，不依赖 AI）。</summary>
public sealed record ModTargetAnnotation
{
    /// <summary>资源类型：模型 / 贴图 / 第一人称视角 / 音效 / 语音 / 音乐 / 界面HUD / 战役任务 / 地图文件 / 玩法脚本 / 武器数值。</summary>
    public required string AssetKind { get; init; }

    /// <summary>具体对象：例如 尼克(Nick) / AK-47 / 医疗包 / Tank(坦克) / 主菜单。</summary>
    public required string TargetObject { get; init; }

    /// <summary>给人看的简明效果描述，例如「替换 医疗包 的贴图与模型」。</summary>
    public required string EffectSummary { get; init; }

    /// <summary>英文界面简明效果描述。</summary>
    public string EffectSummaryEn { get; init; } = string.Empty;

    /// <summary>英文界面具体对象名称。</summary>
    public string TargetObjectEn { get; init; } = string.Empty;

    /// <summary>匹配到的文件数。</summary>
    public int FileCount { get; init; }

    /// <summary>代表性内部路径样例（最多 3 条）。</summary>
    public IReadOnlyList<string> SamplePaths { get; init; } = Array.Empty<string>();
}

/// <summary>一个 MOD 的离线效果分析结论。</summary>
public sealed record ModEffectAnalysis
{
    /// <summary>一句话副标题，用于名称意义不明时直接说明实际效果。</summary>
    public required string EffectSubtitle { get; init; }

    /// <summary>英文界面一句话副标题。</summary>
    public string EffectSubtitleEn { get; init; } = string.Empty;

    /// <summary>具体替换对象与效果标注列表（按重要度与文件数排序）。</summary>
    public required IReadOnlyList<ModTargetAnnotation> Annotations { get; init; }

    /// <summary>从 addoninfo.txt 或脚本中提取出的补充说明（若存在）。</summary>
    public string? ExtractedDescription { get; init; }

    /// <summary>是否包含 <c>missions/*</c> 第三方战役任务定义。</summary>
    public bool HasCampaignMissions { get; init; }

    /// <summary>是否包含真实 <c>maps/*.bsp</c> 地图主体文件（不含纯 .nav/.txt 附属数据）。</summary>
    public bool HasMapBsp { get; init; }

    /// <summary>是否包含第三方战役任务或真实 BSP 地图主体（供多 Part 战役地图识别唯一数据源使用）。</summary>
    public bool HasCampaignOrMapContent => HasCampaignMissions || HasMapBsp;
}

/// <summary>
/// 纯本地、零 AI 依赖的 L4D2 VPK 内容与效果辨认引擎。
/// 通过解析 VPK 内部 Source 引擎标准路径（models / materials / sound / scripts / maps / missions / resource）
/// 以及 addoninfo.txt 关键词，精确识别被替换的幸存者、特感、武器、物品、界面与脚本效果。
/// </summary>
public static class ModEffectAnalyzer
{
    public const string AssetKindCampaignMission = "战役任务";
    public const string AssetKindMapFile = "地图文件";

    private static readonly (string Token, string Label)[] SurvivorRules =
    {
        ("gambler", "尼克 (Nick)"),
        ("producer", "罗谢尔 (Rochelle)"),
        ("coach", "教练 (Coach)"),
        ("mechanic", "埃利斯 (Ellis)"),
        ("namvet", "比尔 (Bill)"),
        ("teenangst", "佐伊 (Zoey)"),
        ("biker", "弗朗西斯 (Francis)"),
        ("manager", "路易斯 (Louis)"),
    };

    private static readonly (string Token, string Label)[] InfectedRules =
    {
        ("hulk", "坦克 (Tank)"),
        ("tank", "坦克 (Tank)"),
        ("witch", "女巫 (Witch)"),
        ("hunter", "Hunter"),
        ("smoker", "Smoker"),
        ("boomette", "女 Boomer"),
        ("boomer", "Boomer"),
        ("charger", "Charger"),
        ("jockey", "Jockey"),
        ("spitter", "Spitter"),
        ("common_", "普通感染者"),
        ("common/", "普通感染者"),
    };

    private static readonly (string Token, string Label)[] WeaponAndItemRules =
    {
        // 主武器
        ("ak47", "AK-47 步枪"),
        ("m16a2", "M16 步枪"),
        ("rifle_m16", "M16 步枪"),
        ("rifle_desert", "SCAR 三连发步枪"),
        ("scar", "SCAR 步枪"),
        ("sg552", "SG552 步枪"),
        ("m60", "M60 重机枪"),
        ("smg_silenced", "消音冲锋枪 (MAC-10)"),
        ("silenced_smg", "消音冲锋枪 (MAC-10)"),
        ("smg_a", "消音冲锋枪 (MAC-10)"),
        ("smg_mp5", "MP5 冲锋枪"),
        ("smg_uzi", "UZI 冲锋枪"),
        ("w_smg_uzi", "UZI 冲锋枪"),
        ("shotgun_chrome", "铬合金霰弹枪"),
        ("pumpshotgun", "木喷 (泵动霰弹枪)"),
        ("shotgun_spas", "SPAS-12 连喷"),
        ("autoshotgun", "一代连喷 (M1014)"),
        ("hunting_rifle", "木狙 (猎枪)"),
        ("sniper_military", "军狙 (G3SG1)"),
        ("sniper_awp", "AWP 狙击枪"),
        ("sniper_scout", "鸟狙 (Scout)"),
        ("grenade_launcher", "榴弹发射器"),
        // 副武器
        ("desert_eagle", "马格南 (沙漠之鹰)"),
        ("magnum", "马格南 (沙漠之鹰)"),
        ("pistol_magnum", "马格南 (沙漠之鹰)"),
        ("pistol", "手枪"),
        // 近战
        ("katana", "武士刀"),
        ("machete", "砍刀"),
        ("fireaxe", "消防斧"),
        ("crowbar", "撬棍"),
        ("frying_pan", "平底锅"),
        ("electric_guitar", "电吉他"),
        ("guitar", "电吉他"),
        ("cricket_bat", "板球拍"),
        ("baseball_bat", "棒球棍"),
        ("chainsaw", "电锯"),
        ("tonfa", "警棍"),
        ("golfclub", "高尔夫球杆"),
        ("pitchfork", "干草叉"),
        ("shovel", "铁铲"),
        ("knife", "军用小刀"),
        // 医疗与投掷
        ("medkit", "医疗包"),
        ("first_aid", "医疗包"),
        ("painpills", "止痛药"),
        ("pain_pills", "止痛药"),
        ("adrenaline", "肾上腺素"),
        ("defibrillator", "电击器"),
        ("molotov", "燃烧瓶"),
        ("pipebomb", "土制炸弹"),
        ("pipe_bomb", "土制炸弹"),
        ("vomitjar", "胆汁瓶"),
        ("bile", "胆汁瓶"),
        ("upgradepack_incendiary", "燃烧弹药包"),
        ("upgradepack_explosive", "高爆弹药包"),
        ("ammo_stack", "弹药堆"),
        ("gascan", "汽油桶"),
        ("propanetank", "煤气罐"),
        ("oxygentank", "氧气瓶"),
        ("gnome", "小矮人玩偶"),
        ("cola", "可乐箱"),
        ("flashlight", "手电筒光束"),
        ("music/unalive", "倒地 / 团灭音乐"),
        ("music/flu", "安全屋 / 章节音乐"),
    };

    private static readonly (string Token, string Label)[] UiRules =
    {
        ("loading", "加载画面 / 背景"),
        ("mainmenu", "主菜单界面"),
        ("background", "主菜单背景"),
        ("crosshair", "准星样式"),
        ("s_panel", "角色状态栏头像"),
        ("select_", "选人界面头像"),
        ("hud", "HUD 界面"),
        ("vgui/icons", "物品/武器图标"),
        ("vgui/hud", "HUD 图标"),
        ("spray", "喷漆图案"),
    };

    private static readonly (string Token, string Label)[] ObjectRules =
        SurvivorRules.Concat(InfectedRules).Concat(WeaponAndItemRules).ToArray();

    public static ModEffectAnalysis Analyze(IEnumerable<string> entryPaths, string? addonInfoRaw = null)
    {
        var normalized = entryPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('\\', '/').TrimStart('/').ToLowerInvariant())
            .ToList();

        if (normalized.Count == 0)
        {
            return new ModEffectAnalysis
            {
                EffectSubtitle = "空包或无法读取内部资源",
                EffectSubtitleEn = "Empty package or unreadable internal assets",
                Annotations = Array.Empty<ModTargetAnnotation>(),
                ExtractedDescription = ExtractAddonInfoField(addonInfoRaw, "addonDescription"),
            };
        }

        // Key: (TargetObject, AssetKind) -> (Count, Samples)
        var buckets = new Dictionary<(string Target, string Kind), (int Count, List<string> Samples)>();
        var hasCampaignMissions = false;
        var hasMapBsp = false;

        void AddHit(string target, string kind, string path)
        {
            var key = (target, kind);
            if (!buckets.TryGetValue(key, out var b))
            {
                b = (0, new List<string>());
            }

            b.Count++;
            if (b.Samples.Count < 3)
            {
                b.Samples.Add(path);
            }

            buckets[key] = b;
        }

        foreach (var path in normalized)
        {
            if (IsMetadataFile(path)) continue;

            var slash = path.IndexOf('/', StringComparison.Ordinal);
            var top = slash > 0 ? path[..slash] : "(root)";

            switch (top)
            {
                case "missions":
                    hasCampaignMissions = true;
                    AddHit("第三方战役", AssetKindCampaignMission, path);
                    break;

                case "maps":
                    if (path.EndsWith(".bsp", StringComparison.Ordinal))
                    {
                        hasMapBsp = true;
                        AddHit("自定义地图", AssetKindMapFile, path);
                    }
                    else
                    {
                        AddHit("地图附属数据", AssetKindMapFile, path);
                    }
                    break;

                case "models":
                {
                    var isViewModel = path.Contains("/v_models/", StringComparison.Ordinal) || path.Contains("/arms/", StringComparison.Ordinal);
                    var kind = isViewModel ? "第一人称模型" : "3D 模型";
                    var target = DetectObject(path) ?? (isViewModel ? "第一人称视角" : "场景/通用模型");
                    AddHit(target, kind, path);
                    break;
                }

                case "materials":
                {
                    if (path.StartsWith("materials/vgui/", StringComparison.Ordinal) ||
                        path.StartsWith("materials/console/", StringComparison.Ordinal))
                    {
                        var uiTarget = MatchFirst(path, UiRules) ?? DetectObject(path) ?? "界面 / 图标";
                        AddHit(uiTarget, "界面贴图", path);
                    }
                    else if (path.StartsWith("materials/skybox/", StringComparison.Ordinal))
                    {
                        AddHit("天空盒光照", "环境贴图", path);
                    }
                    else
                    {
                        var target = DetectObject(path) ?? "材质贴图";
                        AddHit(target, "贴图材质", path);
                    }
                    break;
                }

                case "sound":
                {
                    if (path.StartsWith("sound/music/", StringComparison.Ordinal))
                    {
                        var musicTarget = path.Contains("tank", StringComparison.Ordinal) ? "坦克 BGM"
                            : path.Contains("witch", StringComparison.Ordinal) ? "女巫 BGM"
                            : path.Contains("horde", StringComparison.Ordinal) ? "尸潮 BGM"
                            : path.Contains("safe", StringComparison.Ordinal) ? "安全屋音乐"
                            : "游戏音乐 / BGM";
                        AddHit(musicTarget, "音乐替换", path);
                    }
                    else if (path.Contains("/voice/", StringComparison.Ordinal))
                    {
                        var who = MatchFirst(path, SurvivorRules) ?? "角色";
                        AddHit(who, "语音替换", path);
                    }
                    else
                    {
                        var target = DetectObject(path) ?? "环境/通用音效";
                        AddHit(target, "音效替换", path);
                    }
                    break;
                }

                case "scripts":
                {
                    if (path.StartsWith("scripts/vscripts/", StringComparison.Ordinal))
                    {
                        AddHit("VScript 玩法逻辑", "玩法脚本", path);
                    }
                    else if (path.StartsWith("scripts/weapon_", StringComparison.Ordinal) ||
                             path.StartsWith("scripts/melee/", StringComparison.Ordinal))
                    {
                        var weapon = MatchFirst(path, WeaponAndItemRules) ?? "武器";
                        AddHit(weapon, "武器数值脚本", path);
                    }
                    else if (path.StartsWith("scripts/talker/", StringComparison.Ordinal))
                    {
                        AddHit("角色对话规则", "语音脚本", path);
                    }
                    else if (path.Contains("population", StringComparison.Ordinal) || path.Contains("director", StringComparison.Ordinal))
                    {
                        AddHit("导演/刷怪系统", "玩法脚本", path);
                    }
                    else
                    {
                        AddHit("游戏配置脚本", "脚本修改", path);
                    }
                    break;
                }

                case "resource":
                    AddHit(MatchFirst(path, UiRules) ?? "HUD / 字体界面", "界面布局", path);
                    break;

                case "particles":
                    AddHit(DetectObject(path) ?? "粒子视觉特效", "特效替换", path);
                    break;

                case "cfg":
                case "console":
                    AddHit("控制台/参数配置", "配置脚本", path);
                    break;

                default:
                    AddHit(top, "其他资源", path);
                    break;
            }
        }

        // 合并同一 TargetObject 下的多种 AssetKind（例如 医疗包 同时有 3D 模型 + 贴图材质 → "替换 医疗包（3D 模型 + 贴图材质）"）
        var groupedByTarget = buckets
            .GroupBy(kv => kv.Key.Target)
            .Select(g =>
            {
                var kinds = g.OrderByDescending(x => x.Value.Count).Select(x => x.Key.Kind).Distinct().ToList();
                var totalFiles = g.Sum(x => x.Value.Count);
                var samples = g.SelectMany(x => x.Value.Samples).Distinct().Take(3).ToList();
                var kindText = string.Join(" / ", kinds);

                var summary = kinds.Any(k => k.Contains("脚本", StringComparison.Ordinal) || k.Contains("战役", StringComparison.Ordinal) || k.Contains("地图", StringComparison.Ordinal))
                    ? $"{g.Key}（{kindText}，{totalFiles} 个文件）"
                    : $"替换「{g.Key}」的{kindText}";

                var targetEn = TranslateTargetToEnglish(g.Key);
                var kindTextEn = string.Join(" / ", kinds.Select(TranslateKindToEnglish).Distinct());
                var summaryEn = kinds.Any(k => k.Contains("脚本", StringComparison.Ordinal) || k.Contains("战役", StringComparison.Ordinal) || k.Contains("地图", StringComparison.Ordinal))
                    ? $"{targetEn} ({kindTextEn}, {totalFiles} file{(totalFiles == 1 ? "" : "s")})"
                    : $"Replaces {targetEn} ({kindTextEn})";

                return new ModTargetAnnotation
                {
                    TargetObject = g.Key,
                    TargetObjectEn = targetEn,
                    AssetKind = kindText,
                    EffectSummary = summary,
                    EffectSummaryEn = summaryEn,
                    FileCount = totalFiles,
                    SamplePaths = samples,
                };
            })
            .OrderByDescending(a => PriorityWeight(a.AssetKind))
            .ThenByDescending(a => a.FileCount)
            .ToList();

        var subtitle = BuildSubtitle(groupedByTarget);
        var subtitleEn = BuildSubtitleEn(groupedByTarget);

        return new ModEffectAnalysis
        {
            EffectSubtitle = subtitle,
            EffectSubtitleEn = subtitleEn,
            Annotations = groupedByTarget,
            ExtractedDescription = ExtractAddonInfoField(addonInfoRaw, "addonDescription")
                                   ?? ExtractAddonInfoField(addonInfoRaw, "addonTagline"),
            HasCampaignMissions = hasCampaignMissions,
            HasMapBsp = hasMapBsp,
        };
    }

    /// <summary>
    /// 识别冲突资源路径对应的具体游戏对象标签（供冲突混搭矩阵按对象聚合，G3）。
    /// 复用与 <see cref="DescribeConflictPath"/> 完全一致的归一化与规则匹配逻辑；
    /// 音频缓存（sound.cache）或未命中任何对象/UI 规则时返回 null。
    /// </summary>
    public static string? DetectConflictObject(string? entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
        {
            return null;
        }

        var lower = entryPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (lower == "sound/sound.cache")
        {
            return null;
        }

        if (lower.Contains("tvanimstatic", StringComparison.Ordinal))
        {
            return "电视机道具";
        }

        return DetectObject(lower) ?? MatchFirst(lower, UiRules);
    }

    /// <summary>根据冲突路径返回通俗中文解释，帮助不懂行的玩家一眼看懂冲突改了什么。</summary>
    public static string DescribeConflictPath(string entryPath)
    {
        ArgumentNullException.ThrowIfNull(entryPath);
        var lower = entryPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

        if (lower == "sound/sound.cache")
        {
            return "音频缓存文件 (sound.cache，通常无害)";
        }

        if (lower.Contains("tvanimstatic", StringComparison.Ordinal))
        {
            return "同时修改了【电视机道具】的贴图材质";
        }

        var obj = DetectObject(lower) ?? MatchFirst(lower, UiRules);
        var kind = lower.StartsWith("models/", StringComparison.Ordinal) ? "模型"
            : lower.StartsWith("materials/vgui/", StringComparison.Ordinal) ? "界面/图标贴图"
            : lower.StartsWith("materials/", StringComparison.Ordinal) ? "贴图材质"
            : lower.StartsWith("sound/music/", StringComparison.Ordinal) ? "背景音乐"
            : lower.StartsWith("sound/", StringComparison.Ordinal) ? "音效"
            : lower.StartsWith("scripts/vscripts/", StringComparison.Ordinal) ? "玩法脚本"
            : lower.StartsWith("scripts/", StringComparison.Ordinal) ? "数值/配置脚本"
            : lower.StartsWith("maps/", StringComparison.Ordinal) || lower.StartsWith("missions/", StringComparison.Ordinal) ? "地图文件"
            : lower.StartsWith("resource/", StringComparison.Ordinal) ? "HUD 界面布局"
            : "游戏资源";

        return obj is not null
            ? $"同时修改了【{obj}】的{kind}"
            : $"同时修改了同一份{kind}";
    }

    private static string BuildSubtitle(IReadOnlyList<ModTargetAnnotation> annotations)
    {
        if (annotations.Count == 0)
        {
            return "未识别到具体游戏资源";
        }

        var top = annotations.Take(2).Select(a => a.EffectSummary).ToList();
        var text = string.Join(" · ", top);
        if (annotations.Count > 2)
        {
            text += $" 等 {annotations.Count} 类效果";
        }

        return text;
    }

    private static string BuildSubtitleEn(IReadOnlyList<ModTargetAnnotation> annotations)
    {
        if (annotations.Count == 0)
        {
            return "No recognized game assets";
        }

        var top = annotations.Take(2)
            .Select(a => string.IsNullOrWhiteSpace(a.EffectSummaryEn) ? a.EffectSummary : a.EffectSummaryEn)
            .ToList();
        var text = string.Join(" · ", top);
        if (annotations.Count > 2)
        {
            text += $" (+{annotations.Count - 2} more)";
        }

        return text;
    }

    /// <summary>将中文对象标签映射为英文可读名称（供英文界面与冲突对象标题共用）。</summary>
    public static string TranslateTargetToEnglish(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return label;
        if (TargetEnMap.TryGetValue(label, out var en)) return en;
        return label;
    }

    private static string TranslateKindToEnglish(string kind) => kind switch
    {
        "战役任务" => "Campaign Mission",
        "地图文件" => "Map Files",
        "第一人称模型" => "Viewmodel",
        "3D 模型" => "3D Model",
        "界面贴图" => "UI Texture",
        "环境贴图" => "Skybox",
        "贴图材质" => "Textures",
        "音乐替换" => "Music",
        "语音替换" => "Voice",
        "音效替换" => "Audio",
        "玩法脚本" => "VScript",
        "武器数值脚本" => "Weapon Script",
        "语音脚本" => "Talker Script",
        "脚本修改" => "Script",
        "界面布局" => "UI Layout",
        "特效替换" => "Particles",
        "配置脚本" => "CFG",
        "其他资源" => "Other Assets",
        _ => kind,
    };

    private static readonly Dictionary<string, string> TargetEnMap = new(StringComparer.Ordinal)
    {
        ["尼克 (Nick)"] = "Nick",
        ["罗谢尔 (Rochelle)"] = "Rochelle",
        ["教练 (Coach)"] = "Coach",
        ["埃利斯 (Ellis)"] = "Ellis",
        ["比尔 (Bill)"] = "Bill",
        ["佐伊 (Zoey)"] = "Zoey",
        ["弗朗西斯 (Francis)"] = "Francis",
        ["路易斯 (Louis)"] = "Louis",
        ["坦克 (Tank)"] = "Tank",
        ["女巫 (Witch)"] = "Witch",
        ["女 Boomer"] = "Boomette",
        ["普通感染者"] = "Common Infected",
        ["AK-47 步枪"] = "AK-47",
        ["M16 步枪"] = "M16 Rifle",
        ["SCAR 三连发步枪"] = "SCAR Rifle",
        ["SCAR 步枪"] = "SCAR Rifle",
        ["SG552 步枪"] = "SG552",
        ["M60 重机枪"] = "M60",
        ["消音冲锋枪 (MAC-10)"] = "Silenced SMG",
        ["MP5 冲锋枪"] = "MP5 SMG",
        ["UZI 冲锋枪"] = "UZI SMG",
        ["铬合金霰弹枪"] = "Chrome Shotgun",
        ["木喷 (泵动霰弹枪)"] = "Pump Shotgun",
        ["SPAS-12 连喷"] = "SPAS-12",
        ["一代连喷 (M1014)"] = "Auto Shotgun",
        ["木狙 (猎枪)"] = "Hunting Rifle",
        ["军狙 (G3SG1)"] = "Military Sniper",
        ["AWP 狙击枪"] = "AWP Sniper",
        ["鸟狙 (Scout)"] = "Scout Sniper",
        ["榴弹发射器"] = "Grenade Launcher",
        ["马格南 (沙漠之鹰)"] = "Magnum Pistol",
        ["手枪"] = "Pistol",
        ["武士刀"] = "Katana",
        ["砍刀"] = "Machete",
        ["消防斧"] = "Fire Axe",
        ["撬棍"] = "Crowbar",
        ["平底锅"] = "Frying Pan",
        ["电吉他"] = "Electric Guitar",
        ["板球拍"] = "Cricket Bat",
        ["棒球棍"] = "Baseball Bat",
        ["电锯"] = "Chainsaw",
        ["警棍"] = "Tonfa",
        ["高尔夫球杆"] = "Golf Club",
        ["干草叉"] = "Pitchfork",
        ["铁铲"] = "Shovel",
        ["军用小刀"] = "Combat Knife",
        ["医疗包"] = "First Aid Kit",
        ["止痛药"] = "Pain Pills",
        ["肾上腺素"] = "Adrenaline",
        ["电击器"] = "Defibrillator",
        ["燃烧瓶"] = "Molotov",
        ["土制炸弹"] = "Pipe Bomb",
        ["胆汁瓶"] = "Bile Jar",
        ["燃烧弹药包"] = "Incendiary Ammo",
        ["高爆弹药包"] = "Explosive Ammo",
        ["弹药堆"] = "Ammo Pile",
        ["汽油桶"] = "Gas Can",
        ["煤气罐"] = "Propane Tank",
        ["氧气瓶"] = "Oxygen Tank",
        ["小矮人玩偶"] = "Gnome",
        ["可乐箱"] = "Cola Bottles",
        ["手电筒光束"] = "Flashlight",
        ["倒地 / 团灭音乐"] = "Incap / Death Music",
        ["安全屋 / 章节音乐"] = "Saferoom / Chapter Music",
        ["加载画面 / 背景"] = "Loading Screen",
        ["主菜单界面"] = "Main Menu",
        ["主菜单背景"] = "Menu Background",
        ["准星样式"] = "Crosshair",
        ["角色状态栏头像"] = "Survivor HUD Portrait",
        ["选人界面头像"] = "Lobby Portrait",
        ["HUD 界面"] = "HUD",
        ["物品/武器图标"] = "Item / Weapon Icons",
        ["HUD 图标"] = "HUD Icons",
        ["喷漆图案"] = "Spray",
        ["第三方战役"] = "Custom Campaign",
        ["自定义地图"] = "Custom Map",
        ["地图附属数据"] = "Map Aux Data",
        ["第一人称视角"] = "First-Person Arms",
        ["场景/通用模型"] = "World / Prop Models",
        ["界面 / 图标"] = "UI / Icons",
        ["天空盒光照"] = "Skybox",
        ["材质贴图"] = "World Textures",
        ["坦克 BGM"] = "Tank BGM",
        ["女巫 BGM"] = "Witch BGM",
        ["尸潮 BGM"] = "Horde BGM",
        ["安全屋音乐"] = "Saferoom Music",
        ["游戏音乐 / BGM"] = "Game Music / BGM",
        ["角色"] = "Character",
        ["环境/通用音效"] = "Ambient / SFX",
        ["VScript 玩法逻辑"] = "VScript Gameplay",
        ["武器"] = "Weapons",
        ["角色对话规则"] = "Survivor Talker",
        ["导演/刷怪系统"] = "AI Director",
        ["游戏配置脚本"] = "Game Config Scripts",
        ["HUD / 字体界面"] = "HUD / Fonts",
        ["粒子视觉特效"] = "Particle Effects",
        ["控制台/参数配置"] = "Console CFG",
        ["电视机道具"] = "TV Prop",
    };

    private static int PriorityWeight(string kind)
    {
        if (kind.Contains("战役", StringComparison.Ordinal) || kind.Contains("地图", StringComparison.Ordinal)) return 100;
        if (kind.Contains("玩法脚本", StringComparison.Ordinal) || kind.Contains("数值", StringComparison.Ordinal)) return 90;
        if (kind.Contains("模型", StringComparison.Ordinal)) return 80;
        if (kind.Contains("贴图", StringComparison.Ordinal)) return 70;
        if (kind.Contains("音乐", StringComparison.Ordinal) || kind.Contains("语音", StringComparison.Ordinal) || kind.Contains("音效", StringComparison.Ordinal)) return 60;
        if (kind.Contains("界面", StringComparison.Ordinal)) return 50;
        return 10;
    }

    private static string? DetectObject(string lowerPath)
    {
        return FindBestRule(lowerPath, ObjectRules)?.Label;
    }

    private static string? MatchFirst(string lowerPath, (string Token, string Label)[] rules)
    {
        return FindBestRule(lowerPath, rules)?.Label;
    }

    /// <summary>
    /// 取「最具体」的匹配：token 越长越优先（propanetank 胜过 tank，vgui/hud 胜过 hud），
    /// 且纯字母数字 token 必须落在词边界，避免 switch001 被当成 witch、mechanical 被当成 mechanic。
    /// 含 _ / - 的复杂 token 允许前缀匹配（如 common_male 命中 common_）。
    /// </summary>
    private static (string Token, string Label)? FindBestRule(
        string lowerPath,
        IReadOnlyList<(string Token, string Label)> rules)
    {
        (string Token, string Label)? best = null;
        foreach (var rule in rules)
        {
            if (string.IsNullOrEmpty(rule.Token))
            {
                continue;
            }

            var index = 0;
            while ((index = lowerPath.IndexOf(rule.Token, index, StringComparison.Ordinal)) >= 0)
            {
                // 只把「字母」视为粘连：数字/下划线/斜杠/点都是合法的资源名分隔（propanetank001a 应命中 propanetank）。
                var beforeOk = index == 0 || !char.IsLetter(lowerPath[index - 1]);
                var end = index + rule.Token.Length;
                var tokenAllowsSuffix = rule.Token[^1] is '_' or '-' or '/';
                var afterOk = tokenAllowsSuffix || end >= lowerPath.Length || !char.IsLetter(lowerPath[end]);
                if (beforeOk && afterOk)
                {
                    if (best is null || rule.Token.Length > best.Value.Token.Length)
                    {
                        best = rule;
                    }

                    break;
                }

                index++;
            }
        }

        return best;
    }

    private static bool IsMetadataFile(string lowerPath)
    {
        if (lowerPath.Contains('/', StringComparison.Ordinal)) return false;
        return lowerPath == "addoninfo.txt"
               || lowerPath.StartsWith("addonimage", StringComparison.Ordinal)
               || lowerPath == "addonicon.jpg"
               || lowerPath == "addonicon.png";
    }

    private static string? ExtractAddonInfoField(string? raw, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        // Valve 官方 addoninfo.txt 规范允许键名不带引号（如 addonDescription "..."）
        var match = System.Text.RegularExpressions.Regex.Match(
            raw,
            $@"(?:^|\s)""?{System.Text.RegularExpressions.Regex.Escape(fieldName)}""?\s+""([^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
        var value = match.Success ? match.Groups[1].Value.Trim() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
