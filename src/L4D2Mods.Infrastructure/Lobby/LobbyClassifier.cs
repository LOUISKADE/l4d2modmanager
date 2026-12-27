using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Packing;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;

namespace L4D2Mods.Infrastructure.Lobby;

/// <summary>某类资源在包内出现的证据。</summary>
public sealed record ScopeEvidence
{
    public required string Kind { get; init; }

    public int EntryCount { get; init; }

    public IReadOnlyList<string> Samples { get; init; } = Array.Empty<string>();
}

/// <summary>一个条目的联机分类结论。</summary>
public sealed record ScopeClassification
{
    public required string StableKey { get; init; }

    public required string Title { get; init; }

    public required string Scope { get; init; }

    /// <summary>author / host / verified / heuristic / unknown。</summary>
    public required string EvidenceLevel { get; init; }

    /// <summary>给人看的一句话理由。</summary>
    public required string Reason { get; init; }

    public IReadOnlyList<ScopeEvidence> Evidences { get; init; } = Array.Empty<ScopeEvidence>();

    /// <summary>这一类在「加入朋友房间」时该怎么做。</summary>
    public required string JoinAction { get; init; }

    /// <summary>这一类在「我接替房主」时该怎么做。</summary>
    public required string HostAction { get; init; }
}

public sealed record LobbyClassificationReport
{
    public required int TotalMods { get; init; }

    public required int EnabledMods { get; init; }

    public required IReadOnlyList<ScopeClassification> Items { get; init; }

    public int AllCount => Items.Count(i => i.Scope == LobbyScope.All);

    public int HostCount => Items.Count(i => i.Scope == LobbyScope.Host);

    public int PersonalCount => Items.Count(i => i.Scope == LobbyScope.Personal);

    public int ReviewCount => Items.Count(i => i.Scope == LobbyScope.Review);

    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
}

/// <summary>分类取值，与规格 8.1 对齐。</summary>
public static class LobbyScope
{
    public const string All = "all";
    public const string Host = "host";
    public const string Personal = "personal";
    public const string Review = "review";
}

