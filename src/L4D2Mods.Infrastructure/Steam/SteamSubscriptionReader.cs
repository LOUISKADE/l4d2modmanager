using L4D2Mods.Core.Environment;
using ValveKeyValue;

namespace L4D2Mods.Infrastructure.Steam;

public sealed record SubscribedWorkshopItem
{
    public required string WorkshopId { get; init; }
    public long TimeSubscribedUnix { get; init; }
    public bool DisabledLocally { get; init; }
}

public sealed record SubscriptionSnapshot
{
    public required string? VdfPath { get; init; }
    public required bool Found { get; init; }
    public required IReadOnlyList<SubscribedWorkshopItem> Items { get; init; }
    public DateTimeOffset? LastWriteUtc { get; init; }
    public string? Problem { get; init; }
}

/// <summary>
/// 读取 Steam 本地订阅清单 <c>userdata/&lt;accountId32&gt;/ugc/550_subscriptions.vdf</c>。
/// 实机已验证：即使 L4D2 处于关闭状态，玩家在 Steam 创意工坊点订阅后，
/// Steam 会立刻更新此 VDF 文件并写入新的 publishedfileid。
/// </summary>
public sealed class SteamSubscriptionReader
{
    private const long SteamId64Base = 76561197960265728L;

    public SubscriptionSnapshot Read(string? steamRoot, AccountScope? account = null, int appId = 550)
    {
        if (string.IsNullOrWhiteSpace(steamRoot))
        {
            return Empty(null, "未检测到 Steam 根目录。");
        }

        var vdfPath = ResolveSubscriptionsVdfPath(steamRoot, account, appId);
        if (vdfPath is null || !File.Exists(vdfPath))
        {
            return Empty(vdfPath, $"未找到 {appId}_subscriptions.vdf。");
        }

        return ReadFromFile(vdfPath);
    }

    /// <summary>
    /// 严格按指定账号读取 <c>userdata/&lt;accountId32&gt;/ugc/&lt;appId&gt;_subscriptions.vdf</c>，
    /// 绝不回退到其他账号的 VDF（用于退订确认等高安全场景）。
    /// </summary>
    public SubscriptionSnapshot ReadForExactAccount(string? steamRoot, AccountScope? account, int appId = 550)
    {
        if (string.IsNullOrWhiteSpace(steamRoot))
        {
            return Empty(null, "未检测到 Steam 根目录。");
        }

        if (account is null || !account.IsKnown || !long.TryParse(account.SteamId64, out var sid64) || sid64 <= SteamId64Base)
        {
            return Empty(null, "无法确定当前 Steam 账号，拒绝读取其他账号的订阅清单。");
        }

        var accountId32 = (sid64 - SteamId64Base).ToString();
        var direct = Path.Combine(steamRoot, "userdata", accountId32, "ugc", $"{appId}_subscriptions.vdf");
        if (!File.Exists(direct))
        {
            return Empty(direct, $"当前账号 ({accountId32}) 缺少 {appId}_subscriptions.vdf。");
        }

        return ReadFromFile(direct, requireValidContainer: true);
    }

    public SubscriptionSnapshot ReadFromFile(string vdfPath) => ReadFromFile(vdfPath, false);

    private static SubscriptionSnapshot ReadFromFile(string vdfPath, bool requireValidContainer)
    {
        if (!File.Exists(vdfPath))
        {
            return Empty(vdfPath, "文件不存在。");
        }

        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(vdfPath);
            using var stream = new FileStream(vdfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            var document = kv.Deserialize(stream);
            var root = document.Root;
            var nested = root.Children.Where(c => c.Key.Equals("subscriptions", StringComparison.OrdinalIgnoreCase)).ToList();
            var isRootList = string.Equals(document.Name, "subscriptions", StringComparison.OrdinalIgnoreCase);
            if (requireValidContainer && (isRootList ? nested.Count != 0 : nested.Count != 1))
                return Empty(vdfPath, "订阅节点缺失或重复，无法确认退订。");
            var container = nested.Count > 0 ? nested[0].Value : root;
            if (requireValidContainer && container.ValueType != KVValueType.Collection)
                return Empty(vdfPath, "订阅节点类型无效，无法确认退订。");

            var items = new List<SubscribedWorkshopItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var child in container.Children)
            {
                var node = child.Value;
                if (node is null) continue;

                var id = node.Children
                    .FirstOrDefault(c => c.Key.Equals("publishedfileid", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString()?.Trim();

                if (requireValidContainer && (string.IsNullOrWhiteSpace(id) || !id.All(char.IsAsciiDigit)
                    || !ulong.TryParse(id, out var numericId) || numericId == 0 || id != numericId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    return Empty(vdfPath, "订阅记录缺少有效工坊 ID，无法确认退订。");
                if (string.IsNullOrWhiteSpace(id) || !id.All(char.IsDigit) || !seen.Add(id))
                {
                    continue;
                }

                var tsStr = node.Children
                    .FirstOrDefault(c => c.Key.Equals("time_subscribed", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString();
                long.TryParse(tsStr, out var ts);

                var disabled = node.Children
                    .FirstOrDefault(c => c.Key.Equals("disabled_locally", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString() == "1";

                items.Add(new SubscribedWorkshopItem
                {
                    WorkshopId = id,
                    TimeSubscribedUnix = ts,
                    DisabledLocally = disabled,
                });
            }

            return new SubscriptionSnapshot
            {
                VdfPath = vdfPath,
                Found = true,
                Items = items,
                LastWriteUtc = new DateTimeOffset(lastWrite, TimeSpan.Zero),
            };
        }
        catch (Exception ex)
        {
            return Empty(vdfPath, $"解析订阅清单失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public static string? ResolveSubscriptionsVdfPath(string steamRoot, AccountScope? account, int appId = 550)
    {
        var userdataDir = Path.Combine(steamRoot, "userdata");
        if (!Directory.Exists(userdataDir))
        {
            return null;
        }

        // 1) 优先用已推断出的 SteamID64 转 32 位 AccountID
        if (account?.IsKnown == true && long.TryParse(account.SteamId64, out var sid64) && sid64 > SteamId64Base)
        {
            var accountId32 = (sid64 - SteamId64Base).ToString();
            var direct = Path.Combine(userdataDir, accountId32, "ugc", $"{appId}_subscriptions.vdf");
            if (File.Exists(direct))
            {
                return direct;
            }
        }

        // 2) 兜底：在 userdata 下找最近更新的 550_subscriptions.vdf
        try
        {
            return Directory.EnumerateDirectories(userdataDir)
                .Select(d => Path.Combine(d, "ugc", $"{appId}_subscriptions.vdf"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static SubscriptionSnapshot Empty(string? path, string problem) => new()
    {
        VdfPath = path,
        Found = false,
        Items = Array.Empty<SubscribedWorkshopItem>(),
        Problem = problem,
    };
}
