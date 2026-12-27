using System.Globalization;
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
/// 本地文件可能晚于云端回调写入，缺失、歧义或读取失败时不能作为清理依据。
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

        if (account?.IsKnown == true) return ReadForExactAccount(steamRoot, account, appId);
        var vdfPath = ResolveSubscriptionsVdfPath(steamRoot, account, appId);
        if (vdfPath is null || !File.Exists(vdfPath))
        {
            return Empty(vdfPath, $"找不到可唯一归属的 {appId}_subscriptions.vdf，请登录对应账号再试。");
        }

        return ReadFromFile(vdfPath, requireValidContainer: true, expectedAppId: appId);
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

        var accountId32 = (sid64 - SteamId64Base).ToString(CultureInfo.InvariantCulture);
        var direct = Path.Combine(steamRoot, "userdata", accountId32, "ugc", $"{appId}_subscriptions.vdf");
        if (!File.Exists(direct))
        {
            return Empty(direct, $"当前账号 ({accountId32}) 缺少 {appId}_subscriptions.vdf。");
        }

        return ReadFromFile(direct, requireValidContainer: true, expectedAppId: appId);
    }

    public SubscriptionSnapshot ReadFromFile(string vdfPath) => ReadFromFile(vdfPath, false);

    private static SubscriptionSnapshot ReadFromFile(string vdfPath, bool requireValidContainer, int expectedAppId = 550)
    {
        if (!File.Exists(vdfPath))
        {
            return Empty(vdfPath, "文件不存在。");
        }

        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(vdfPath);
            using var stream = new FileStream(vdfPath, FileMode.Open, FileAccess.Read,
                requireValidContainer ? FileShare.Read : FileShare.ReadWrite);
            var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            var document = kv.Deserialize(stream);
            var root = document.Root;
            var nested = root.Children.Where(c => c.Key.Equals("subscriptions", StringComparison.OrdinalIgnoreCase)).ToList();
            var isRootList = string.Equals(document.Name, "subscriptions", StringComparison.OrdinalIgnoreCase);
            // Steam's app-specific file is often a flat "subscribedfiles" root with
            // sibling metadata. Older exports use a "subscriptions" list instead.
            var flat = string.Equals(document.Name, "subscribedfiles", StringComparison.OrdinalIgnoreCase);
            var apps = root.Children.Where(c => c.Key.Equals("appid", StringComparison.OrdinalIgnoreCase)).ToArray();
            if ((flat || apps.Length > 0) && (apps.Length != 1 ||
                apps[0].Value?.ToString(CultureInfo.InvariantCulture) != expectedAppId.ToString(CultureInfo.InvariantCulture)))
                return Empty(vdfPath, "订阅记录缺少有效的游戏编号或与当前游戏不符。");
            if (requireValidContainer && (flat || isRootList ? nested.Count != 0 : nested.Count != 1))
                return Empty(vdfPath, "订阅节点缺失或重复，无法确认退订。");
            var container = nested.Count > 0 ? nested[0].Value : root;
            if (requireValidContainer && container.ValueType != KVValueType.Collection)
                return Empty(vdfPath, "订阅节点类型无效，无法确认退订。");

            var items = new List<SubscribedWorkshopItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            var fieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in container.Children)
            {
                var node = child.Value;
                if (requireValidContainer && (!fieldNames.Add(child.Key) || node is null))
                    return Empty(vdfPath, "订阅记录字段缺失或重复，无法确认退订。");
                if (node is null) continue;
                if (flat && (child.Key.Equals("appid", StringComparison.OrdinalIgnoreCase) ||
                             child.Key.Equals("time_last_updated", StringComparison.OrdinalIgnoreCase)))
                {
                    if (requireValidContainer && !ulong.TryParse(node.ToString(CultureInfo.InvariantCulture), out _))
                        return Empty(vdfPath, "订阅记录元数据无效。");
                    continue;
                }
                if (requireValidContainer && flat &&
                    (child.Key.Length == 0 || !child.Key.All(char.IsAsciiDigit)))
                    return Empty(vdfPath, "订阅记录带有未识别的字段，无法确认退订。");

                if (requireValidContainer && (node.ValueType != KVValueType.Collection ||
                    node.Children.Count(c => c.Key.Equals("publishedfileid", StringComparison.OrdinalIgnoreCase)) != 1))
                    return Empty(vdfPath, "订阅条目缺少工坊 ID 或含重复字段，无法确认退订。");
                var id = node.Children
                    .FirstOrDefault(c => c.Key.Equals("publishedfileid", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString(CultureInfo.InvariantCulture)?.Trim();

                if (requireValidContainer && (string.IsNullOrWhiteSpace(id) || !id.All(char.IsAsciiDigit)
                    || !ulong.TryParse(id, out var numericId) || numericId == 0 || id != numericId.ToString(CultureInfo.InvariantCulture)))
                    return Empty(vdfPath, "订阅记录缺少有效工坊 ID，无法确认退订。");
                if (requireValidContainer && id is not null && seen.Contains(id))
                    return Empty(vdfPath, "订阅条目重复，无法确认退订。");
                if (string.IsNullOrWhiteSpace(id) || !id.All(char.IsAsciiDigit) || !seen.Add(id))
                {
                    continue;
                }

                var tsStr = node.Children
                    .FirstOrDefault(c => c.Key.Equals("time_subscribed", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString(CultureInfo.InvariantCulture);
                if (!long.TryParse(tsStr, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var ts))
                    ts = 0;

                var disabled = node.Children
                    .FirstOrDefault(c => c.Key.Equals("disabled_locally", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString(CultureInfo.InvariantCulture) == "1";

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
            var accountId32 = (sid64 - SteamId64Base).ToString(CultureInfo.InvariantCulture);
            var direct = Path.Combine(userdataDir, accountId32, "ugc", $"{appId}_subscriptions.vdf");
            return File.Exists(direct) ? direct : null;
        }
        if (!string.IsNullOrWhiteSpace(account?.SteamId64)) return null;

        // Only an unambiguous, single local listing can be used for a read-only preview.
        try
        {
            var files = Directory.EnumerateDirectories(userdataDir)
                .Where(d => Path.GetFileName(d).All(char.IsAsciiDigit))
                .Select(d => Path.Combine(d, "ugc", $"{appId}_subscriptions.vdf"))
                .Where(File.Exists).Take(2).ToList();
            return files.Count == 1 ? files[0] : null;
        }
        catch
        {
            return null;
        }
    }

    // Workshop VPKs live in a shared game folder even when subscriptions are per account.
    internal static void VerifyNoOtherSubscriber(string steamRoot, string currentVdf, string workshopId)
    {
        foreach (var folder in Directory.EnumerateDirectories(Path.Combine(steamRoot, "userdata")))
        {
            if (!Path.GetFileName(folder).All(char.IsAsciiDigit)) continue;
            var path = Path.Combine(folder, "ugc", "550_subscriptions.vdf");
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(currentVdf), StringComparison.OrdinalIgnoreCase))
                continue;
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            var other = ReadFromFile(path, requireValidContainer: true);
            if (!other.Found || other.Problem is not null)
                throw new IOException("其他本机账号的订阅记录无法确认，保留共用的游戏文件。");
            if (other.Items.Any(item => item.WorkshopId == workshopId))
                throw new IOException("其他本机账号仍订阅此项，保留共用的文件和启停配置。");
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