/// <summary>
/// F09 联机角色分类。
///
/// **这一版只做「可辩护的启发式」，不产出 <c>host</c>。**
/// 原因：判 <c>host</c> 需要确认「只在服务器执行、不附带客户端必需资产」，
/// 那要作者说明或双机实测。单凭 <c>scripts/</c> 目录无法区分服务端逻辑与客户端也读的定义文件。
///
/// 所以规则收敛成三条：
/// 1. 包内有 <c>missions/</c> 或 <c>maps/</c> → <c>all</c>（地图必须全员一致，这是硬约束）；
/// 2. 只有纯外观目录（materials / models / sound / particles / resource / scenes / expressions）
///    → <c>personal</c>（替换自己的贴图模型，不影响别人）；
/// 3. 其余一律 <c>review</c>，并在理由里指出「哪个目录引发的疑问」。
///
/// 证据等级固定 <c>heuristic</c>：路径只是线索，不是作者声明，更不是实测结论。
/// </summary>
public sealed class LobbyClassifier
{
    private static readonly HashSet<string> CosmeticOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "materials", "models", "sound", "particles", "resource", "scenes", "expressions", "gfx",
    };

    private static readonly HashSet<string> MapScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        "missions", "maps",
    };

    /// <summary>会引发「这是不是服务端逻辑」疑问的目录。</summary>
    private static readonly HashSet<string> LogicScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        "scripts", "cfg", "console",
    };

    private readonly IVpkReader _reader;
    private readonly ModScanner _scanner;
    private readonly AddonListReader _addonListReader = new();

    public LobbyClassifier(IVpkReader? reader = null)
    {
        _reader = reader ?? new Vpk.ValvePakVpkReader();
        _scanner = new ModScanner(_reader);
    }

    public LobbyClassificationReport Classify(GameInstallation installation, CancellationToken cancellationToken = default) =>
        Classify(installation, includeDisabled: false, titleByKey: null, cancellationToken);

    /// <summary>
    /// 联机角色分类。可选择包含停用项（供桌面端详情面板查看任意 MOD 的联机分类）并注入真实标题。
    /// </summary>
    public LobbyClassificationReport Classify(
        GameInstallation installation,
        bool includeDisabled,
        IReadOnlyDictionary<string, string>? titleByKey,
        CancellationToken cancellationToken = default) =>
        Classify(installation, includeDisabled, titleByKey, preDiscovered: null, preReadAddonList: null, cancellationToken);

    /// <summary>
    /// 联机角色分类扩展重载：支持复用单轮扫描已完成的目录发现与 addonlist 读取结果，避免重复文件系统枚举。
    /// </summary>
    public LobbyClassificationReport Classify(
        GameInstallation installation,
        bool includeDisabled,
        IReadOnlyDictionary<string, string>? titleByKey,
        ModDiscoveryResult? preDiscovered,
        AddonListDocument? preReadAddonList = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<string>();
        var groups = preDiscovered?.Groups ?? _scanner.Discover(installation, diagnostics);
        var addonList = preReadAddonList ?? _addonListReader.Read(installation.AddonListPath);

        var items = new List<ScopeClassification>();
        var enabled = 0;

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isEnabled = addonList.Find(group.RelativeKey)?.Enabled == true;
            if (isEnabled)
            {
                enabled++;
            }
            else if (!includeDisabled)
            {
                continue;
            }

            var title = titleByKey is not null && titleByKey.TryGetValue(group.Key, out var knownTitle) && !string.IsNullOrWhiteSpace(knownTitle)
                ? knownTitle
                : Path.GetFileNameWithoutExtension(group.Primary.Name);

            if (!group.HasIndex)
            {
                items.Add(Unknown(group, title, "缺少 _dir.vpk 索引，读不出包内容。"));
                continue;
            }

            IReadOnlyList<VpkEntryRef> entries;
            try
            {
                entries = _reader.ListEntryDetails(group.Primary.FullName, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.Add($"{title}: 读取目录失败（{ex.GetType().Name}），归入 review。");
                items.Add(Unknown(group, title, $"读取目录失败：{ex.GetType().Name}"));
                continue;
            }

            items.Add(ClassifyOne(group, title, entries));
        }

        diagnostics.Add($"启用 {enabled} 个条目；分类只基于包内资源路径，证据等级一律 heuristic。");
        diagnostics.Add("本版不产出 host：区分「仅服务端执行」需要作者说明或双机实测，单凭目录不可靠。");

        return new LobbyClassificationReport
        {
            TotalMods = groups.Count,
            EnabledMods = enabled,
            Items = items,
            Diagnostics = diagnostics,
        };
    }

    private static ScopeClassification ClassifyOne(ModGroup group, string title, IReadOnlyList<VpkEntryRef> entries)
    {
        // 按顶层目录聚合
        // 计数与采样分开：EntryCount 必须是真实条目数，不能被采样上限截断
        var buckets = new Dictionary<string, (int Count, List<string> Samples)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var path = entry.Path.Replace('\\', '/');
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            var top = slash > 0 ? path[..slash] : "(root)";
            if (!buckets.TryGetValue(top, out var bucket))
            {
                bucket = (0, new List<string>());
            }

            bucket.Count++;
            if (bucket.Samples.Count < 3)
            {
                bucket.Samples.Add(path);
            }

            buckets[top] = bucket;
        }

        var evidences = buckets
            .OrderByDescending(kv => kv.Value.Count)
            .Select(kv => new ScopeEvidence
            {
                Kind = kv.Key,
                EntryCount = kv.Value.Count,
                Samples = kv.Value.Samples.ToArray(),
            })
            .ToList();

        // maps/ 下的 .nav 等寻路/附属数据通常只服务端需要；只有真正的 .bsp 地图文件
        // 才把「全员必须安装」当成硬约束。missions/ 的战役定义仍然要求一致。
        var hasClientMap = entries.Any(e =>
        {
            var path = e.Path.Replace('\\', '/');
            return path.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)
                   && path.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase);
        });
        var hasMap = hasClientMap || buckets.ContainsKey("missions");
        var hasLogic = buckets.Keys.Any(k => LogicScopes.Contains(k));
        var nonCosmetic = buckets.Keys
            .Where(k => k != "(root)" && !CosmeticOnly.Contains(k))
            .ToList();

        // 1) 有地图 → all
        if (hasMap)
        {
            var mapDirs = buckets.Keys
                .Where(k => MapScopes.Contains(k) && (k != "maps" || hasClientMap))
                .ToList();
            return Make(group, title, LobbyScope.All, "heuristic",
                $"包内有 {string.Join(" / ", mapDirs)} —— 地图文件必须全员一致，否则进不了同一张图。",
                evidences);
        }

        // 2) 含逻辑目录 → review（不猜 host）
        if (hasLogic)
        {
            var logicDirs = buckets.Keys.Where(k => LogicScopes.Contains(k)).ToList();
            return Make(group, title, LobbyScope.Review, "heuristic",
                $"包内有 {string.Join(" / ", logicDirs)} —— 可能是服务端逻辑，也可能夹带客户端必需资产；" +
                "需要作者说明或双机实测才能定性，本版不猜 host。",
                evidences);
        }

        // 3) 纯外观 → personal
        if (nonCosmetic.Count == 0 && buckets.Any(kv => kv.Key != "(root)"))
        {
            var dirs = buckets.Keys.Where(k => k != "(root)").ToList();
            return Make(group, title, LobbyScope.Personal, "heuristic",
                $"只有外观资源（{string.Join(" / ", dirs)}）—— 替换自己的贴图/模型/音效，默认不影响别人。",
                evidences);
        }

        // 4) 其它 → review
        var detail = nonCosmetic.Count > 0
            ? $"包含非外观目录（{string.Join(" / ", nonCosmetic)}），作用范围不明；默认按不确定处理。"
            : "仅包含根目录文件（缺少可识别的资源目录），作用范围不明；默认按不确定处理。";
        return Make(group, title, LobbyScope.Review, "heuristic", detail, evidences);
    }

    private static ScopeClassification Unknown(ModGroup group, string title, string reason) => Make(
        group, title, LobbyScope.Review, "unknown", reason, Array.Empty<ScopeEvidence>());

    private static ScopeClassification Make(
        ModGroup group,
        string title,
        string scope,
        string evidence,
        string reason,
        IReadOnlyList<ScopeEvidence> evidences)
    {
        var (join, host) = ActionsFor(scope);
        return new ScopeClassification
        {
            StableKey = group.Key,
            Title = title,
            Scope = scope,
            EvidenceLevel = evidence,
            Reason = reason,
            Evidences = evidences,
            JoinAction = join,
            HostAction = host,
        };
    }

    private static (string Join, string Host) ActionsFor(string scope) => scope switch
    {
        LobbyScope.All => (
            "补齐并核对有效版本；缺件时按官方条目订阅",
            "同样检查依赖与覆盖顺序"),
        LobbyScope.Host => (
            "只展示房规说明，不必为清单一致而安装",
            "加入房主方案并检查所需依赖"),
        LobbyScope.Personal => (
            "默认保留自己的选择；必要内容被其覆盖时单独说明",
            "默认保留；可显式选择「连外观一起复刻」"),
        _ => (
            "指出引发疑问的具体文件，给「查看作者说明 / 按房主要求 / 本局暂时停用」三个选项",
            "用房主场景检查，双机验证后再保存结论"),
    };
}
