using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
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

    /// <summary>
    /// Steam API 明确返回 result != 1（已下架/私密/不存在），用于冷却期内跳过自动后台重复查询。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUnavailable { get; init; }

    [JsonIgnore]
    public DateTimeOffset? TimeUpdatedUtc =>
        TimeUpdatedUnix is > 0 and <= 253402300799L ? DateTimeOffset.FromUnixTimeSeconds(TimeUpdatedUnix) : null;

    [JsonIgnore]
    public bool IsInUnavailableCooldown =>
        IsUnavailable && (DateTimeOffset.UtcNow - FetchedUtc) < WorkshopMetadataClient.UnavailableCooldown;
}

public sealed record WorkshopSyncResult
{
    public required int Requested { get; init; }
    public required int UpdatedCount { get; init; }
    public required bool NetworkSucceeded { get; init; }
    public string? Error { get; init; }
    public string? UsedEndpointHost { get; init; }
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
    public string? UsedEndpointHost { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 调用 Valve 公开的 ISteamRemoteStorage/GetPublishedFileDetails/v1/ 与 GetCollectionDetails/v1/ 接口
/// 批量拉取已知工坊条目与工坊合集的真实标题、简介、标签与远端更新时间（无需发布商 API Key，无需登录）。
/// 内置官方双 HTTPS 节点自动容灾（api.steampowered.com + api.steamchina.com）、会话优选记忆、
/// 连接池生命周期刷新、瞬断重试与已下架项 24 小时负缓存；离线时自动降级返回本地缓存。
/// </summary>
public sealed class WorkshopMetadataClient
{
    public static readonly IReadOnlyList<string> DefaultApiBaseUrls = new[]
    {
        "https://api.steampowered.com",
        "https://api.steamchina.com",
    };

    private const string PublishedFileDetailsPath = "/ISteamRemoteStorage/GetPublishedFileDetails/v1/";
    private const string CollectionDetailsPath = "/ISteamRemoteStorage/GetCollectionDetails/v1/";
    internal const int DefaultBatchSize = 40;
    public static readonly TimeSpan UnavailableCooldown = TimeSpan.FromHours(24);

    private static readonly TimeSpan DefaultPerAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(400);
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();
    private static volatile string? s_sharedPreferredBaseUrl;

    private readonly string _cachePath;
    private readonly HttpClient _http;
    private readonly IReadOnlyList<string> _baseUrls;
    private readonly bool _usesDefaultEndpoints;
    private readonly TimeSpan _perAttemptTimeout;
    private readonly TimeSpan _retryDelay;
    private readonly int _batchSize;
    private volatile string? _instancePreferredBaseUrl;

    public WorkshopMetadataClient(string? cachePath = null)
        : this(cachePath, httpClient: null, baseUrls: null, perAttemptTimeout: null, retryDelay: null, batchSize: null)
    {
    }

    internal WorkshopMetadataClient(
        string? cachePath,
        HttpClient? httpClient,
        IReadOnlyList<string>? baseUrls = null,
        TimeSpan? perAttemptTimeout = null,
        TimeSpan? retryDelay = null,
        int? batchSize = null)
    {
        _cachePath = cachePath ?? DefaultCachePath;
        _http = httpClient ?? SharedHttp;
        _usesDefaultEndpoints = baseUrls is null || baseUrls.Count == 0;
        _baseUrls = _usesDefaultEndpoints
            ? DefaultApiBaseUrls
            : baseUrls!.Select(u => u.TrimEnd('/')).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (_baseUrls.Count == 0)
        {
            _baseUrls = DefaultApiBaseUrls;
            _usesDefaultEndpoints = true;
        }

        _perAttemptTimeout = perAttemptTimeout is { TotalMilliseconds: > 0 } ? perAttemptTimeout.Value : DefaultPerAttemptTimeout;
        _retryDelay = retryDelay is { TotalMilliseconds: >= 0 } ? retryDelay.Value : DefaultRetryDelay;
        _batchSize = batchSize is > 0 ? batchSize.Value : DefaultBatchSize;
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            // 定期回收长连接，避免用户中途开启/关闭系统代理或加速器后继续复用旧失效连接
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            // 境外节点被阻断时在建连期快速失败，迅速切换至蒸汽平台官方 HTTPS 节点
            ConnectTimeout = TimeSpan.FromSeconds(6),
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = true,
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("L4D2ModManager/3.2");
        return client;
    }

    public static string DefaultCachePath =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("workshop_meta.json");

    private static long ReadNonNegativeInteger(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var property) || property.ValueKind == JsonValueKind.Null) return 0;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number))
            return Math.Max(0, number);
        if (property.ValueKind == JsonValueKind.String &&
            long.TryParse(property.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return number;
        throw new JsonException($"工坊字段 {key} 不是有效的整数。");
    }

    private static void ValidateResponseHeader(JsonElement response, int actualCount)
    {
        // Older responses omit these fields. An explicit failure or inconsistent count
        // cannot be overridden by an otherwise valid-looking array of records.
        if (response.TryGetProperty("result", out _) && ReadNonNegativeInteger(response, "result") != 1)
            throw new JsonException("工坊返回的整体请求状态不是成功。");
        if (response.TryGetProperty("resultcount", out _) && ReadNonNegativeInteger(response, "resultcount") != actualCount)
            throw new JsonException("工坊返回的条目总数与实际列表不一致。");
    }

    public Dictionary<string, WorkshopItemMetadata> LoadCache() => ReadCache(forMerge: false);

    private Dictionary<string, WorkshopItemMetadata> ReadCache(bool forMerge)
    {
        var result = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
        try
        {
            // Readers see the complete old or new file and do not block an atomic replacement.
            using var file = new FileStream(_cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var list = JsonSerializer.Deserialize<List<WorkshopItemMetadata>>(file, JsonOptions);
            if (list is not null)
            {
                foreach (var item in list)
                {
                    if (item is not null && !string.IsNullOrWhiteSpace(item.WorkshopId) && item.WorkshopId.All(char.IsAsciiDigit))
                    {
                        result[item.WorkshopId] = item.Tags is null ? item with { Tags = [] } : item;
                    }
                }
            }
        }
        catch (Exception ex) when (!forMerge || ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // An unreadable file is not an empty cache. During a merge let I/O failures
            // propagate so a writer will not replace records it could not read.
        }

        return result;
    }

    public async Task<WorkshopSyncResult> FetchAndCacheAsync(
        IEnumerable<string> workshopIds,
        CancellationToken cancellationToken = default)
    {
        var ids = workshopIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.All(char.IsAsciiDigit))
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

        var changes = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
        var succeededBatches = 0;
        var failedBatches = 0;
        var consecutiveFailedBatches = 0;
        string? lastError = null;
        string? lastUsedHost = null;

        for (var i = 0; i < ids.Count; i += _batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = ids.Skip(i).Take(_batchSize).ToList();

            var fields = new List<KeyValuePair<string, string>>(batch.Count + 1)
            {
                new("itemcount", batch.Count.ToString(CultureInfo.InvariantCulture)),
            };

            for (var j = 0; j < batch.Count; j++)
            {
                fields.Add(new($"publishedfileids[{j}]", batch[j]));
            }

            var postResult = await PostFormWithFailoverAsync(
                PublishedFileDetailsPath,
                fields,
                httpOverride: null,
                cancellationToken);

            if (!postResult.Success || postResult.Payload is null)
            {
                failedBatches++;
                consecutiveFailedBatches++;
                lastError = postResult.Error;

                // 若首批即全节点失败（离线或彻底无网），或连续两批全失败，立即快速中止避免用户干等
                if (succeededBatches == 0 || consecutiveFailedBatches >= 2)
                {
                    break;
                }

                continue;
            }

            lastUsedHost = postResult.UsedHost;

            try
            {
                using var doc = JsonDocument.Parse(postResult.Payload, ResponseOptions);
                if (doc.RootElement.TryGetProperty("response", out var resp)
                    && resp.TryGetProperty("publishedfiledetails", out var details)
                    && details.ValueKind == JsonValueKind.Array)
                {
                    ValidateResponseHeader(resp, details.GetArrayLength());
                    // Publish cache changes only after the complete response has been validated.
                    var pending = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
                    var received = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var el in details.EnumerateArray())
                    {
                        var wid = el.TryGetProperty("publishedfileid", out var idProp) ? idProp.GetString() : null;
                        if (string.IsNullOrWhiteSpace(wid) || !batch.Contains(wid))
                            throw new JsonException("工坊返回了未请求或无编号的条目。");
                        if (!received.Add(wid)) throw new JsonException("工坊返回了重复的条目。");

                        var resultCode = ReadNonNegativeInteger(el, "result");
                        if (resultCode is <= 0 or > int.MaxValue) throw new JsonException("缺少有效的工坊返回状态。");
                        var title = el.TryGetProperty("title", out var tProp) ? tProp.GetString()?.Trim() : null;
                        var desc = el.TryGetProperty("description", out var dProp) ? dProp.GetString()?.Trim() : null;
                        if (desc is not null && desc.Length > 260)
                        {
                            desc = desc[..260].TrimEnd() + "…";
                        }

                        var timeUpdated = ReadNonNegativeInteger(el, "time_updated");
                        var fileSize = ReadNonNegativeInteger(el, "file_size");

                        var fileUrl = el.TryGetProperty("file_url", out var fuProp) ? fuProp.GetString()?.Trim() : null;
                        var previewUrl = el.TryGetProperty("preview_url", out var puProp) ? puProp.GetString()?.Trim() : null;

                        var tags = new List<string>();
                        if (el.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind != JsonValueKind.Null)
                        {
                            if (tagsProp.ValueKind != JsonValueKind.Array) throw new JsonException("工坊标签格式错误。");
                            foreach (var tagEl in tagsProp.EnumerateArray())
                            {
                                var tag = tagEl.TryGetProperty("tag", out var tv) ? tv.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(tag))
                                {
                                    tags.Add(tag);
                                }
                            }
                        }

                        // Every record must pass validation before cache policy can skip it.
                        cache.TryGetValue(wid, out var prior);
                        if (resultCode != 1)
                        {
                            // Preserve known names. Unavailable unnamed items get a 24-hour cooldown.
                            if (string.IsNullOrWhiteSpace(prior?.Title))
                                pending[wid] = new WorkshopItemMetadata { WorkshopId = wid, IsUnavailable = true };
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(title) && prior is not null) continue;
                        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(desc) && timeUpdated == 0
                            && fileSize == 0 && string.IsNullOrWhiteSpace(fileUrl) && string.IsNullOrWhiteSpace(previewUrl) && tags.Count == 0)
                            continue;
                        pending[wid] = new WorkshopItemMetadata
                        {
                            WorkshopId = wid,
                            Title = string.IsNullOrWhiteSpace(title) ? null : title,
                            Description = string.IsNullOrWhiteSpace(desc) ? prior?.Description : desc,
                            TimeUpdatedUnix = timeUpdated,
                            FileSize = fileSize,
                            FileUrl = string.IsNullOrWhiteSpace(fileUrl) ? null : fileUrl,
                            PreviewUrl = string.IsNullOrWhiteSpace(previewUrl) ? null : previewUrl,
                            Tags = tags,
                            IsUnavailable = false,
                            FetchedUtc = DateTimeOffset.UtcNow,
                        };
                    }

                    if (received.Count != batch.Count)
                        throw new JsonException($"返回条目不完整（{received.Count}/{batch.Count}）。");
                    foreach (var (id, item) in pending) changes[id] = item;
                }
                else throw new JsonException("找不到工坊详情列表。");
                succeededBatches++;
                consecutiveFailedBatches = 0;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                failedBatches++;
                consecutiveFailedBatches++;
                lastError = $"Steam 工坊返回了无法解析的响应格式：{ex.Message}";
                if (succeededBatches == 0 || consecutiveFailedBatches >= 2)
                {
                    break;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var updated = 0;
        if (changes.Count != 0)
            (cache, updated) = await Task.Run(
                () => MergeCache(cache, changes, cancellationToken), cancellationToken);
        else
            cache = LoadCache(); // Failed and blank-only responses can both overlap a successful writer.

        var networkOk = failedBatches == 0;
        var finalError = networkOk
            ? null
            : succeededBatches > 0
                ? $"部分批次同步失败（成功 {succeededBatches} 批，失败 {failedBatches} 批，已保存已获取部分）：{lastError}"
                : lastError;

        return new WorkshopSyncResult
        {
            Requested = ids.Count,
            UpdatedCount = updated,
            NetworkSucceeded = networkOk,
            Error = finalError,
            UsedEndpointHost = lastUsedHost,
            Items = cache,
        };
    }

    /// <summary>从 Steam 创意工坊合集链接或纯数字 ID 中提取合集 ID。</summary>
    public static string? TryExtractCollectionId(string? urlOrId)
    {
        if (string.IsNullOrWhiteSpace(urlOrId)) return null;
        var trimmed = urlOrId.Trim();
        if (trimmed.All(char.IsAsciiDigit))
        {
            return trimmed;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            trimmed,
            @"[?&]id=([0-9]+)(?=[&#]|\z)",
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

        var fields = new[]
        {
            new KeyValuePair<string, string>("collectioncount", "1"),
            new KeyValuePair<string, string>("publishedfileids[0]", collectionId),
        };

        var postResult = await PostFormWithFailoverAsync(
            CollectionDetailsPath,
            fields,
            httpOverride,
            cancellationToken);

        if (!postResult.Success || postResult.Payload is null)
        {
            return new WorkshopCollectionResult
            {
                Success = false,
                CollectionId = collectionId,
                Error = postResult.Error ?? "请求 Steam 合集接口失败，请检查网络或代理设置后重试。",
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(postResult.Payload, ResponseOptions);

            var childIds = new List<string>();
            if (!doc.RootElement.TryGetProperty("response", out var resp)
                || !resp.TryGetProperty("collectiondetails", out var colls)
                || colls.ValueKind != JsonValueKind.Array || colls.GetArrayLength() != 1)
                throw new JsonException("工坊没有返回唯一的合集记录。");

            ValidateResponseHeader(resp, colls.GetArrayLength());
            var el = colls[0];
            if (!el.TryGetProperty("publishedfileid", out var owner) ||
                !string.Equals(owner.GetString(), collectionId, StringComparison.Ordinal))
                throw new JsonException("工坊返回的合集编号不明确或与请求不一致。");
            if (ReadNonNegativeInteger(el, "result") != 1)
            {
                return new WorkshopCollectionResult
                {
                    Success = false,
                    CollectionId = collectionId,
                    UsedEndpointHost = postResult.UsedHost,
                    Error = $"Steam 未找到公开合集 #{collectionId}（可能不是合集、已删除或设为私密）。",
                };
            }
            if (el.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray())
                {
                    var cid = child.TryGetProperty("publishedfileid", out var idProp) ? idProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(cid) && cid.All(char.IsAsciiDigit)) childIds.Add(cid);
                }
            }

            childIds = childIds.Distinct(StringComparer.Ordinal).ToList();
            if (childIds.Count == 0)
            {
                return new WorkshopCollectionResult
                {
                    Success = false,
                    CollectionId = collectionId,
                    UsedEndpointHost = postResult.UsedHost,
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
                UsedEndpointHost = postResult.UsedHost,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new WorkshopCollectionResult
            {
                Success = false,
                CollectionId = collectionId,
                UsedEndpointHost = postResult.UsedHost,
                Error = $"解析合集响应失败：{ex.Message}",
            };
        }
    }

    private readonly record struct PostOutcome(bool Success, byte[]? Payload, string? UsedHost, string? Error);

    private async Task<PostOutcome> PostFormWithFailoverAsync(
        string relativePath,
        IReadOnlyList<KeyValuePair<string, string>> fields,
        HttpClient? httpOverride,
        CancellationToken cancellationToken)
    {
        var client = httpOverride ?? _http;
        var candidates = httpOverride is not null
            ? new[] { _baseUrls[0] }
            : BuildOrderedBaseUrls();

        Exception? lastException = null;
        HttpStatusCode? lastStatus = null;
        var sawTransientFailure = false;
        const int maxRounds = 2;

        for (var round = 0; round < maxRounds; round++)
        {
            if (round > 0)
            {
                if (!sawTransientFailure || httpOverride is not null)
                {
                    break;
                }

                if (_retryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_retryDelay, cancellationToken);
                }
            }

            sawTransientFailure = false;

            foreach (var baseUrl in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = baseUrl.TrimEnd('/') + relativePath;

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(_perAttemptTimeout);

                try
                {
                    using var content = new FormUrlEncodedContent(fields);
                    using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);

                    if (response.IsSuccessStatusCode)
                    {
                        await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, attemptCts.Token);
                        var bytes = await response.Content.ReadAsByteArrayAsync(attemptCts.Token);
                        if (httpOverride is null)
                        {
                            SetPreferredBaseUrl(baseUrl);
                        }

                        var host = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri.Host : baseUrl;
                        return new PostOutcome(true, bytes, host, null);
                    }

                    lastStatus = response.StatusCode;
                    lastException = null;
                    if (IsTransientHttpStatus(response.StatusCode))
                    {
                        sawTransientFailure = true;
                    }
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastException = ex;
                    lastStatus = null;
                    sawTransientFailure = true;
                }
                catch (HttpRequestException ex)
                {
                    lastException = ex;
                    lastStatus = ex.StatusCode;
                    sawTransientFailure |= ex.StatusCode is null || IsTransientHttpStatus(ex.StatusCode.Value);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastException = ex;
                    lastStatus = null;
                    sawTransientFailure = true;
                }
            }
        }

        return new PostOutcome(
            false,
            null,
            null,
            FormatNetworkError(lastException, lastStatus, candidates.Count));
    }

    private IReadOnlyList<string> BuildOrderedBaseUrls()
    {
        var preferred = GetPreferredBaseUrl();
        if (string.IsNullOrWhiteSpace(preferred) || _baseUrls.Count <= 1)
        {
            return _baseUrls;
        }

        var ordered = new List<string>(_baseUrls.Count);
        foreach (var url in _baseUrls)
        {
            if (string.Equals(url, preferred, StringComparison.OrdinalIgnoreCase))
            {
                ordered.Insert(0, url);
            }
            else
            {
                ordered.Add(url);
            }
        }

        return ordered;
    }

    private string? GetPreferredBaseUrl() =>
        _usesDefaultEndpoints ? s_sharedPreferredBaseUrl : _instancePreferredBaseUrl;

    private void SetPreferredBaseUrl(string baseUrl)
    {
        if (_usesDefaultEndpoints)
        {
            s_sharedPreferredBaseUrl = baseUrl;
        }
        else
        {
            _instancePreferredBaseUrl = baseUrl;
        }
    }

    private static bool IsTransientHttpStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout
               || statusCode == HttpStatusCode.TooManyRequests
               || (code >= 500 && code <= 599);
    }

    internal static string FormatNetworkError(Exception? exception, HttpStatusCode? statusCode, int endpointCount)
    {
        var nodeHint = endpointCount > 1 ? "（已自动尝试官方主备 HTTPS 节点）" : string.Empty;

        if (statusCode is { } sc)
        {
            var code = (int)sc;
            if (sc == HttpStatusCode.TooManyRequests)
            {
                return $"Steam 创意工坊 API 触发限流（HTTP 429），请稍等片刻后重试。";
            }

            if (code >= 500)
            {
                return $"Steam 创意工坊服务器暂时繁忙（HTTP {code}）{nodeHint}，稍后重试即可。";
            }

            return $"Steam 创意工坊 API 返回异常状态（HTTP {code} {sc}）。";
        }

        if (exception is null)
        {
            return $"连接 Steam 创意工坊 API 失败{nodeHint}，请检查网络后重试。";
        }

        if (HasExceptionInChain<AuthenticationException>(exception))
        {
            return "HTTPS 证书校验失败（常见于加速器本地反代证书未安装或系统时间异常），请检查加速器或代理设置后重试。";
        }

        if (TryFindExceptionInChain<SocketException>(exception, out var sockEx))
        {
            return sockEx.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData =>
                    $"无法解析 Steam 创意工坊域名{nodeHint}，请检查 DNS 或网络连接。",
                SocketError.ConnectionRefused =>
                    "连接被拒绝（若启用了系统代理或加速器，请确认代理客户端正在运行，或关闭失效的系统代理后重试）。",
                SocketError.TimedOut =>
                    $"连接 Steam 创意工坊 API 超时{nodeHint}，请检查网络或代理设置；本地 MOD 管理不受影响。",
                _ =>
                    $"连接 Steam 创意工坊网络中断（{sockEx.SocketErrorCode}）{nodeHint}，请稍后重试。",
            };
        }

        if (exception is OperationCanceledException or TimeoutException
            || HasExceptionInChain<TimeoutException>(exception))
        {
            return $"连接 Steam 创意工坊 API 超时{nodeHint}，请检查网络或代理设置；本地 MOD 管理不受影响。";
        }

        return $"连接 Steam 创意工坊 API 失败{nodeHint}：{exception.Message}";
    }

    private static bool HasExceptionInChain<T>(Exception ex) where T : Exception =>
        TryFindExceptionInChain<T>(ex, out _);

    private static bool TryFindExceptionInChain<T>(Exception ex, out T found) where T : Exception
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is T matched)
            {
                found = matched;
                return true;
            }
        }

        found = null!;
        return false;
    }

    private (Dictionary<string, WorkshopItemMetadata> Items, int Updated) MergeCache(
        Dictionary<string, WorkshopItemMetadata> baseline,
        Dictionary<string, WorkshopItemMetadata> changes, CancellationToken token)
    {
        // Lock only the read/merge/replace step. Requests for one cache must be able to overlap.
        try
        {
            var path = Path.GetFullPath(_cachePath).ToUpperInvariant();
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
            using var gate = new Mutex(false, "Safehouse.Workshop." + key);
            bool acquired;
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (acquired)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var latest = ReadCache(forMerge: true);
                    var count = 0;
                    var dirty = false;
                    foreach (var (id, incoming) in changes)
                    {
                        baseline.TryGetValue(id, out var before);
                        latest.TryGetValue(id, out var now);
                        // A different writer already touched this entry. Its title wins unless
                        // the server supplies an explicitly newer revision with a usable name.
                        if (!SameDetails(before, now) && (now is null || string.IsNullOrWhiteSpace(incoming.Title)
                            || incoming.TimeUpdatedUnix <= now.TimeUpdatedUnix)) continue;
                        latest[id] = incoming;
                        dirty = true;
                        if (!string.IsNullOrWhiteSpace(incoming.Title)) count++;
                    }
                    token.ThrowIfCancellationRequested();
                    if (dirty) SaveCache(latest);
                    return (latest, count);
                }
                finally { gate.ReleaseMutex(); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or WaitHandleCannotBeOpenedException)
        {
            // Keep usable network results in memory only if the file cannot be safely updated.
        }
        foreach (var (id, item) in changes) baseline[id] = item;
        return (baseline, changes.Values.Count(item => !string.IsNullOrWhiteSpace(item.Title)));
    }

    private static bool SameDetails(WorkshopItemMetadata? before, WorkshopItemMetadata? now)
    {
        if (before is null || now is null) return before is null && now is null;
        // Older caches lack FetchedUtc and the tag collections are deserialized separately.
        return before.Tags.SequenceEqual(now.Tags, StringComparer.Ordinal)
            && before with { Tags = now.Tags, FetchedUtc = now.FetchedUtc } == now;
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
            try
            {
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                File.Move(temp, _cachePath, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch
        {
            // 缓存落盘失败不影响内存结果
        }
    }
}
