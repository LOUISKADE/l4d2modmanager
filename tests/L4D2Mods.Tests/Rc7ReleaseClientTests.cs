using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc7ReleaseClientTests : IDisposable
{
    private const string Api = "https://api.github.com/repos/LOUISKADE/l4d2modmanager/releases/latest";
    private const string Repo = "https://github.com/LOUISKADE/l4d2modmanager/releases/";
    private const string Name = "L4D2ModManager-Update-v3.6.0-win-x64.zip";
    private const string Asset = Repo + "download/v3.6.0/" + Name;
    private const string LauncherApi = "https://api.github.com/repos/LOUISKADE/l4d2modmanager-launcher/releases/latest";
    private const string LauncherRepo = "https://github.com/LOUISKADE/l4d2modmanager-launcher/releases/";
    private const string LauncherName = "SafehouseLauncher-Update-v1.0.1-win-x64.zip";
    private const string LauncherAsset = LauncherRepo + "download/v1.0.1/" + LauncherName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc7-feed-");
    private readonly Clock _clock = new();
    private readonly List<HttpClient> _clients = [];
    private readonly List<Uri> _calls = [];
    private readonly byte[] _zip;
    private string Digest => "sha256:" + Convert.ToHexString(SHA256.HashData(_zip)).ToLowerInvariant();
    private ReleaseInfo Candidate => new("3.6.0", "Notes", _clock.GetUtcNow(),
        new Uri(Repo + "tag/v3.6.0"), new Uri(Asset), _zip.LongLength, Digest);

    public Rc7ReleaseClientTests()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("fixture.txt").Open();
            entry.Write("In-memory update fixture"u8);
        }
        _zip = stream.ToArray();
    }

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
        _root.Delete(recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class Space(long bytes, bool available = true) : IDiskSpaceProbe
    {
        public DiskSpaceQueryResult QueryAvailableSpace(string path) => new()
        {
            Available = available, AvailableFreeBytes = bytes, VolumeRoot = Path.GetPathRoot(path)!,
        };
    }

    private sealed class ProgressSink(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }

    private sealed class Chunks(byte[] bytes, bool stall) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stall) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
        }
    }

    private ReleaseClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond,
        IDiskSpaceProbe? space = null, TimeSpan? timeout = null, UpdateTarget? target = null)
    {
        var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.NotEmpty(request.Headers.UserAgent);
            _calls.Add(request.RequestUri!);
            return respond(request);
        }));
        _clients.Add(http);
        return new ReleaseClient(http, space, _clock, timeout, TimeSpan.Zero, target ?? UpdateTarget.Standard);
    }

    private object Package(string name = Name, string url = Asset, long? size = null, string? digest = null) =>
        new { name, browser_download_url = url, size = size ?? _zip.LongLength, digest, state = "uploaded" };

    private HttpResponseMessage Feed(string tag = "v3.6.0", bool draft = false, bool prerelease = false,
        object[]? assets = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, body = "Notes", draft, prerelease, published_at = "2026-12-12T12:00:00+08:00",
                html_url = "https://unrelated.invalid/path", assets = assets ?? [Package(digest: Digest)],
            })),
        };
        response.Headers.ETag = new EntityTagHeaderValue("\"fixture\"");
        return response;
    }

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

    private HttpResponseMessage Zip() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(_zip) };

    private ReleaseClient SameTransport(UpdateTarget target) =>
        new(_clients.Single(), clock: _clock, retryDelay: TimeSpan.Zero, target: target);

    private HttpResponseMessage LauncherFeed()
    {
        var response = Feed("v1.0.1", assets: [Package(LauncherName, LauncherAsset, digest: Digest)]);
        response.Headers.ETag = new EntityTagHeaderValue("\"launcher\"");
        return response;
    }

    [Fact]
    public async Task Each_target_keeps_its_own_selected_asset_expiry_and_etag()
    {
        var desktop = Client(request =>
        {
            bool isLauncher = request.RequestUri!.AbsoluteUri == LauncherApi;
            if (_calls.Count <= 2)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                return isLauncher ? LauncherFeed() : Feed();
            }
            Assert.Equal(isLauncher ? "\"launcher\"" : "\"fixture\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        var launcher = SameTransport(UpdateTarget.Launcher);
        Assert.Equal(Repo + "latest", UpdateTarget.Standard.LatestPage);
        Assert.Equal(LauncherRepo + "latest", UpdateTarget.Launcher.LatestPage);
        var d = await desktop.CheckStableAsync("3.6.0-rc.90", Token);
        _clock.Now = _clock.Now.AddSeconds(30);
        var l = await launcher.CheckStableAsync("1.0.0", Token);
        Assert.Equal(Asset, d!.PackageUrl!.AbsoluteUri);
        Assert.Equal(LauncherAsset, l!.PackageUrl!.AbsoluteUri);
        Assert.Null(await SameTransport(UpdateTarget.Standard).CheckStableAsync("3.6.0", Token));
        _clock.Now = _clock.Now.AddSeconds(31);
        Assert.Equal(d, await desktop.CheckStableAsync("3.5.0", Token));
        Assert.Null(await launcher.CheckStableAsync("1.0.1", Token));
        Assert.Equal(3, _calls.Count);
        _clock.Now = _clock.Now.AddSeconds(30);
        Assert.Equal(l, await launcher.CheckStableAsync("1.0.0", Token));
        Assert.Equal(new[] { Api, LauncherApi, Api, LauncherApi }, _calls.Select(c => c.AbsoluteUri));
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("preview")]
    [InlineData("bad-tag")]
    public async Task Strict_check_cannot_report_an_invalid_cached_release_as_current(string kind)
    {
        var desktop = Client(request => request.RequestUri!.AbsoluteUri == LauncherApi ? LauncherFeed() :
            Feed(kind == "bad-tag" ? "v3.6.0-rc.91" : "v3.6.0", kind == "draft", kind == "preview"));
        Assert.Null(await desktop.CheckAsync("3.6.0-rc.90", Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => desktop.CheckStableAsync("3.6.0-rc.90", Token));
        Assert.NotNull(await SameTransport(UpdateTarget.Launcher).CheckStableAsync("1.0.0", Token));
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task Missing_desktop_release_does_not_hide_a_launcher_update_or_authorize_cross_downloads()
    {
        var desktop = Client(request => request.RequestUri!.AbsoluteUri switch
        {
            Api => new HttpResponseMessage(HttpStatusCode.NotFound),
            LauncherApi => LauncherFeed(),
            LauncherAsset => Zip(),
            _ => throw new InvalidOperationException("Unexpected network call"),
        });
        var launcher = SameTransport(UpdateTarget.Launcher);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => desktop.CheckStableAsync("3.5.0", Token));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        var info = await launcher.CheckStableAsync("1.0.0", Token);
        Assert.NotNull(info);
        await Assert.ThrowsAsync<InvalidDataException>(() => desktop.DownloadAsync(info, _root.FullName, null, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => launcher.DownloadAsync(Candidate, _root.FullName, null, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            launcher.DownloadAsync(info with { Size = 8 * 1024 * 1024 + 1 }, _root.FullName, null, Token));
        var path = await launcher.DownloadAsync(info, _root.FullName, null, Token);
        Assert.Equal(LauncherName, Path.GetFileName(path));
        Assert.Equal(_zip, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(3, _calls.Count);
    }

    [Theory]
    [InlineData("oversize")]
    [InlineData("wrong-repo")]
    [InlineData("duplicate")]
    public async Task Launcher_metadata_enforces_its_own_limit_and_asset_identity(string condition)
    {
        var asset = Package(LauncherName, condition == "wrong-repo" ? Asset : LauncherAsset,
            size: condition == "oversize" ? 8 * 1024 * 1024 + 1 : _zip.Length);
        var launcher = Client(_ => Feed("v1.0.1", assets: condition == "duplicate" ? [asset, asset] : [asset]),
            target: UpdateTarget.Launcher);
        await Assert.ThrowsAsync<InvalidDataException>(() => launcher.CheckStableAsync("1.0.0", Token));
        Assert.Equal(LauncherApi, Assert.Single(_calls).AbsoluteUri);
    }

    [Theory]
    [InlineData(200, 1, 70)]
    [InlineData(403, 70, 1)]
    [InlineData(429, 1, 70)]
    public async Task Shared_api_budget_honors_the_later_deadline_even_beyond_an_hour(int status, int retry, int reset)
    {
        var desktop = Client(request =>
        {
            if (request.RequestUri!.AbsoluteUri == LauncherApi) return LauncherFeed();
            if (request.RequestUri.AbsoluteUri == Asset) return Zip();
            var response = status == 200 ? Feed() : new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(retry));
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", _clock.Now.AddMinutes(reset).ToUnixTimeSeconds().ToString());
            return response;
        });
        if (status == 200) Assert.NotNull(await desktop.CheckStableAsync("3.5.0", Token));
        else await Assert.ThrowsAsync<ReleaseRateLimitException>(() => desktop.CheckStableAsync("3.5.0", Token));
        var expected = _clock.Now.AddMinutes(70);
        _clock.Now = _clock.Now.AddMinutes(61);
        var launcher = SameTransport(UpdateTarget.Launcher);
        var error = await Assert.ThrowsAsync<ReleaseRateLimitException>(() => launcher.CheckStableAsync("1.0.0", Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(expected.ToUnixTimeSeconds(), error.RetryAt.ToUnixTimeSeconds());
        Assert.Single(_calls);
        Assert.True(File.Exists(await desktop.DownloadAsync(Candidate, _root.FullName, null, Token)));
        _clock.Now = _clock.Now.AddMinutes(10);
        Assert.NotNull(await launcher.CheckStableAsync("1.0.0", Token));
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public async Task An_extreme_reset_date_does_not_suppress_future_checks_forever()
    {
        var client = Client(_ =>
        {
            if (_calls.Count > 1) return Feed();
            var error = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            error.Headers.Add("X-RateLimit-Remaining", "0");
            error.Headers.Add("X-RateLimit-Reset", "253402300799");
            return error;
        });
        var limited = await Assert.ThrowsAsync<ReleaseRateLimitException>(() => client.CheckAsync("3.5.0", Token));
        Assert.Equal(_clock.Now.AddHours(2), limited.RetryAt);
        _clock.Now = _clock.Now.AddHours(2);
        Assert.NotNull(await client.CheckAsync("3.5.0", Token));
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task Chunked_oversized_feed_is_invalid_and_can_be_retried_without_a_backoff()
    {
        var client = Client(_ => _calls.Count > 1 ? Feed() : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[1024 * 1024 + 1])) { Headers = { ContentLength = null } },
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckAsync("3.5.0", Token));
        Assert.Single(_calls);
        Assert.NotNull(await client.CheckAsync("3.5.0", Token));
    }

    [Fact]
    public async Task An_asset_limit_does_not_consume_the_api_budget()
    {
        var desktop = Client(request => request.RequestUri!.AbsoluteUri == LauncherApi ? LauncherFeed() :
            new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        for (int i = 0; i < 2; i++)
        {
            var busy = await Assert.ThrowsAsync<ReleaseRateLimitException>(() =>
                desktop.DownloadAsync(Candidate, _root.FullName, null, Token));
            Assert.Equal(_clock.Now.AddMinutes(1), busy.RetryAt);
        }
        Assert.NotNull(await SameTransport(UpdateTarget.Launcher).CheckStableAsync("1.0.0", Token));
        Assert.Equal(2, _calls.Count);
    }

    private sealed class PendingCheck(Task<HttpResponseMessage> first, Func<HttpResponseMessage> next) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            ++Calls == 1 ? first.WaitAsync(cancellationToken) : Task.FromResult(next());
    }

    [Fact]
    public async Task Concurrent_checks_queue_by_transport_and_canceled_waiters_consume_no_request()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PendingCheck(pending.Task, LauncherFeed);
        _clients.Add(new HttpClient(handler));
        var desktop = SameTransport(UpdateTarget.Standard).CheckStableAsync("3.5.0", Token);
        var launcher = SameTransport(UpdateTarget.Launcher);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var canceled = launcher.CheckStableAsync("1.0.0", cts.Token);
        var queued = launcher.CheckStableAsync("1.0.0", Token);
        cts.Cancel();
        Assert.Equal(1, handler.Calls);
        pending.SetResult(Feed());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(Asset, (await desktop)!.PackageUrl!.AbsoluteUri);
        Assert.Equal(LauncherAsset, (await queued)!.PackageUrl!.AbsoluteUri);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Exhausted_304_can_reuse_the_confirmed_response_but_not_send_the_next_request()
    {
        var desktop = Client(_ =>
        {
            if (_calls.Count == 1) return Feed();
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", _clock.Now.AddMinutes(2).ToUnixTimeSeconds().ToString());
            return response;
        });
        var first = await desktop.CheckStableAsync("3.5.0", Token);
        _clock.Now = _clock.Now.AddMinutes(2);
        Assert.Equal(first, await desktop.CheckStableAsync("3.5.0", Token));
        var launcher = SameTransport(UpdateTarget.Launcher);
        var error = await Assert.ThrowsAsync<ReleaseRateLimitException>(() => launcher.CheckStableAsync("1.0.0", Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task A_compatibility_build_never_offers_or_downloads_the_standard_binary()
    {
        var client = Client(_ => Feed(), target: UpdateTarget.Compatibility);
        var release = await client.CheckAsync("3.5.0", Token);
        Assert.NotNull(release);
        Assert.Null(release.PackageUrl);
        Assert.Equal(Repo + "tag/v3.6.0", release.Page.AbsoluteUri);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(Candidate, _root.FullName, null, Token));
        Assert.Single(_calls);
    }

    [Fact]
    public async Task Each_build_selects_only_its_own_asset_even_if_both_are_present()
    {
        const string compatName = "L4D2ModManager-Update-v3.6.0-win-x64-compat.zip";
        const string compatUrl = Repo + "download/v3.6.0/" + compatName;
        HttpResponseMessage Both() => Feed(assets: [Package(), Package(compatName, compatUrl, digest: Digest)]);
        var ordinary = Client(_ => Both(), target: UpdateTarget.Standard);
        var compatible = Client(r => r.RequestUri!.AbsoluteUri == Api ? Both() : Zip(),
            target: UpdateTarget.Compatibility);
        Assert.Equal(Asset, (await ordinary.CheckAsync("3.5.0", Token))!.PackageUrl!.AbsoluteUri);
        var release = await compatible.CheckAsync("3.5.0", Token);
        Assert.Equal(compatUrl, release!.PackageUrl!.AbsoluteUri);
        var path = await compatible.DownloadAsync(release, _root.FullName, null, Token);
        Assert.Equal(compatName, Path.GetFileName(path));
        Assert.Equal(_zip, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("3.5.1", "3.5.1-rc.6", true)]
    [InlineData("3.5.1", "3.5.1-rc.7+abc123", true)]
    [InlineData("3.5.1", "3.5.1+abc123", false)]
    [InlineData("3.5.1", "3.5.2-rc.6", false)]
    [InlineData("3.5.10", "3.5.9", true)]
    [InlineData("3.5.0", "3.5.1", false)]
    [InlineData("3.5.1", "3.5.1", false)]
    [InlineData("4.0.0-rc.2", "3.5.1", false)]
    [InlineData("4.0.0+abc", "3.5.1", false)]
    [InlineData("4.0.0.0", "3.5.1", false)]
    [InlineData("4.0", "3.5.1", false)]
    [InlineData("04.0.0", "3.5.1", false)]
    [InlineData("4.0.0", "invalid", false)]
    [InlineData("4.0.0", "3.5.1-rc.", false)]
    public void Stable_versions_are_canonical_and_monotonic(string candidate, string installed, bool expected) =>
        Assert.Equal(expected, ReleaseClient.IsNewerStable(candidate, installed));

    [Fact]
    public async Task Anonymous_latest_is_cached_and_revalidated_without_trusting_arbitrary_page_links()
    {
        var client = Client(r =>
        {
            Assert.Equal(Api, r.RequestUri!.AbsoluteUri);
            if (_calls.Count == 1) return Feed();
            Assert.Equal("\"fixture\"", Assert.Single(r.Headers.IfNoneMatch).Tag);
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        var info = await client.CheckAsync("3.5.1", Token);
        Assert.NotNull(info);
        Assert.Equal("3.6.0", info.Version);
        Assert.Equal("Notes", info.Notes);
        Assert.Equal(4, info.PublishedUtc.Hour);
        Assert.Equal(Repo + "tag/v3.6.0", info.Page.AbsoluteUri);
        Assert.Equal(Asset, info.PackageUrl!.AbsoluteUri);
        Assert.Equal(Digest, info.Digest);
        Assert.Null(await client.CheckAsync("3.6.0", Token));
        Assert.Single(_calls);
        _clock.Now = _clock.Now.AddMinutes(2);
        Assert.Equal(info, await client.CheckAsync("3.6.0-rc.7", Token));
        Assert.Equal(2, _calls.Count);
    }

    [Theory]
    [InlineData("v3.6.0", true, false)]
    [InlineData("v3.6.0", false, true)]
    [InlineData("v3.7.0-rc.1", false, false)]
    [InlineData("v3.6.0+build", false, false)]
    [InlineData("nightly", false, false)]
    public async Task Non_stable_releases_are_not_offered(string tag, bool draft, bool preview)
    {
        var client = Client(_ => Feed(tag, draft, preview));
        Assert.Null(await client.CheckAsync("3.5.0", Token));
    }

    [Fact]
    public async Task Missing_exact_package_offers_release_page_only()
    {
        var client = Client(_ => Feed(assets: [Package("Portable.zip"), Package(Name.ToLowerInvariant()), Package(Name + ".sig")]));
        var release = await client.CheckAsync("3.5.0", Token);
        Assert.NotNull(release);
        Assert.Null(release.PackageUrl);
        Assert.Equal(0, release.Size);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(release, _root.FullName, null, Token));
        Assert.Single(_calls);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("tag")]
    [InlineData("duplicate")]
    [InlineData("zero")]
    [InlineData("huge")]
    [InlineData("digest")]
    public async Task Malformed_or_ambiguous_assets_are_rejected(string fault)
    {
        object[] assets = fault switch
        {
            "owner" => [Package(url: Asset.Replace("LOUISKADE", "someone", StringComparison.Ordinal))],
            "tag" => [Package(url: Asset.Replace("download/v3.6.0", "download/v2.0.0", StringComparison.Ordinal))],
            "duplicate" => [Package(), Package()],
            "zero" => [Package(size: 0)],
            "huge" => [Package(size: ReleaseClient.MaxPackageBytes + 1)],
            _ => [Package(digest: "sha256:bad")],
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(_ => Feed(assets: assets)).CheckAsync("3.5.0", Token));
        Assert.Single(_calls);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task Rate_limit_prevents_repeat_checks_until_retry_after(int status)
    {
        var client = Client(_ => _calls.Count == 1
            ? new HttpResponseMessage((HttpStatusCode)status)
                { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) } }
            : Feed());
        for (int i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<ReleaseRateLimitException>(() => client.CheckAsync("3.5.0", Token));
            Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
            Assert.Equal(_clock.Now.AddMinutes(2), error.RetryAt);
        }
        Assert.Single(_calls);
        _clock.Now = _clock.Now.AddMinutes(3);
        Assert.NotNull(await client.CheckAsync("3.5.0", Token));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/zip")]
    [InlineData("https://release-assets.githubusercontent.com.evil.invalid/zip")]
    [InlineData("https://someone@objects.githubusercontent.com/zip")]
    [InlineData("https://objects.githubusercontent.com:8443/zip")]
    [InlineData("https://github.com/another/repo/releases/zip")]
    public async Task Redirect_validation_precedes_request(string url)
    {
        var client = Client(_ => Redirect(url));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Candidate, _root.FullName, null, Token));
        Assert.Single(_calls);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Streams_official_content_to_unique_paths_after_transient_failure(bool withDigest)
    {
        const string cdn = "https://release-assets.githubusercontent.com/release/1?token=stub";
        var client = Client(request => _calls.Count == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : request.RequestUri!.Host == "github.com" ? Redirect(cdn) : Zip());
        var samples = new List<DownloadProgress>();
        var info = Candidate with { Digest = withDigest ? Digest : null };
        var first = await client.DownloadAsync(info, _root.FullName, new ProgressSink(samples.Add), Token);
        var second = await client.DownloadAsync(info, _root.FullName, null, Token);
        Assert.Equal(new[] { Asset, Asset, cdn, Asset, cdn }, _calls.Select(c => c.AbsoluteUri));
        Assert.True(Path.IsPathFullyQualified(first));
        Assert.Equal(Name, Path.GetFileName(first));
        Assert.NotEqual(Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        Assert.Equal(_zip, await File.ReadAllBytesAsync(first, Token));
        Assert.Equal(_zip, await File.ReadAllBytesAsync(second, Token));
        Assert.Equal(0L, samples.First().Received);
        Assert.Equal(_zip.LongLength, samples.Last().Total);
        Assert.Equal(_zip.LongLength, samples.Last().Received);
        Assert.True(samples.Last().BytesPerSecond > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Low_or_unknown_free_space_stops_before_download(bool known)
    {
        var client = Client(_ => Zip(), new Space(1, known));
        await Assert.ThrowsAsync<IOException>(() => client.DownloadAsync(Candidate, _root.FullName, null, Token));
        Assert.Empty(_calls);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("signature")]
    [InlineData("cancel")]
    public async Task Invalid_or_cancelled_download_cleans_only_new_files(string fault)
    {
        var personal = Path.Combine(_root.FullName, Name);
        await File.WriteAllTextAsync(personal, "keep", Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new ProgressSink(p => { if (p.Received > 0 && fault == "cancel") cancelled.Cancel(); });
        var client = Client(_ => fault == "signature"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[_zip.Length]) }
            : Zip());
        var info = Candidate with
        {
            Digest = fault == "hash" ? "sha256:" + new string('0', 64) : null,
            Size = _zip.LongLength + (fault == "length" ? 1 : 0),
        };
        Task<string> Run() => client.DownloadAsync(info, _root.FullName, progress, cancelled.Token);
        if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.Single(_calls);
        Assert.Equal(personal, Assert.Single(_root.EnumerateFileSystemInfos()).FullName);
        Assert.Equal("keep", await File.ReadAllTextAsync(personal, Token));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Chunked_download_must_match_declared_size_even_without_content_length(int delta)
    {
        var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new Chunks(_zip, false)) });
        var release = Candidate with { Size = _zip.LongLength + delta };
        Task<string> Start() => client.DownloadAsync(release, _root.FullName, null, Token);
        if (delta == 0)
            Assert.Equal(_zip, await File.ReadAllBytesAsync(await Start(), Token));
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(Start);
            Assert.Empty(_root.EnumerateFileSystemInfos());
        }
    }

    [Fact]
    public async Task Stalled_stream_is_aborted_and_retried_only_once()
    {
        var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new Chunks(_zip, true)) }, timeout: TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<TimeoutException>(() => client.DownloadAsync(Candidate, _root.FullName, null, Token));
        Assert.Equal(2, _calls.Count);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task Pre_cancelled_checks_and_downloads_never_start()
    {
        var cancelled = new CancellationToken(canceled: true);
        var client = Client(_ => Zip());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CheckAsync("3.5.1", cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DownloadAsync(Candidate, _root.FullName, null, cancelled));
        Assert.Empty(_calls);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task Caller_supplied_package_address_must_match_public_repository_before_network()
    {
        var client = Client(_ => Zip());
        var forged = Candidate with { PackageUrl = new Uri("https://example.invalid/" + Name) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DownloadAsync(forged, _root.FullName, null, Token));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Oversize_release_metadata_and_api_redirects_are_not_followed()
    {
        var oversized = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) });
        await Assert.ThrowsAsync<InvalidDataException>(() => oversized.CheckAsync("3.5.1", Token));
        var moved = Client(_ => Redirect("https://api.github.com/repos/another/repo/releases/latest"));
        await Assert.ThrowsAsync<InvalidDataException>(() => moved.CheckAsync("3.5.1", Token));
        Assert.Equal(2, _calls.Count);
        Assert.All(_calls, call => Assert.Equal(Api, call.AbsoluteUri));
    }

    [Fact]
    public async Task Download_creates_missing_cache_and_uses_release_without_digest()
    {
        var root = Path.Combine(_root.FullName, "cache", "app");
        var client = Client(_ => _calls.Count == 1 ? Feed(assets: [Package()]) : Zip());
        var release = await client.CheckAsync("3.5.1-rc.7", Token);
        Assert.NotNull(release);
        Assert.Null(release.Digest);
        var file = await client.DownloadAsync(release, root, null, Token);
        Assert.Equal(root, Path.GetDirectoryName(Path.GetDirectoryName(file)));
        Assert.Equal(_zip, await File.ReadAllBytesAsync(file, Token));
    }

    [Fact]
    public async Task Repeated_cdn_redirects_stop_without_creating_a_file()
    {
        var client = Client(_ => Redirect("https://objects.githubusercontent.com/loop"));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Candidate, _root.FullName, null, Token));
        Assert.Equal(5, _calls.Count);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }
}
