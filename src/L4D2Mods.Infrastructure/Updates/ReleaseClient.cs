using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Infrastructure.Updates;

public sealed record ReleaseInfo(string Version, string Notes, DateTimeOffset PublishedUtc,
    Uri Page, Uri? PackageUrl, long Size, string? Digest);

public sealed record DownloadProgress(long Received, long Total, double BytesPerSecond);

/// <summary>Anonymous access to the public stable release only. The installer verifies the signed package.</summary>
public sealed partial class ReleaseClient
{
    private const string Repo = "LOUISKADE/l4d2modmanager";
    private const string Releases = "https://github.com/" + Repo + "/releases/";
    private static readonly Uri Latest = new("https://api.github.com/repos/" + Repo + "/releases/latest");
    private const int MaxFeedBytes = 1024 * 1024;
    internal const long MaxPackageBytes = 512L * 1024 * 1024;
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, Credentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class FeedCache
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal ReleaseInfo? Value;
        internal EntityTagHeaderValue? ETag;
        internal DateTimeOffset Expires;
        internal long RetryAt;
    }

    private static readonly FeedCache SharedCache = new();
    private readonly FeedCache _cache;
    private readonly UpdateTarget _target;
    private readonly HttpClient _http;
    private readonly IDiskSpaceProbe _space;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _retryDelay;

    public ReleaseClient() : this(Shared) { }

    internal ReleaseClient(HttpClient http, IDiskSpaceProbe? space = null, TimeProvider? clock = null,
        TimeSpan? idleTimeout = null, TimeSpan? retryDelay = null, UpdateTarget? target = null)
    {
        _http = http;
        _target = target ?? UpdateTarget.Current;
        _cache = ReferenceEquals(http, Shared) ? SharedCache : new FeedCache();
        _space = space ?? DriveInfoDiskSpaceProbe.Instance;
        _clock = clock ?? TimeProvider.System;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(750);
    }

    // Require canonical, three-component versions. Only an installed RC may have a suffix.
    internal static Version? Stable(string text) =>
        Version.TryParse(text, out var value) && value.Build >= 0 && value.Revision == -1
        && value.ToString(3) == text ? value : null;

    internal static Version? Installed(string current, out bool rc)
    {
        rc = false;
        if (string.IsNullOrEmpty(current)) return null;
        int build = current.IndexOf('+');
        if (build >= 0)
        {
            if (build == current.Length - 1 || current[(build + 1)..].Any(c =>
                    !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '.')) return null;
            current = current[..build];
        }
        var marker = current.IndexOf("-rc.", StringComparison.Ordinal);
        if (marker < 0) return Stable(current);
        var number = current[(marker + 4)..];
        if (number.Length == 0 || number[0] == '0' || !number.All(char.IsAsciiDigit)) return null;
        rc = true;
        return Stable(current[..marker]);
    }

    public static bool IsNewerStable(string candidate, string current) =>
        Stable(candidate) is { } next && Installed(current, out var rc) is { } installed
        && (next > installed || (next == installed && rc));

    public async Task<ReleaseInfo?> CheckAsync(string currentVersion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Installed(currentVersion, out _) is null) throw new InvalidDataException("无法确认本机版本。");
        await _cache.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_clock.GetUtcNow() >= _cache.Expires)
            {
                await RetryAsync(async ct =>
                {
                    using var response = await SendAsync(Latest, check: true, ct).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotModified && _cache.ETag is not null)
                        return true;
                    RequireOk(response);
                    if (response.Content.Headers.ContentLength > MaxFeedBytes)
                        throw new InvalidDataException("版本信息过大。");
                    await response.Content.LoadIntoBufferAsync(MaxFeedBytes, ct).ConfigureAwait(false);
                    var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    _cache.Value = Parse(bytes);
                    _cache.ETag = response.Headers.ETag;
                    return true;
                }, TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
                _cache.Expires = _clock.GetUtcNow().AddMinutes(1);
            }
            token.ThrowIfCancellationRequested();
            return _cache.Value is { } release && IsNewerStable(release.Version, currentVersion) ? release : null;
        }
        finally { _cache.Gate.Release(); }
    }

    private ReleaseInfo? Parse(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var version = tag.StartsWith('v') ? tag[1..] : tag;
            if (Stable(version) is null) return null;
            var published = root.GetProperty("published_at").GetDateTimeOffset().ToUniversalTime();
            var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
            // Construct the browser link locally. Never open an arbitrary html_url from the response.
            var page = new Uri(Releases + "tag/" + tag);
            var release = new ReleaseInfo(version, notes, published, page, null, 0, null);
            if (!root.TryGetProperty("assets", out var assets)) return release;
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != _target.FileName(version)) continue;
                if (release.PackageUrl is not null) throw new InvalidDataException("正式更新包名称重复。");
                if (asset.TryGetProperty("state", out var state) && state.GetString() != "uploaded") continue;
                if (!Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url))
                    throw new InvalidDataException("更新包地址无效。");
                release = release with
                {
                    PackageUrl = url, Size = asset.GetProperty("size").GetInt64(),
                    Digest = asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null,
                };
                ValidatePackage(release);
            }
            return release;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or JsonException or FormatException)
        {
            throw new InvalidDataException("GitHub 返回的版本信息格式不正确。", ex);
        }
    }

    private void ValidatePackage(ReleaseInfo release)
    {
        if (Stable(release.Version) is null || release.Size is <= 0 or > MaxPackageBytes
            || release.PackageUrl is not { IsAbsoluteUri: true } url || release.Page is not { IsAbsoluteUri: true })
            throw new InvalidDataException("版本或更新包大小不合法。");
        var tag = release.Page.AbsoluteUri == Releases + "tag/v" + release.Version ? "v" + release.Version : release.Version;
        if (release.Page.AbsoluteUri != Releases + "tag/" + tag
            || !url.AbsoluteUri.StartsWith(Releases, StringComparison.OrdinalIgnoreCase)
            || url.AbsoluteUri[Releases.Length..] != $"download/{tag}/{_target.FileName(release.Version)}")
            throw new InvalidDataException("更新包不属于指定的公开仓库和版本。");
        if (release.Digest is { } digest && (digest.Length != 71 || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || !digest[7..].All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("GitHub 更新包摘要格式不正确。");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri initial, bool check, CancellationToken token)
    {
        var uri = initial;
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            token.ThrowIfCancellationRequested();
            if (_clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _cache.RetryAt))
                throw Limited();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("L4D2ModManager-Updater/1.0");
            request.Headers.Accept.ParseAdd(check ? "application/vnd.github+json" : "application/octet-stream");
            if (check && _cache.ETag is not null) request.Headers.IfNoneMatch.Add(_cache.ETag);
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
            headers.CancelAfter(_idleTimeout);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable &&
                    (response.Headers.RetryAfter is not null || response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
                    && values.Contains("0")))
            {
                using (response)
                {
                    var now = _clock.GetUtcNow();
                    var delay = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - now
                        ?? TimeSpan.FromMinutes(1);
                    if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
                        && long.TryParse(reset.FirstOrDefault(), out var seconds) && seconds is > 0 and <= 253402300799)
                    {
                        var until = DateTimeOffset.FromUnixTimeSeconds(seconds) - now;
                        if (until > delay) delay = until;
                    }
                    Interlocked.Exchange(ref _cache.RetryAt, now.AddSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600)).UtcTicks);
                }
                throw Limited();
            }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            using (response)
            {
                if (check || response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next)
                    || next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0
                    || next.Fragment.Length != 0 || next.Host is not
                        ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                    throw new InvalidDataException("拒绝非官方更新重定向。");
                uri = next;
            }
        }
        throw new InvalidDataException("更新重定向次数过多。");
    }

    private static HttpRequestException Limited() =>
        new("GitHub 请求已限速，请稍后重试。", null, HttpStatusCode.TooManyRequests);

    private static void RequireOk(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"GitHub HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    private async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> action, TimeSpan budget, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(budget);
        try
        {
            try { return await action(deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (!deadline.IsCancellationRequested &&
                ex is OperationCanceledException or HttpIOException or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout })
            {
                await Task.Delay(_retryDelay, deadline.Token).ConfigureAwait(false);
                return await action(deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("连接或下载更新超时。", ex);
        }
    }
}
