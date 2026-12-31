using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class WorkshopMetadataClientTests : IDisposable
{
    private readonly string _root;
    private readonly string _cachePath;

    public WorkshopMetadataClientTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-wsmeta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _cachePath = Path.Combine(_root, "workshop_meta.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task FetchAndCacheAsync_fails_over_to_backup_official_endpoint_and_sticks_to_healthy_host()
    {
        var ct = TestContext.Current.CancellationToken;
        var seenHosts = new ConcurrentQueue<string>();

        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            seenHosts.Enqueue(host);

            if (host == "primary.test.invalid")
            {
                throw new HttpRequestException("Simulated GFW/connection reset");
            }

            return Task.FromResult(BuildPublishedDetailsResponse(ExtractRequestedIds(req)));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://primary.test.invalid", "https://backup.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.Zero,
            batchSize: 2);

        // 4 IDs -> 2 batches (size 2)
        var res = await client.FetchAndCacheAsync(new[] { "1001", "1002", "1003", "1004" }, ct);

        Assert.True(res.NetworkSucceeded);
        Assert.Null(res.Error);
        Assert.Equal(4, res.UpdatedCount);
        Assert.Equal("backup.test.invalid", res.UsedEndpointHost);
        Assert.Equal("Title #1004", res.Items["1004"].Title);

        // 首批先试 primary 失败后切 backup；第二批记住 backup 节点，不再浪费时间去撞 primary！
        Assert.Equal(
            new[] { "primary.test.invalid", "backup.test.invalid", "backup.test.invalid" },
            seenHosts.ToArray());
    }

    [Theory]
    [InlineData("<html>Portal</html>")]
    [InlineData("""{"response":{"publishedfiledetails":[{"publishedfileid":"777","result":1,"title":"wrong"}]}}""")]
    public async Task Http_200_with_invalid_body_does_not_poison_shared_endpoint_or_cache(string body)
    {
        var hosts = new List<string>();
        using var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var host = request.RequestUri!.Host;
            hosts.Add(host);
            return Task.FromResult(host == hosts[0]
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : BuildPublishedDetailsResponse(ExtractRequestedIds(request)));
        });
        using var http = new HttpClient(handler);
        var ct = TestContext.Current.CancellationToken;
        var first = await new WorkshopMetadataClient(_cachePath, http).FetchAndCacheAsync(["1001"], ct);
        Assert.True(first.NetworkSucceeded, first.Error);
        Assert.Equal(2, hosts.Count);
        Assert.NotEqual(hosts[0], hosts[1]);
        Assert.Equal(hosts[1], first.UsedEndpointHost);
        Assert.Equal("Title #1001", first.Items["1001"].Title);
        var next = await new WorkshopMetadataClient(_cachePath, http).FetchAndCacheAsync(["1002"], ct);
        Assert.True(next.NetworkSucceeded, next.Error);
        Assert.Equal(3, hosts.Count);
        Assert.Equal(hosts[1], hosts[2]);
        Assert.DoesNotContain("777", next.Items.Keys);
    }

    [Fact]
    public async Task Oversized_payload_is_not_retried_on_the_same_endpoint()
    {
        var hosts = new List<string>();
        using var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            var content = new ByteArrayContent([]);
            content.Headers.ContentLength = (16 * 1024 * 1024) + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://a.invalid", "https://b.invalid"],
            retryDelay: TimeSpan.Zero);
        var result = await client.FetchAndCacheAsync(["1001"], TestContext.Current.CancellationToken);
        Assert.False(result.NetworkSucceeded);
        Assert.Equal(["a.invalid", "b.invalid"], hosts);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task FetchAndCacheAsync_fails_over_quickly_when_primary_endpoint_times_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var seenHosts = new ConcurrentQueue<string>();

        using var handler = new DelegateHttpMessageHandler(async (req, reqCt) =>
        {
            var host = req.RequestUri!.Host;
            seenHosts.Enqueue(host);

            if (host == "slow-primary.test.invalid")
            {
                await Task.Delay(TimeSpan.FromSeconds(10), reqCt);
            }

            return BuildPublishedDetailsResponse(ExtractRequestedIds(req));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://slow-primary.test.invalid", "https://fast-backup.test.invalid" },
            perAttemptTimeout: TimeSpan.FromMilliseconds(120),
            retryDelay: TimeSpan.Zero,
            batchSize: 10);

        var res = await client.FetchAndCacheAsync(new[] { "2001", "2002" }, ct);

        Assert.True(res.NetworkSucceeded);
        Assert.Equal(2, res.UpdatedCount);
        Assert.Equal("fast-backup.test.invalid", res.UsedEndpointHost);
        Assert.Equal(new[] { "slow-primary.test.invalid", "fast-backup.test.invalid" }, seenHosts.ToArray());
    }

    [Fact]
    public async Task FetchAndCacheAsync_retries_transient_503_and_succeeds_in_second_round()
    {
        var ct = TestContext.Current.CancellationToken;
        var attempts = 0;

        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n <= 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(BuildPublishedDetailsResponse(ExtractRequestedIds(req)));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://node-a.test.invalid", "https://node-b.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.FromMilliseconds(10),
            batchSize: 10);

        var res = await client.FetchAndCacheAsync(new[] { "3001" }, ct);

        Assert.True(res.NetworkSucceeded);
        Assert.Equal(1, res.UpdatedCount);
        Assert.Equal(3, attempts);
        Assert.Equal("Title #3001", res.Items["3001"].Title);
    }

    [Fact]
    public async Task FetchAndCacheAsync_preserves_succeeded_batches_on_partial_failure_and_continues_next_batch()
    {
        var ct = TestContext.Current.CancellationToken;

        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            var ids = ExtractRequestedIds(req);
            if (ids.Contains("4003"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            }

            return Task.FromResult(BuildPublishedDetailsResponse(ids));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://only.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.Zero,
            batchSize: 2);

        // Batch 1: 4001,4002 (OK) | Batch 2: 4003,4004 (502 fail) | Batch 3: 4005 (OK)
        var res = await client.FetchAndCacheAsync(new[] { "4001", "4002", "4003", "4004", "4005" }, ct);

        Assert.False(res.NetworkSucceeded);
        Assert.Equal(3, res.UpdatedCount);
        Assert.Contains("部分批次同步失败", res.Error);
        Assert.True(res.Items.ContainsKey("4001"));
        Assert.True(res.Items.ContainsKey("4005"));

        // 成功批次必须已持久化到磁盘缓存
        var reloaded = client.LoadCache();
        Assert.Equal("Title #4001", reloaded["4001"].Title);
        Assert.Equal("Title #4005", reloaded["4005"].Title);
    }

    [Fact]
    public async Task FetchAndCacheAsync_stops_early_when_first_batch_fails_all_endpoints_offline()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;

        using var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new HttpRequestException("No internet", new SocketException((int)SocketError.HostNotFound));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://a.test.invalid", "https://b.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.Zero,
            batchSize: 2);

        // 10 IDs = 5 批；第 1 批全节点两轮共 4 次失败后应立即中止，绝不继续空转第 2~5 批
        var ids = Enumerable.Range(5001, 10).Select(x => x.ToString()).ToArray();
        var res = await client.FetchAndCacheAsync(ids, ct);

        Assert.False(res.NetworkSucceeded);
        Assert.Equal(0, res.UpdatedCount);
        Assert.Equal(4, calls);
        Assert.Contains("无法解析", res.Error);
    }

    [Fact]
    public async Task FetchAndCacheAsync_records_negative_cache_for_unavailable_items_without_clobbering_existing_title()
    {
        var ct = TestContext.Current.CancellationToken;

        // 预先缓存一条 6002 的历史标题（模拟以前正常、后来作者下架）
        var seedJson = JsonSerializer.Serialize(new[]
        {
            new WorkshopItemMetadata
            {
                WorkshopId = "6002",
                Title = "历史保留标题",
                FetchedUtc = DateTimeOffset.UtcNow.AddDays(-10),
            },
        });
        await File.WriteAllTextAsync(_cachePath, seedJson, Encoding.UTF8, ct);

        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            var payload = """
            {
              "response": {
                "result": 1,
                "resultcount": 2,
                "publishedfiledetails": [
                  { "publishedfileid": "6001", "result": 9 },
                  { "publishedfileid": "6002", "result": 9 }
                ]
              }
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://only.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.Zero);

        var res = await client.FetchAndCacheAsync(new[] { "6001", "6002" }, ct);
        Assert.True(res.NetworkSucceeded);
        Assert.Equal(0, res.UpdatedCount);

        var reloaded = client.LoadCache();
        Assert.True(reloaded["6001"].IsUnavailable);
        Assert.True(reloaded["6001"].IsInUnavailableCooldown);
        Assert.Null(reloaded["6001"].Title);

        // 6002 保留历史标题且不被标记为缺失覆盖
        Assert.Equal("历史保留标题", reloaded["6002"].Title);
        Assert.False(reloaded["6002"].IsUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchCollectionAsync_fails_over_to_backup_endpoint_and_fetches_child_metadata(bool portal)
    {
        var ct = TestContext.Current.CancellationToken;

        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "dead-primary.test.invalid")
            {
                if (portal)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Portal</html>") });
                throw new HttpRequestException("Primary unreachable");
            }

            if (req.RequestUri.AbsolutePath.Contains("GetCollectionDetails", StringComparison.OrdinalIgnoreCase))
            {
                var colJson = """
                {
                  "response": {
                    "result": 1,
                    "collectiondetails": [
                      {
                        "publishedfileid": "990001",
                        "result": 1,
                        "children": [
                          { "publishedfileid": "7001" },
                          { "publishedfileid": "7500", "filetype": 2 },
                                { "publishedfileid": "7002" }
                        ]
                      }
                    ]
                  }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(colJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(BuildPublishedDetailsResponse(ExtractRequestedIds(req)));
        });

        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new WorkshopMetadataClient(
            _cachePath,
            http,
            baseUrls: new[] { "https://dead-primary.test.invalid", "https://china-mirror.test.invalid" },
            perAttemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.Zero);

        var col = await client.FetchCollectionAsync(
            "https://steamcommunity.com/sharedfiles/filedetails/?id=990001",
            httpOverride: null,
            cancellationToken: ct);

        Assert.True(col.Success);
        Assert.Equal("990001", col.CollectionId);
        Assert.Equal("Title #990001", col.Title);
        Assert.Equal("china-mirror.test.invalid", col.UsedEndpointHost);
        Assert.Equal(new[] { "7001", "7002" }, col.ChildWorkshopIds);
        Assert.Equal("Title #7002", col.ItemMetadata["7002"].Title);
    }

    [Fact]
    public void FormatNetworkError_produces_clear_chinese_diagnostics_for_timeout_ssl_dns_and_rate_limit()
    {
        var timeoutMsg = WorkshopMetadataClient.FormatNetworkError(new TaskCanceledException("timeout"), null, 2);
        Assert.Contains("超时", timeoutMsg);
        Assert.Contains("官方主备 HTTPS 节点", timeoutMsg);

        var sslMsg = WorkshopMetadataClient.FormatNetworkError(
            new HttpRequestException("ssl", new AuthenticationException("cert")),
            null,
            2);
        Assert.Contains("HTTPS 证书校验失败", sslMsg);

        var dnsMsg = WorkshopMetadataClient.FormatNetworkError(
            new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound)),
            null,
            2);
        Assert.Contains("无法解析", dnsMsg);

        var refusedMsg = WorkshopMetadataClient.FormatNetworkError(
            new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)),
            null,
            2);
        Assert.Contains("连接被拒绝", refusedMsg);

        var rateLimitMsg = WorkshopMetadataClient.FormatNetworkError(null, HttpStatusCode.TooManyRequests, 2);
        Assert.Contains("HTTP 429", rateLimitMsg);
    }

    private static List<string> ExtractRequestedIds(HttpRequestMessage req)
    {
        var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        var ids = new List<string>();
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && Uri.UnescapeDataString(kv[0]).StartsWith("publishedfileids[", StringComparison.Ordinal))
            {
                ids.Add(Uri.UnescapeDataString(kv[1]));
            }
        }

        return ids;
    }

    private static HttpResponseMessage BuildPublishedDetailsResponse(IReadOnlyList<string> ids)
    {
        var items = ids.Select(id => new
        {
            publishedfileid = id,
            result = 1,
            title = $"Title #{id}",
            description = $"Desc #{id}",
            time_updated = 1760000000L,
            file_size = "1048576",
            file_url = $"https://cdn.steamusercontent.com/ugc/{id}/file.vpk",
            preview_url = $"https://images.steamusercontent.com/ugc/{id}/preview.jpg",
            tags = new[] { new { tag = "Weapons" } },
        });
        var payload = JsonSerializer.Serialize(new
        {
            response = new
            {
                result = 1,
                resultcount = ids.Count,
                publishedfiledetails = items,
            },
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"response\":{\"publishedfiledetails\":[null]}}")]
    [InlineData("{\"response\":{\"publishedfiledetails\":[{\"publishedfileid\":\"777\",\"result\":1}]}}")]
    [InlineData("{\"response\":{\"publishedfiledetails\":[{\"publishedfileid\":\"1001\",\"result\":\"broken\"}]}}")]
    public async Task Invalid_batch_does_not_claim_success_or_store_unrequested_items(string payload)
    {
        using var handler = new DelegateHttpMessageHandler((req, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) }));
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://workshop.test.invalid"],
            TimeSpan.FromSeconds(2), TimeSpan.Zero);
        var result = await client.FetchAndCacheAsync(["1001"], TestContext.Current.CancellationToken);
        Assert.False(result.NetworkSucceeded);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Empty(client.LoadCache());
    }

    [Fact]
    public void Invalid_cache_rows_do_not_hide_valid_items_or_crash_date_display()
    {
        File.WriteAllText(_cachePath, "[null,{\"workshopId\":\"12\",\"timeUpdatedUnix\":9223372036854775807,\"tags\":null}]");
        var meta = new WorkshopMetadataClient(_cachePath).LoadCache()["12"];
        Assert.Null(meta.TimeUpdatedUtc);
        Assert.Empty(meta.Tags);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",{\"publishedfileid\":\"1002\",\"result\":\"bad\"}")]
    [InlineData(",{\"publishedfileid\":\"1001\",\"result\":1},{\"publishedfileid\":\"1002\",\"result\":1}")]
    public async Task Incomplete_or_ambiguous_batch_keeps_preexisting_metadata(string tail)
    {
        const string original = """[{"workshopId":"1001","title":"Original"}]""";
        await File.WriteAllTextAsync(_cachePath, original, TestContext.Current.CancellationToken);
        var payload = """{"response":{"publishedfiledetails":[{"publishedfileid":"1001","result":1,"title":"Replacement"}""" + tail + "]}}";
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) }));
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://workshop.test.invalid"],
            TimeSpan.FromSeconds(2), TimeSpan.Zero);
        var result = await client.FetchAndCacheAsync(["1001", "1002"], TestContext.Current.CancellationToken);
        Assert.False(result.NetworkSucceeded);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal("Original", result.Items["1001"].Title);
        Assert.Equal(original, await File.ReadAllTextAsync(_cachePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Optional_numeric_fields_use_invariant_decimals_and_reject_negative_size()
    {
        const string payload = """
            {"response":{"publishedfiledetails":[
            {"publishedfileid":"1001","result":1,"time_updated":"123","file_size":-1},
            {"publishedfileid":"1002","result":1,"time_updated":null,"file_size":"9876543210"}]}}
            """;
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) }));
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://workshop.test.invalid"],
            TimeSpan.FromSeconds(2), TimeSpan.Zero);
        var result = await client.FetchAndCacheAsync(["1001", "1002"], TestContext.Current.CancellationToken);
        Assert.True(result.NetworkSucceeded);
        Assert.Equal(123, result.Items["1001"].TimeUpdatedUnix);
        Assert.Equal(0, result.Items["1001"].FileSize);
        Assert.Equal(0, result.Items["1002"].TimeUpdatedUnix);
        Assert.Equal(9876543210, result.Items["1002"].FileSize);
    }

    [Theory]
    [InlineData("１２３４５")]
    [InlineData("123４5")]
    [InlineData("١٢٣")]
    public async Task Audit5_only_ASCII_workshop_identifiers_are_sent(string bad)
    {
        using var handler = new DelegateHttpMessageHandler((_, _) => throw new InvalidOperationException("Unexpected request."));
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://local.test.invalid"]);
        var result = await client.FetchAndCacheAsync([bad], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.Requested);
        Assert.Null(WorkshopMetadataClient.TryExtractCollectionId(bad));
        Assert.Null(WorkshopMetadataClient.TryExtractCollectionId("https://local.test.invalid/?id=" + bad));
        Assert.Null(WorkshopMetadataClient.TryExtractCollectionId("https://local.test.invalid/?id=123x"));
        Assert.Equal("123", WorkshopMetadataClient.TryExtractCollectionId("https://local.test.invalid/?id=123&lang=en"));
    }

    [Fact]
    public async Task Audit5_blank_titles_do_not_overwrite_known_details_or_inflate_updates()
    {
        const string original = """[{"workshopId":"1001","title":"原名","description":"记住","fileSize":1234}]""";
        await File.WriteAllTextAsync(_cachePath, original, TestContext.Current.CancellationToken);
        const string payload = """
            {"response":{"publishedfiledetails":[
            {"publishedfileid":"1001","result":1,"title":"   "},
            {"publishedfileid":"1002","result":1,"title":"Good"},
            {"publishedfileid":"1003","result":1,"title":null}]}}
            """;
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) }));
        using var http = new HttpClient(handler);
        var client = new WorkshopMetadataClient(_cachePath, http, ["https://local.test.invalid"]);
        var result = await client.FetchAndCacheAsync(["1001", "1002", "1003"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal("Good", result.Items["1002"].Title);
        var item = client.LoadCache()["1001"];
        Assert.Equal("原名", item.Title);
        Assert.Equal("记住", item.Description);
        Assert.Equal(1234, item.FileSize);
    }
}
