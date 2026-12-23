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

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string Encode(ShareCodePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var cleanIds = payload.WorkshopIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.All(char.IsDigit))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var normalized = payload with
        {
            V = 1,
            Name = string.IsNullOrWhiteSpace(payload.Name) ? "好友分享方案" : payload.Name.Trim(),
            WorkshopIds = cleanIds,
        };

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(normalized, JsonOptions));
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        }

        var b64 = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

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

            var validIds = parsed.WorkshopIds
                .Where(id => !string.IsNullOrWhiteSpace(id) && id.All(char.IsDigit))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            payload = parsed with { WorkshopIds = validIds };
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
