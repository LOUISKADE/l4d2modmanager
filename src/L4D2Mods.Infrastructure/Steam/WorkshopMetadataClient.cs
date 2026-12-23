using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace L4D2Mods.Infrastructure.Steam;

public sealed record WorkshopItemMetadata
{
    public required string WorkshopId { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public long TimeUpdatedUnix { get; init; }
    public long FileSize { get; init; }
    public string? FileUrl { get; init; }
    public string? PreviewUrl { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public DateTimeOffset FetchedUtc { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public DateTimeOffset? TimeUpdatedUtc =>
        TimeUpdatedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(TimeUpdatedUnix) : null;
}

public sealed record WorkshopSyncResult
{
    public required int Requested { get; init; }
    public required int UpdatedCount { get; init; }
    public required bool NetworkSucceeded { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyDictionary<string, WorkshopItemMetadata> Items { get; init; }
}

public sealed record WorkshopCollectionResult
{
    public required bool Success { get; init; }
    public string? CollectionId { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<string> ChildWorkshopIds { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, WorkshopItemMetadata> ItemMetadata { get; init; } =
        new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
    public string? Error { get; init; }
}

/// <summary>
/// 调用 Valve 公开的 ISteamRemoteStorage/GetPublishedFileDetails/v1/ 与 GetCollectionDetails/v1/ 接口
/// 批量拉取已知工坊条目与工坊合集的真实标题、简介、标签与远端更新时间（无需发布商 API Key，无需登录）。
/// 离线或 Steam 不可达时自动降级返回本地缓存。
/// </summary>
public sealed class WorkshopMetadataClient
{
    private const string Endpoint = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";
    private const string CollectionEndpoint = "https://api.steampowered.com/ISteamRemoteStorage/GetCollectionDetails/v1/";
    private const int BatchSize = 80;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    private readonly string _cachePath;

    public WorkshopMetadataClient(string? cachePath = null)
    {
        _cachePath = cachePath ?? DefaultCachePath;
    }

    public static string DefaultCachePath =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("workshop_meta.json");

    public Dictionary<string, WorkshopItemMetadata> LoadCache()
    {
        var result = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
        if (!File.Exists(_cachePath))
        {
            return result;
        }

        try
        {
            var json = File.ReadAllText(_cachePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<WorkshopItemMetadata>>(json, JsonOptions);
            if (list is not null)
            {
                foreach (var item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item.WorkshopId))
                    {
                        result[item.WorkshopId] = item;
                    }
                }
            }
        }
        catch
        {
            // 缓存损坏时忽略并重新拉取
        }

        return result;
    }

    public async Task<WorkshopSyncResult> FetchAndCacheAsync(
        IEnumerable<string> workshopIds,
        CancellationToken cancellationToken = default)
    {
        var ids = workshopIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.All(char.IsDigit))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var cache = LoadCache();
        if (ids.Count == 0)
        {
            return new WorkshopSyncResult
            {
                Requested = 0,
                UpdatedCount = 0,
                NetworkSucceeded = true,
                Items = cache,
            };
        }

        var updated = 0;
        var networkOk = true;
        string? lastError = null;

        for (var i = 0; i < ids.Count; i += BatchSize)
        {
            var batch = ids.Skip(i).Take(BatchSize).ToList();
            try
            {
                var fields = new List<KeyValuePair<string, string>>(batch.Count + 1)
                {
                    new("itemcount", batch.Count.ToString()),
                };

                for (var j = 0; j < batch.Count; j++)
                {
                    fields.Add(new($"publishedfileids[{j}]", batch[j]));
                }

                using var content = new FormUrlEncodedContent(fields);
                using var response = await SharedHttp.PostAsync(Endpoint, content, cancellationToken);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

                if (doc.RootElement.TryGetProperty("response", out var resp)
                    && resp.TryGetProperty("publishedfiledetails", out var details)
                    && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in details.EnumerateArray())
                    {
                        var wid = el.TryGetProperty("publishedfileid", out var idProp) ? idProp.GetString() : null;
                        if (string.IsNullOrWhiteSpace(wid)) continue;

                        var resultCode = el.TryGetProperty("result", out var resProp) && resProp.TryGetInt32(out var rc) ? rc : 0;
                        if (resultCode != 1) continue; // 1 = OK（已删除/私密条目不覆盖）

                        var title = el.TryGetProperty("title", out var tProp) ? tProp.GetString()?.Trim() : null;
                        var desc = el.TryGetProperty("description", out var dProp) ? dProp.GetString()?.Trim() : null;
                        if (desc is not null && desc.Length > 260)
                        {
                            desc = desc[..260].TrimEnd() + "…";
                        }

                        var timeUpdated = el.TryGetProperty("time_updated", out var uProp) && uProp.TryGetInt64(out var tu) ? tu : 0;
                        var fileSize = 0L;
                        if (el.TryGetProperty("file_size", out var fsProp))
                        {
                            if (fsProp.ValueKind == JsonValueKind.String)
                            {
                                long.TryParse(fsProp.GetString(), out fileSize);
                            }
                            else if (fsProp.ValueKind == JsonValueKind.Number)
                            {
                                fsProp.TryGetInt64(out fileSize);
                            }
                        }

                        var fileUrl = el.TryGetProperty("file_url", out var fuProp) ? fuProp.GetString()?.Trim() : null;
                        var previewUrl = el.TryGetProperty("preview_url", out var puProp) ? puProp.GetString()?.Trim() : null;

                        var tags = new List<string>();
                        if (el.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tagEl in tagsProp.EnumerateArray())
                            {
                                var tag = tagEl.TryGetProperty("tag", out var tv) ? tv.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(tag))
                                {
                                    tags.Add(tag);
                                }
                            }
                        }

                        cache[wid] = new WorkshopItemMetadata
                        {
                            WorkshopId = wid,
                            Title = string.IsNullOrWhiteSpace(title) ? null : title,
                            Description = string.IsNullOrWhiteSpace(desc) ? null : desc,
                            TimeUpdatedUnix = timeUpdated,
                            FileSize = fileSize,
                            FileUrl = string.IsNullOrWhiteSpace(fileUrl) ? null : fileUrl,
                            PreviewUrl = string.IsNullOrWhiteSpace(previewUrl) ? null : previewUrl,
                            Tags = tags,
                            FetchedUtc = DateTimeOffset.UtcNow,
                        };
                        updated++;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                networkOk = false;
                lastError = "连接 Steam 创意工坊 API 超时（25 秒），本地列表不受影响，稍后可重试。";
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                networkOk = false;
                lastError = $"{ex.GetType().Name}: {ex.Message}";
                break;
            }
        }

        if (updated > 0)
        {
            SaveCache(cache);
        }

        return new WorkshopSyncResult
        {
            Requested = ids.Count,
            UpdatedCount = updated,
            NetworkSucceeded = networkOk,
            Error = lastError,
            Items = cache,
        };
    }

    /// <summary>从 Steam 创意工坊合集链接或纯数字 ID 中提取合集 ID。</summary>
    public static string? TryExtractCollectionId(string? urlOrId)
    {
        if (string.IsNullOrWhiteSpace(urlOrId)) return null;
        var trimmed = urlOrId.Trim();
        if (trimmed.All(char.IsDigit))
        {
            return trimmed;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            trimmed,
            @"[?&]id=(\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>解析 Steam 创意工坊合集（支持 URL 或数字 ID），返回合集内全部工坊条目 ID 及元数据。</summary>
    public async Task<WorkshopCollectionResult> FetchCollectionAsync(
        string urlOrCollectionId,
        HttpClient? httpOverride = null,
        CancellationToken cancellationToken = default)
    {
        var collectionId = TryExtractCollectionId(urlOrCollectionId);
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return new WorkshopCollectionResult
            {
                Success = false,
                Error = "无法识别合集 ID，请粘贴 Steam 创意工坊合集链接（含 ?id=数字）或纯数字 ID。",
            };
        }

        var http = httpOverride ?? SharedHttp;
        try
        {
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("collectioncount", "1"),
                new KeyValuePair<string, string>("publishedfileids[0]", collectionId),
            });
            using var response = await http.PostAsync(CollectionEndpoint, content, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var childIds = new List<string>();
            if (doc.RootElement.TryGetProperty("response", out var resp)
                && resp.TryGetProperty("collectiondetails", out var colls)
                && colls.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in colls.EnumerateArray())
                {
                    var rc = el.TryGetProperty("result", out var rp) && rp.TryGetInt32(out var code) ? code : 0;
                    if (rc != 1)
                    {
                        return new WorkshopCollectionResult
                        {
                            Success = false,
                            CollectionId = collectionId,
                            Error = $"Steam 未找到公开合集 #{collectionId}（可能不是合集、已删除或设为私密）。",
                        };
                    }

                    if (el.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var child in children.EnumerateArray())
                        {
                            var cid = child.TryGetProperty("publishedfileid", out var idProp) ? idProp.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(cid) && cid.All(char.IsDigit))
                            {
                                childIds.Add(cid);
                            }
                        }
                    }
                }
            }

            childIds = childIds.Distinct(StringComparer.Ordinal).ToList();
            if (childIds.Count == 0)
            {
                return new WorkshopCollectionResult
                {
                    Success = false,
                    CollectionId = collectionId,
                    Error = $"合集 #{collectionId} 内没有任何可导入的工坊条目。",
                };
            }

            // 同时拉取合集自身标题与全部子条目详情（测试注入自定义 HttpClient 时跳过外网二次拉取）
            IReadOnlyDictionary<string, WorkshopItemMetadata> metaMap = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
            string? title = $"Steam 合集 #{collectionId}";
            if (httpOverride is null)
            {
                var sync = await FetchAndCacheAsync(childIds.Prepend(collectionId), cancellationToken);
                metaMap = sync.Items;
                if (sync.Items.TryGetValue(collectionId, out var colMeta) && !string.IsNullOrWhiteSpace(colMeta.Title))
                {
                    title = colMeta.Title;
                }
            }

            return new WorkshopCollectionResult
            {
                Success = true,
                CollectionId = collectionId,
                Title = title,
                ChildWorkshopIds = childIds,
                ItemMetadata = metaMap,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WorkshopCollectionResult
            {
                Success = false,
                CollectionId = collectionId,
                Error = "请求 Steam 合集接口超时，请检查网络或代理设置后重试。",
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WorkshopCollectionResult
            {
                Success = false,
                CollectionId = collectionId,
                Error = $"解析合集失败：{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    private void SaveCache(Dictionary<string, WorkshopItemMetadata> cache)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_cachePath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(cache.Values.ToList(), JsonOptions);
            var temp = _cachePath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, _cachePath, overwrite: true);
        }
        catch
        {
            // 缓存落盘失败不影响内存结果
        }
    }
}
