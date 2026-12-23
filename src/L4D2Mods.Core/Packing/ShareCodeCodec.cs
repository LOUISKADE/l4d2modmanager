using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace L4D2Mods.Core.Packing;

/// <summary>联机分享短码载体（可直接在 QQ/微信/Discord 复制粘贴，无需传输文件）。</summary>
public sealed record ShareCodePayload
{
    public int V { get; init; } = 1;
    public string Name { get; init; } = "我的联机方案";
    public IReadOnlyList<string> WorkshopIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string>? LoadOrder { get; init; }
    public IReadOnlyList<ModPackOverrideRule>? Overrides { get; init; }
}

/// <summary>
/// 目标 4 配套能力：紧凑型联机配置短分享码编解码器（<c>L4D2M1:&lt;Base64Url(GZip(JSON))&gt;</c>）。
/// 纯 Core 零外部依赖，自带最大解压体积保护（防恶意短码内存炸弹）。
/// </summary>
public static class ShareCodeCodec
{
    public const string Prefix = "L4D2M1:";
    public const int MaxEncodedLength = 128 * 1024;
    public const int MaxDecodedBytes = 1024 * 1024;
    public const int MaxNameLength = 120;
    public const int MaxWorkshopIdCount = 500;
    public const int MaxLoadOrderCount = 500;
    public const int MaxOverrideRuleCount = 200;
    public const int MaxPathsPerOverrideRule = 64;
    public const int MaxTotalOverridePaths = 2048;
    public const int MaxPathLength = 260;
    public const int MaxKeyLength = 128;
    public const int MaxWinnerTitleLength = 120;

    private static readonly char[] ForbiddenVpkPathChars = { '<', '>', '"', '|', '?', '*', ':' };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static bool IsValidWorkshopId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.Length <= 20
        && id.All(char.IsDigit)
        && ulong.TryParse(id, out var parsed)
        && parsed > 0;

    public static bool IsSafeRelativeVpkEntryPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > MaxPathLength)
        {
            return false;
        }

        if (rawPath.Any(c => c < 0x20 || ForbiddenVpkPathChars.Contains(c)))
        {
            return false;
        }

        var normalized = rawPath.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
        {
            return false;
        }

        var segments = normalized.Split('/');
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
            {
                return false;
            }
        }

        return true;
    }

    public static bool ValidatePayload(ShareCodePayload payload, out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);
        error = null;

        if (payload.V != 1)
        {
            error = $"不支持的分享码协议版本：{payload.V}。";
            return false;
        }

        if (payload.Name is not null && payload.Name.Trim().Length > MaxNameLength)
        {
            error = $"方案名称长度超出安全上限（最大 {MaxNameLength} 字符）。";
            return false;
        }

        if (payload.WorkshopIds is null)
        {
            error = "分享码缺少工坊 ID 列表。";
            return false;
        }

        if (payload.WorkshopIds.Count > MaxWorkshopIdCount)
        {
            error = $"工坊 MOD 数量（{payload.WorkshopIds.Count}）超出短分享码安全上限（{MaxWorkshopIdCount}）。";
            return false;
        }

        var validWorkshopKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in payload.WorkshopIds)
        {
            if (!IsValidWorkshopId(id))
            {
                error = $"分享码包含非法工坊 ID：{id}";
                return false;
            }

            validWorkshopKeys.Add($"workshop:{id}");
        }

        if (payload.LoadOrder is not null)
        {
            if (payload.LoadOrder.Count > MaxLoadOrderCount)
            {
                error = $"加载顺序条目数（{payload.LoadOrder.Count}）超出安全上限（{MaxLoadOrderCount}）。";
                return false;
            }

            foreach (var key in payload.LoadOrder)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength || key.Any(c => c < 0x20))
                {
                    error = $"加载顺序包含非法或超长条目键：{key}";
                    return false;
                }

                if (!validWorkshopKeys.Contains(key))
                {
                    error = $"加载顺序引用了不在工坊列表中的条目键：{key}";
                    return false;
                }
            }
        }

        if (payload.Overrides is not null)
        {
            if (payload.Overrides.Count > MaxOverrideRuleCount)
            {
                error = $"混搭覆盖规则数（{payload.Overrides.Count}）超出安全上限（{MaxOverrideRuleCount}）。";
                return false;
            }

            var totalPaths = 0;
            foreach (var rule in payload.Overrides)
            {
                if (rule is null)
                {
                    error = "混搭覆盖规则列表中不能包含空项。";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(rule.WinnerKey) || rule.WinnerKey.Length > MaxKeyLength || rule.WinnerKey.Any(c => c < 0x20))
                {
                    error = $"混搭覆盖规则包含非法或超长的胜出方键：{rule.WinnerKey}";
                    return false;
                }

                if (!validWorkshopKeys.Contains(rule.WinnerKey))
                {
                    error = $"混搭覆盖规则的胜出方键不在工坊列表中：{rule.WinnerKey}";
                    return false;
                }

                if (rule.WinnerTitle is not null && rule.WinnerTitle.Length > MaxWinnerTitleLength)
                {
                    error = $"混搭覆盖规则的胜出方标题超过安全上限（最大 {MaxWinnerTitleLength} 字符）。";
                    return false;
                }

                if (rule.ConflictPaths is null || rule.ConflictPaths.Count == 0)
                {
                    error = $"混搭覆盖规则（{rule.WinnerKey}）缺少有效的冲突路径。";
                    return false;
                }

                if (rule.ConflictPaths.Count > MaxPathsPerOverrideRule)
                {
                    error = $"单条混搭覆盖规则路径数（{rule.ConflictPaths.Count}）超出安全上限（{MaxPathsPerOverrideRule}）。";
                    return false;
                }

                totalPaths += rule.ConflictPaths.Count;
                if (totalPaths > MaxTotalOverridePaths)
                {
                    error = $"混搭覆盖规则总路径数超出安全上限（{MaxTotalOverridePaths}）。";
                    return false;
                }

                foreach (var path in rule.ConflictPaths)
                {
                    if (!IsSafeRelativeVpkEntryPath(path))
                    {
                        error = $"混搭覆盖规则包含不安全或超长的资源路径：{path}";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public static string Encode(ShareCodePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var trimmedName = string.IsNullOrWhiteSpace(payload.Name) ? "好友分享方案" : payload.Name.Trim();
        var rawIds = payload.WorkshopIds ?? Array.Empty<string>();
        foreach (var id in rawIds)
        {
            if (!IsValidWorkshopId(id))
            {
                throw new InvalidOperationException($"无法编码包含非法工坊 ID 的分享码：{id}");
            }
        }

        var cleanIds = rawIds.Distinct(StringComparer.Ordinal).ToList();
        var normalized = payload with
        {
            V = 1,
            Name = trimmedName,
            WorkshopIds = cleanIds,
        };

        if (!ValidatePayload(normalized, out var validationError))
        {
            throw new InvalidOperationException(validationError ?? "分享码载荷不符合安全规范。");
        }

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(normalized, JsonOptions));
        if (jsonBytes.Length > MaxDecodedBytes)
        {
            throw new InvalidOperationException($"分享码 JSON 体积（{jsonBytes.Length} 字节）超出安全上限（{MaxDecodedBytes} 字节），请改用离线包或清单文件分享。");
        }

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        }

        var b64 = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        if (b64.Length > MaxEncodedLength)
        {
            throw new InvalidOperationException($"生成的短分享码长度（{b64.Length}）超出安全上限（{MaxEncodedLength}），请改用离线包或清单文件分享。");
        }

        return Prefix + b64;
    }

    public static bool TryDecode(string? rawText, out ShareCodePayload? payload, out string? error)
    {
        payload = null;
        error = null;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            error = "分享码为空。";
            return false;
        }

        var trimmed = rawText.Trim();
        var idx = trimmed.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            error = $"无效的分享码格式（必须以 {Prefix} 开头）。";
            return false;
        }

        var body = trimmed[(idx + Prefix.Length)..].Trim();
        // 允许用户在聊天窗口复制时夹带换行或空格
        var compact = new string(body.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (compact.Length == 0 || compact.Length > MaxEncodedLength)
        {
            error = "分享码长度不合法或超出安全上限。";
            return false;
        }

        try
        {
            var b64 = compact.Replace('-', '+').Replace('_', '/');
            var pad = b64.Length % 4;
            if (pad == 2) b64 += "==";
            else if (pad == 3) b64 += "=";
            else if (pad == 1)
            {
                error = "分享码 Base64Url 长度校验失败，可能未复制完整。";
                return false;
            }

            var compressed = Convert.FromBase64String(b64);
            using var input = new MemoryStream(compressed);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = gz.Read(buf, 0, buf.Length)) > 0)
            {
                if (output.Length + read > MaxDecodedBytes)
                {
                    error = "分享码解压后超出安全上限，已拒绝解析。";
                    return false;
                }

                output.Write(buf, 0, read);
            }

            var json = Encoding.UTF8.GetString(output.ToArray());
            var parsed = JsonSerializer.Deserialize<ShareCodePayload>(json, JsonOptions);
            if (parsed is null || parsed.WorkshopIds is null)
            {
                error = "分享码内容格式错误。";
                return false;
            }

            if (!ValidatePayload(parsed, out var validationError))
            {
                error = validationError;
                return false;
            }

            var validIds = parsed.WorkshopIds.Distinct(StringComparer.Ordinal).ToList();
            payload = parsed with
            {
                Name = string.IsNullOrWhiteSpace(parsed.Name) ? "好友分享方案" : parsed.Name.Trim(),
                WorkshopIds = validIds,
            };
            return true;
        }
        catch (Exception ex)
        {
            error = $"分享码解析失败（可能复制不完整）：{ex.Message}";
            return false;
        }
    }

    public static ModPackManifest ToManifest(ShareCodePayload payload, IReadOnlyDictionary<string, string>? titleByWorkshopId = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var items = payload.WorkshopIds.Select(wid => new ModPackItem
        {
            Key = $"workshop:{wid}",
            WorkshopId = wid,
            Source = "workshop",
            Title = titleByWorkshopId is not null && titleByWorkshopId.TryGetValue(wid, out var t) && !string.IsNullOrWhiteSpace(t)
                ? t
                : $"工坊 MOD #{wid}",
            Enabled = true,
            Scope = "review",
            Evidence = "unknown",
            VersionState = "unknown",
            Members = new[]
            {
                new ModPackMember
                {
                    Name = $"{wid}.vpk",
                    Role = "vpk",
                    Sha256 = string.Empty,
                    Bytes = 0,
                },
            },
        }).ToList();

        var hasV2 = (payload.Overrides is { Count: > 0 }) || (payload.LoadOrder is { Count: > 0 });
        return new ModPackManifest
        {
            SchemaVersion = hasV2 ? 2 : 1,
            Name = payload.Name,
            Purpose = "coop",
            Items = items,
            OverrideRules = payload.Overrides,
            LoadOrder = payload.LoadOrder,
        };
    }
}
