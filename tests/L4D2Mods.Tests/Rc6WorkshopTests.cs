using System.Net;
using System.Net.Http;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6WorkshopTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-rc6-meta-");
    private string Cache => Path.Combine(_root.FullName, "workshop.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Seed = """
        [{"workshopId":"110","title":"original","fileSize":44},{"workshopId":"220","title":"old-220"}]
        """;
    private const string Good = """{"publishedfileid":"110","result":1,"title":"fresh"}""";

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Response(Func<CancellationToken, Task<string>> provide) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await provide(token)) };
    }

    private static string Batch(params string[] entries) =>
        """{"response":{"publishedfiledetails":[""" + string.Join(",", entries) + "]}}";

    private WorkshopMetadataClient Client(HttpClient http) => new(Cache, http, ["https://test.invalid"]);

    [Theory]
    [InlineData("", true)]
    [InlineData("\"result\":1,\"resultcount\":1,", true)]
    [InlineData("\"result\":\"1\",\"resultcount\":\"1\",", true)]
    [InlineData("\"result\":2,", false)]
    [InlineData("\"result\":\"2\",", false)]
    [InlineData("\"result\":{},", false)]
    [InlineData("\"resultcount\":0,", false)]
    [InlineData("\"resultcount\":\"invalid\",", false)]
    public async Task R06_R08_response_status_and_count_apply_to_details_and_collections(string header, bool valid)
    {
        await File.WriteAllTextAsync(Cache, Seed, Token);
        var wrapper = "{\"response\":{" + header;
        var body = wrapper + "\"publishedfiledetails\":[{\"publishedfileid\":\"110\",\"result\":\"1\",\"title\":\"fresh\"}]}}";
        using var http = new HttpClient(new Response(_ => Task.FromResult(body)));
        var result = await Client(http).FetchAndCacheAsync(["110"], Token);
        Assert.Equal(valid, result.NetworkSucceeded);
        Assert.Equal(valid ? 1 : 0, result.UpdatedCount);
        if (!valid) Assert.Equal(Seed, await File.ReadAllTextAsync(Cache, Token));

        var collection = wrapper + "\"collectiondetails\":[{\"publishedfileid\":\"111\",\"result\":\"1\",\"children\":[{\"publishedfileid\":\"888\"}]}]}}";
        using var collectionHttp = new HttpClient(new Response(_ => Task.FromResult(collection)));
        var response = await Client(collectionHttp).FetchCollectionAsync("111", collectionHttp, Token);
        Assert.Equal(valid, response.Success);
        if (valid) Assert.Equal("888", Assert.Single(response.ChildWorkshopIds));
        else Assert.Empty(response.ChildWorkshopIds);
    }

    [Fact]
    public async Task R07_a_failed_reader_returns_the_latest_cache_not_its_pre_request_snapshot()
    {
        await File.WriteAllTextAsync(Cache, Seed, Token);
        using var fast = new HttpClient(new Response(_ => Task.FromResult(Batch(Good))));
        using var slow = new HttpClient(new Response(async token =>
        {
            var written = await Client(fast).FetchAndCacheAsync(["110"], token);
            Assert.Equal(1, written.UpdatedCount);
            return Batch("""{"publishedfileid":"110","result":1,"title":" ","description":{}}""");
        }));
        var rejected = await Client(slow).FetchAndCacheAsync(["110"], Token);
        Assert.False(rejected.NetworkSucceeded);
        Assert.Equal(0, rejected.UpdatedCount);
        Assert.Equal("fresh", rejected.Items["110"].Title);
        Assert.Equal("fresh", Client(slow).LoadCache()["110"].Title);
    }

    [Theory]
    [InlineData(false, " ", "\"description\":{}")]
    [InlineData(true, " ", "\"description\":{}")]
    [InlineData(false, "new", "\"description\":{}")]
    [InlineData(false, "", "\"tags\":{}")]
    [InlineData(false, "", "\"tags\":[{\"tag\":false}]")]
    [InlineData(false, "", "\"file_url\":[]")]
    [InlineData(false, "", "\"file_size\":{}")]
    [InlineData(false, "", "\"time_updated\":[]")]
    [InlineData(false, "", "\"description\":{},\"description\":\"duplicate\"")]
    public async Task R06_malformed_item_rejects_entire_batch_before_blank_title_policy(
        bool reverse, string title, string invalidField)
    {
        await File.WriteAllTextAsync(Cache, Seed, Token);
        var bad = $$"""{"publishedfileid":"220","result":1,"title":"{{title}}",{{invalidField}}}""";
        using var http = new HttpClient(new Response(_ => Task.FromResult(
            reverse ? Batch(bad, Good) : Batch(Good, bad))));
        var result = await Client(http).FetchAndCacheAsync(["110", "220"], Token);
        Assert.False(result.NetworkSucceeded);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal("original", result.Items["110"].Title);
        Assert.Equal(Seed, await File.ReadAllTextAsync(Cache, Token));
    }

    [Fact]
    public async Task R06_well_formed_blank_title_preserves_known_item_and_accepts_valid_sibling()
    {
        await File.WriteAllTextAsync(Cache, Seed, Token);
        var payload = Batch(Good, """{"publishedfileid":"220","result":1,"title":" ","description":"ignored"}""");
        using var http = new HttpClient(new Response(_ => Task.FromResult(payload)));
        var client = Client(http);
        var result = await client.FetchAndCacheAsync(["110", "220"], Token);
        Assert.True(result.NetworkSucceeded);
        Assert.Equal(1, result.UpdatedCount);
        var disk = client.LoadCache();
        Assert.Equal("fresh", disk["110"].Title);
        Assert.Equal("old-220", disk["220"].Title);
        Assert.Null(disk["220"].Description);
    }

    [Theory]
    [InlineData(" ", true)]
    [InlineData("stale", true)]
    [InlineData(" ", false)]
    public async Task R07_overlapping_clients_merge_changes_without_reverting_fresh_title(string slowTitle, bool seed)
    {
        if (seed) await File.WriteAllTextAsync(Cache, Seed, Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slowHttp = new HttpClient(new Response(async token =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return Batch(
                $$"""{"publishedfileid":"110","result":1,"title":"{{slowTitle}}","file_size":99}""",
                """{"publishedfileid":"220","result":1,"title":"second"}""");
        }));
        using var fastHttp = new HttpClient(new Response(_ => Task.FromResult(Batch(Good))));
        var a = Client(slowHttp);
        var b = Client(fastHttp);
        var slow = a.FetchAndCacheAsync(["110", "220"], Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        var fast = await b.FetchAndCacheAsync(["110"], Token);
        Assert.True(fast.NetworkSucceeded);
        Assert.Equal("fresh", b.LoadCache()["110"].Title);
        release.SetResult();
        var result = await slow;
        Assert.True(result.NetworkSucceeded);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal("fresh", result.Items["110"].Title);
        var disk = a.LoadCache();
        Assert.Equal("fresh", disk["110"].Title);
        Assert.Equal("second", disk["220"].Title);
    }

    [Fact]
    public async Task R07_simultaneous_disjoint_writers_preserve_all_entries()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var writes = Enumerable.Range(401, 8).Select(async number =>
        {
            var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var http = new HttpClient(new Response(async token =>
            {
                if (Interlocked.Increment(ref arrived) == 8) started.SetResult();
                await started.Task.WaitAsync(token);
                return Batch($$"""{"publishedfileid":"{{id}}","result":1,"title":"item-{{id}}"}""");
            }));
            return await Client(http).FetchAndCacheAsync([id], Token);
        });
        var results = await Task.WhenAll(writes);
        Assert.All(results, result => Assert.Equal(1, result.UpdatedCount));
        var disk = new WorkshopMetadataClient(Cache).LoadCache();
        Assert.Equal(8, disk.Count);
        Assert.All(disk, pair => Assert.Equal("item-" + pair.Key, pair.Value.Title));
    }

    [Fact]
    public async Task R07_unreadable_cache_is_not_treated_as_an_empty_file_on_merge()
    {
        await File.WriteAllTextAsync(Cache, Seed, Token);
        using var http = new HttpClient(new Response(async token =>
        {
            await File.WriteAllTextAsync(Cache, "[unfinished", token);
            return Batch(Good, """{"publishedfileid":"330","result":1,"title":"other"}""");
        }));
        var result = await Client(http).FetchAndCacheAsync(["110", "330"], Token);
        Assert.Equal("fresh", result.Items["110"].Title);
        Assert.Equal("[unfinished", await File.ReadAllTextAsync(Cache, Token));
    }

    [Theory]
    [InlineData("\"publishedfileid\":\"222\",", false)]
    [InlineData("", false)]
    [InlineData("\"publishedfileid\":\"222\",\"publishedfileid\":\"111\",", false)]
    [InlineData("\"publishedfileid\":\"111\",", true)]
    public async Task R08_collection_owner_must_be_unique_and_match_before_any_child_lookup(string field, bool repeat)
    {
        var record = "{" + field + "\"result\":1,\"children\":[{\"publishedfileid\":\"888\"}]}";
        var body = """{"response":{"collectiondetails":[""" + record + (repeat ? "," + record : "") + "]}}";
        var calls = 0;
        using var http = new HttpClient(new Response(_ =>
        {
            calls++;
            return Task.FromResult(body);
        }));
        var result = await Client(http).FetchCollectionAsync("111", cancellationToken: Token);
        Assert.False(result.Success);
        Assert.Empty(result.ChildWorkshopIds);
        Assert.Empty(result.ItemMetadata);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(Cache));
    }

    [Fact]
    public async Task R08_matching_collection_accepts_only_ascii_children()
    {
        const string body = """
            {"response":{"collectiondetails":[{"publishedfileid":"111","result":1,"children":[
              {"publishedfileid":"888"},{"publishedfileid":"４５６"},{"publishedfileid":"١٢٣"}]}]}}
            """;
        using var http = new HttpClient(new Response(_ => Task.FromResult(body)));
        var result = await Client(http).FetchCollectionAsync("111", http, Token);
        Assert.True(result.Success);
        Assert.Equal("111", result.CollectionId);
        Assert.Equal("888", Assert.Single(result.ChildWorkshopIds));
    }
}
