using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Prefetch;

public sealed record PrefetchProgress
{
    public required string WorkshopId { get; init; }
    public required string Title { get; init; }
    public required string Stage { get; init; }
    public long BytesDownloaded { get; init; }
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }

    public double Percent => TotalBytes > 0 ? Math.Min(100.0, BytesDownloaded * 100.0 / TotalBytes) : 0;
}

public sealed record PrefetchDownloadResult
{
    public required string WorkshopId { get; init; }
    public required bool Success { get; init; }
    public bool Downloaded { get; init; }
    public bool ConfigApplied { get; init; }
    public bool VersionMismatch { get; init; }
    public bool VersionUnverified { get; init; }
    public string? ActualSha256 { get; init; }
    public string? TargetVpkPath { get; init; }
    public string? TargetPreviewPath { get; init; }
    public long BytesWritten { get; init; }
    public DiskSpaceEstimate? DiskSpaceEstimate { get; init; }
    public string? Warning { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// P 通道（官方 Steam CDN 预下载器）：
/// 从 Valve 公开接口返回的 <c>file_url</c>（仅限 Valve 官方 CDN 域名）流式下载 L4D2 旧式工坊 VPK，
/// 校验文件大小、可选的预期 SHA-256 与 Source VPK 魔数/目录结构后，原子落盘到 <c>left4dead2\addons\workshop\&lt;id&gt;.vpk</c>，
/// 并可选通过 <see cref="AddonListApplier"/> 按声明启停状态安全登记到 <c>addonlist.txt</c>。
/// </summary>
public sealed class WorkshopPrefetcher
{
    /// <summary>单文件预下载默认硬上限（与联机包导入导出一致：8 GiB）。</summary>
    public const long DefaultMaxDownloadBytes = ModPackInspector.DefaultMaxTotalBytes;

    /// <summary>预览图下载硬上限（16 MiB），避免异常响应导致内存 OOM。</summary>
    public const long MaxPreviewImageBytes = 16L * 1024 * 1024;

    private readonly AddonListApplier _applier;
    private readonly HttpClient _http;
    private readonly bool _allowNonOfficialUrls;
    private readonly DiskSpaceEstimator _diskSpaceEstimator;
    private readonly long _maxDownloadBytes;

    public WorkshopPrefetcher(string? workDirectory = null)
        : this(workDirectory, DownloadHttp, allowNonOfficialUrls: false, diskSpaceProbe: null, safetyMarginBytes: null, maxDownloadBytes: null)
    {
    }

    public WorkshopPrefetcher(string? workDirectory, IDiskSpaceProbe? diskSpaceProbe, long? safetyMarginBytes = null)
        : this(workDirectory, DownloadHttp, allowNonOfficialUrls: false, diskSpaceProbe: diskSpaceProbe, safetyMarginBytes: safetyMarginBytes, maxDownloadBytes: null)
    {
    }

    internal WorkshopPrefetcher(string? workDirectory, HttpClient httpClient, bool allowNonOfficialUrls)
        : this(workDirectory, httpClient, allowNonOfficialUrls, diskSpaceProbe: null, safetyMarginBytes: null, maxDownloadBytes: null)
    {
    }

    internal WorkshopPrefetcher(
        string? workDirectory,
        HttpClient httpClient,
        bool allowNonOfficialUrls,
        IDiskSpaceProbe? diskSpaceProbe,
        long? safetyMarginBytes = null,
        long? maxDownloadBytes = null,
        Action<string>? beforeJournalFlush = null)
    {
        _applier = new AddonListApplier(workDirectory ?? AddonListApplier.DefaultWorkDirectory)
        {
            BeforeJournalFlush = beforeJournalFlush,
        };
        _http = httpClient;
        _allowNonOfficialUrls = allowNonOfficialUrls;
        _diskSpaceEstimator = new DiskSpaceEstimator(
            diskSpaceProbe,
            safetyMarginBytes ?? DiskSpaceEstimator.DefaultSafetyMarginBytes);
        _maxDownloadBytes = maxDownloadBytes is > 0 ? maxDownloadBytes.Value : DefaultMaxDownloadBytes;
    }

    internal Func<bool> GameStopped { get; init; } = SteamLocator.IsGameConfirmedStopped;

    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    private static HttpClient CreateDownloadClient()
    {
        var handler = new SocketsHttpHandler
        {
            // 重定向必须在每一跳重新做官方域名校验，不能交给 HttpClient 自动跟随。
            AllowAutoRedirect = false,
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
    }

    private static readonly byte[] VpkMagic = { 0x34, 0x12, 0xAA, 0x55 };

    public const string SharedLocalPrefix = "_share_";

    public static bool IsSharedLocalFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        return name.StartsWith(SharedLocalPrefix, StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PrefetchDownloadResult> DownloadAndInstallAsync(
        GameInstallation installation,
        WorkshopItemMetadata meta,
        bool enableInAddonList = true,
        bool requireGameStopped = true,
        IProgress<PrefetchProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? desiredEnabledState = null,
        string? expectedSha256 = null,
        long? expectedBytes = null,
        bool overwriteExisting = true,
        bool allowVersionMismatch = false,
        bool installAsLocalProxy = false,
        Func<bool>? isAccountCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(meta);
        // 工坊 ID 会直接拼进目标文件名；只接受规范十进制 ID，避免元数据/缓存被改写后逃逸出 workshop 目录。
        if (!ulong.TryParse(meta.WorkshopId?.Trim(), out var numericWorkshopId) || numericWorkshopId == 0)
        {
            return Fail(meta.WorkshopId ?? "(空)", "无效的创意工坊 ID，已拒绝下载。");
        }

        var wid = numericWorkshopId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        const string accountChanged = "Steam 账号已变化，已停止下载操作，请刷新后重试。";
        if (isAccountCurrent?.Invoke() == false) return Fail(wid, accountChanged);
        var title = meta.Title ?? wid;
        var versionUnverified = string.IsNullOrWhiteSpace(expectedSha256);

        if (requireGameStopped && !GameStopped())
        {
            return Fail(wid, "L4D2 正在运行，请先退出游戏再预下载安装。");
        }

        if (string.IsNullOrWhiteSpace(meta.FileUrl) || (!_allowNonOfficialUrls && !IsOfficialSteamCdnUrl(meta.FileUrl)))
        {
            return Fail(wid, "该条目未提供官方 Steam CDN 直链（可能是新版 UGC 或私密条目），需由游戏客户端拉取。");
        }

        var targetDir = installAsLocalProxy ? installation.AddonsRoot : installation.WorkshopAddonsRoot;
        var targetFileName = installAsLocalProxy ? $"{SharedLocalPrefix}{wid}.vpk" : $"{wid}.vpk";
        var addonKey = installAsLocalProxy ? targetFileName : $"workshop\\{wid}.vpk";
        var targetVpk = Path.Combine(targetDir, targetFileName);
        if (!overwriteExisting && File.Exists(targetVpk))
        {
            return Fail(wid, $"本地已存在 {targetFileName}，为保护现有文件未覆盖。");
        }

        var mayModifyConfig = desiredEnabledState.HasValue || enableInAddonList;
        var hasPreviewUrl = !string.IsNullOrWhiteSpace(meta.PreviewUrl) && (_allowNonOfficialUrls || IsOfficialSteamCdnUrl(meta.PreviewUrl));

        // 第一道空间门禁（发请求前）：依据元数据或清单声明大小校验目标卷、暂存卷与备份卷空间
        var preEstimatedDownloadBytes = Math.Max(meta.FileSize, expectedBytes ?? 0);
        if (preEstimatedDownloadBytes > _maxDownloadBytes)
        {
            return Fail(wid, $"条目声明大小（{DiskSpaceEstimator.FormatBytes(preEstimatedDownloadBytes)}）超过单次下载安全上限（{DiskSpaceEstimator.FormatBytes(_maxDownloadBytes)}），已拒绝下载。");
        }

        var lastSpaceEstimate = EvaluatePrefetchDiskSpace(installation, targetVpk, preEstimatedDownloadBytes, hasPreviewUrl, mayModifyConfig);
        if (!lastSpaceEstimate.HasSufficientSpace)
        {
            return Fail(wid, lastSpaceEstimate.InsufficientSpaceMessage ?? "磁盘空间不足，已中止预下载。", lastSpaceEstimate);
        }

        if (Redirected(installation.AddonsRoot) || Redirected(targetDir))
            return Fail(wid, "预下载目录已重定向，请先核对游戏库。");
        Directory.CreateDirectory(targetDir);
        var tempVpk = Path.Combine(targetDir, $".{wid}.{Guid.NewGuid():N}.dl.tmp");
        string? downloadIdentity = null;

        try
        {
            var before = LibraryStamp.Read(targetVpk);
            if (before is not null && !overwriteExisting)
                return Fail(wid, $"本地已存在 {targetFileName}，拒绝覆盖。");
            if (before is { Identity: null })
                return Fail(wid, "无法确认本地原件的身份，已取消覆盖。");
            progress?.Report(new PrefetchProgress
            {
                WorkshopId = wid,
                Title = title,
                Stage = "连接 Valve 官方 CDN…",
                TotalBytes = meta.FileSize,
            });

            using var response = await SendFollowingValidatedRedirectsAsync(
                meta.FileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (isAccountCurrent?.Invoke() == false) return Fail(wid, accountChanged);

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is long cl)
            {
                if (cl > _maxDownloadBytes)
                {
                    return Fail(wid, $"远端响应大小（{DiskSpaceEstimator.FormatBytes(cl)}）超过下载安全上限（{DiskSpaceEstimator.FormatBytes(_maxDownloadBytes)}），已中止。");
                }

                if (!allowVersionMismatch && expectedBytes is > 0 && cl != expectedBytes.Value)
                {
                    return new PrefetchDownloadResult
                    {
                        WorkshopId = wid,
                        Success = false,
                        Downloaded = false,
                        ConfigApplied = false,
                        VersionMismatch = true,
                        VersionUnverified = versionUnverified,
                        BytesWritten = 0,
                        DiskSpaceEstimate = lastSpaceEstimate,
                        Error = $"版本差异：分享清单声明 {expectedBytes.Value} 字节，工坊最新版 Content-Length 为 {cl} 字节；未下载且保留现有配置。",
                    };
                }

                // 第二道空间门禁（拿到 HTTP Content-Length 后、落盘前复核）
                if (cl > preEstimatedDownloadBytes)
                {
                    lastSpaceEstimate = EvaluatePrefetchDiskSpace(installation, targetVpk, cl, hasPreviewUrl, mayModifyConfig);
                    if (!lastSpaceEstimate.HasSufficientSpace)
                    {
                        return Fail(wid, lastSpaceEstimate.InsufficientSpaceMessage ?? "磁盘空间不足，已中止预下载。", lastSpaceEstimate);
                    }
                }
            }

            var totalBytes = contentLength ?? meta.FileSize;
            var sw = Stopwatch.StartNew();
            var lastReportMs = 0L;
            var written = 0L;
            string actualSha256;
            string? streamAbortError = null;
            var streamAbortVersionMismatch = false;

            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var netStream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fs = new FileStream(tempVpk, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
                {
                    downloadIdentity = LocalStagingService.IdentityOf(tempVpk);
                    var buffer = new byte[81920];
                    while (true)
                    {
                        var read = await netStream.ReadAsync(buffer, cancellationToken);
                        if (read <= 0) break;

                        var nextWritten = written + read;
                        if (!allowVersionMismatch && expectedBytes is > 0 && nextWritten > expectedBytes.Value)
                        {
                            streamAbortVersionMismatch = true;
                            streamAbortError = $"版本差异：工坊下载流超过分享清单声明大小（>{expectedBytes.Value} 字节），已立即中止并丢弃临时文件。";
                            break;
                        }

                        if (!allowVersionMismatch && meta.FileSize > 0 && nextWritten > meta.FileSize)
                        {
                            streamAbortError = $"下载流超过元数据声明大小（>{meta.FileSize} 字节），已立即中止并丢弃临时文件。";
                            break;
                        }

                        if (nextWritten > _maxDownloadBytes)
                        {
                            streamAbortError = $"下载流超过单文件安全上限（{DiskSpaceEstimator.FormatBytes(_maxDownloadBytes)}），已立即中止并丢弃临时文件。";
                            break;
                        }

                        await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        sha.AppendData(buffer, 0, read);
                        written = nextWritten;

                        var elapsedMs = sw.ElapsedMilliseconds;
                        if (elapsedMs - lastReportMs >= 120)
                        {
                            lastReportMs = elapsedMs;
                            progress?.Report(new PrefetchProgress
                            {
                                WorkshopId = wid,
                                Title = title,
                                Stage = "正在从 Steam CDN 预下载…",
                                BytesDownloaded = written,
                                TotalBytes = totalBytes,
                                BytesPerSecond = elapsedMs > 0 ? written * 1000.0 / elapsedMs : 0,
                            });
                        }
                    }
                }

                actualSha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            if (streamAbortError is not null)
            {
                if (streamAbortVersionMismatch)
                {
                    return new PrefetchDownloadResult
                    {
                        WorkshopId = wid,
                        Success = false,
                        Downloaded = false,
                        ConfigApplied = false,
                        VersionMismatch = true,
                        VersionUnverified = versionUnverified,
                        BytesWritten = written,
                        DiskSpaceEstimate = lastSpaceEstimate,
                        Error = streamAbortError,
                    };
                }

                return Fail(wid, streamAbortError, lastSpaceEstimate);
            }

            if (!allowVersionMismatch && meta.FileSize > 0 && written != meta.FileSize)
            {
                return Fail(wid, $"下载大小不符：期望 {meta.FileSize} 字节，实际 {written} 字节。");
            }

            // 校验分享清单声明的大小与 SHA-256（先核验临时文件再决定是否采用；用户显式选择「拉取工坊最新版」时放行）
            if (!allowVersionMismatch && expectedBytes is > 0 && written != expectedBytes.Value)
            {
                return new PrefetchDownloadResult
                {
                    WorkshopId = wid,
                    Success = false,
                    Downloaded = true,
                    ConfigApplied = false,
                    VersionMismatch = true,
                    VersionUnverified = versionUnverified,
                    ActualSha256 = actualSha256,
                    BytesWritten = written,
                    Error = $"版本差异：分享清单声明 {expectedBytes.Value} 字节，工坊最新版为 {written} 字节；已丢弃临时文件并保留现有配置。",
                };
            }

            var digestDiffers = !versionUnverified &&
                !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase);
            if (!allowVersionMismatch && digestDiffers)
            {
                return new PrefetchDownloadResult
                {
                    WorkshopId = wid,
                    Success = false,
                    Downloaded = true,
                    ConfigApplied = false,
                    VersionMismatch = true,
                    VersionUnverified = false,
                    ActualSha256 = actualSha256,
                    BytesWritten = written,
                    Error = $"版本差异：工坊最新版 SHA-256 与分享清单不符；已丢弃临时文件并保留现有文件与配置。",
                };
            }

            // Allowing a newer file is not proof it equals the shared revision.
            versionUnverified |= digestDiffers || (expectedBytes is > 0 && written != expectedBytes.Value);

            // 校验 Source VPK 魔数与目录可读性
            progress?.Report(new PrefetchProgress
            {
                WorkshopId = wid,
                Title = title,
                Stage = "校验 VPK 结构…",
                BytesDownloaded = written,
                TotalBytes = written,
            });

            if (downloadIdentity is null || LocalStagingService.IdentityOf(tempVpk) != downloadIdentity)
                throw new IOException("无法确认临时下载文件的身份，已保留现场，未安装。");
            if (!HasValidVpkHeader(tempVpk))
            {
                return Fail(wid, "下载内容不是标准未压缩 VPK（可能是旧式封装容器），已安全丢弃，请由游戏拉取。");
            }

            var vpkSummary = new ValvePakVpkReader().Read(tempVpk, cancellationToken);
            if (!vpkSummary.Succeeded)
            {
                return Fail(wid, $"VPK 目录校验失败：{vpkSummary.Error}");
            }

            if (LocalStagingService.IdentityOf(tempVpk) != downloadIdentity)
                throw new IOException("无法核对下载文件的身份，未安装。");
            var targetTime = meta.TimeUpdatedUtc is DateTimeOffset remote && remote > DateTimeOffset.UtcNow
                ? remote.UtcDateTime
                : DateTime.UtcNow;
            File.SetLastWriteTimeUtc(tempVpk, targetTime);

            cancellationToken.ThrowIfCancellationRequested();
            if (isAccountCurrent?.Invoke() == false) throw new IOException(accountChanged);
            if (requireGameStopped && !GameStopped())
                throw new IOException("游戏已启动或无法确认已退出，未安装下载的文件。");

            // Download outside the lock. Once verified, use the same durable parent,
            // rollback and child config journal as a local library import.
            var game = isAccountCurrent is null ? installation : installation.WithSessionCheck(() =>
            {
                installation.VerifySessionForWrite();
                return isAccountCurrent();
            });
            game.VerifySessionForWrite();
            AddonEditResult? edit = null;
            if (mayModifyConfig)
            {
                var current = new AddonListReader().Read(game.AddonListPath);
                if (!current.Exists || current.Problem is not null)
                    throw new IOException(current.Problem ?? "缺少 addonlist.txt，无法登记。");
                if (desiredEnabledState.HasValue || before is null && current.Find(addonKey) is null)
                    edit = new AddonListEditor().Compute(current,
                        new Dictionary<string, bool> { [addonKey] = desiredEnabledState ?? true });
            }

            using var transaction = new LibraryFileTransaction(game, _applier.WorkDirectory,
                LibraryOperation.Prefetch, requireGameStopped);
            var staged = transaction.Stage(targetVpk, path => File.Move(tempVpk, path), before);
            if (staged != new LibraryStamp(actualSha256.ToUpperInvariant(), downloadIdentity))
                throw new IOException("预下载暂存文件已变化，未安装。");
            try
            {
                transaction.Commit(edit, cancellationToken, applier: _applier);
            }
            catch (IOException ex) when (transaction.HasPendingRecovery || before is null && File.Exists(targetVpk))
            {
                return Fail(wid, $"自动恢复未完成，请在插件与诊断中核对 {targetFileName} 和清单。{ex.Message}");
            }
            var configApplied = edit is not null;

            var warning = transaction.CleanupWarning;
            string? targetPreview = null;
            if (!string.IsNullOrWhiteSpace(meta.PreviewUrl) && (_allowNonOfficialUrls || IsOfficialSteamCdnUrl(meta.PreviewUrl)))
            {
                var previewPath = Path.Combine(targetDir, Path.GetFileNameWithoutExtension(targetFileName) + ".jpg");
                try
                {
                    targetPreview = await TryDownloadPreviewAsync(meta.PreviewUrl, previewPath, cancellationToken, isAccountCurrent, requireGameStopped);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The VPK and configuration were already committed. Report them so
                    // the caller refreshes the library before stopping the batch.
                    warning = "已安装 MOD，预览图下载已取消。" + warning;
                }
            }

            return new PrefetchDownloadResult
            {
                WorkshopId = wid,
                Success = true,
                Downloaded = true,
                ConfigApplied = configApplied,
                VersionMismatch = false,
                VersionUnverified = versionUnverified,
                ActualSha256 = actualSha256,
                TargetVpkPath = targetVpk,
                TargetPreviewPath = targetPreview,
                Warning = warning,
                BytesWritten = written,
                DiskSpaceEstimate = lastSpaceEstimate,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(wid, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (downloadIdentity is not null && LocalStagingService.IdentityOf(tempVpk) == downloadIdentity)
                TryDelete(tempVpk);
        }
    }

    private static bool Redirected(string path) =>
        Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    public static bool IsOfficialSteamCdnUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        // 官方 CDN 一律使用 HTTPS；拒绝明文 HTTP，避免下载链路被降级替换。
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host.EndsWith(".steamusercontent.com", StringComparison.Ordinal)
               || host.EndsWith(".steamstatic.com", StringComparison.Ordinal)
               || host is "steamuserimages-a.akamaihd.net" or "steamcdn-a.akamaihd.net" or "steamcommunity-a.akamaihd.net"
               || host == "steamusercontent.com";
    }

    private static bool HasValidVpkHeader(string filePath)
    {
        Span<byte> header = stackalloc byte[4];
        using var fs = File.OpenRead(filePath);
        if (fs.Read(header) < 4) return false;
        return header.SequenceEqual(VpkMagic);
    }

    private DiskSpaceEstimate EvaluatePrefetchDiskSpace(
        GameInstallation installation,
        string targetVpkPath,
        long downloadBytes,
        bool hasPreviewUrl,
        bool mayModifyConfig)
    {
        var demands = new List<DiskSpaceDemand>();
        var effectiveDownload = Math.Max(0L, downloadBytes);
        if (effectiveDownload > 0)
        {
            demands.Add(new DiskSpaceDemand
            {
                Path = targetVpkPath,
                Role = DiskSpaceRole.Target,
                Bytes = effectiveDownload,
                Label = "工坊 VPK 目标与暂存下载",
            });
        }

        if (hasPreviewUrl)
        {
            demands.Add(new DiskSpaceDemand
            {
                Path = targetVpkPath,
                Role = DiskSpaceRole.Staging,
                Bytes = 1024L * 1024,
                Label = "预览图暂存预留",
            });
        }

        if (mayModifyConfig)
        {
            long addonListBytes = 4096;
            try
            {
                if (File.Exists(installation.AddonListPath))
                {
                    addonListBytes = Math.Max(4096, new FileInfo(installation.AddonListPath).Length);
                }
            }
            catch
            {
            }

            demands.Add(new DiskSpaceDemand
            {
                Path = installation.AddonListPath,
                Role = DiskSpaceRole.Staging,
                Bytes = DiskSpaceEstimator.SaturatingAdd(addonListBytes, 1024),
                Label = "addonlist.txt 原子暂存",
            });
            demands.Add(new DiskSpaceDemand
            {
                Path = _applier.WorkDirectory,
                Role = DiskSpaceRole.Backup,
                Bytes = DiskSpaceEstimator.SaturatingAdd(addonListBytes, 16L * 1024),
                Label = "addonlist.txt 备份快照与日志",
            });
        }

        return _diskSpaceEstimator.Evaluate(demands);
    }

    private async Task<string?> TryDownloadPreviewAsync(string url, string targetPath, CancellationToken ct, Func<bool>? isAccountCurrent, bool requireGameStopped)
    {
        var temp = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var resp = await SendFollowingValidatedRedirectsAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > MaxPreviewImageBytes)
            {
                return null;
            }

            long total = 0;
            var exceeded = false;
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, useAsync: true))
            {
                var buffer = new byte[32768];
                while (true)
                {
                    var read = await netStream.ReadAsync(buffer, ct);
                    if (read <= 0) break;
                    total += read;
                    if (total > MaxPreviewImageBytes)
                    {
                        exceeded = true;
                        break;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            if (exceeded || total == 0)
            {
                TryDelete(temp);
                return null;
            }

            ct.ThrowIfCancellationRequested();
            if (isAccountCurrent?.Invoke() == false) throw new IOException("Steam 账号已变化，已停止写入预览图。");
            if (requireGameStopped && !GameStopped()) throw new IOException("无法确认游戏已退出，未写入预览图。");
            if (Redirected(Path.GetDirectoryName(targetPath)!) || File.Exists(targetPath)
                && File.GetAttributes(targetPath).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("预览图位置已重定向。");
            File.Move(temp, targetPath, overwrite: true);
            return targetPath;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(temp);
            throw;
        }
        catch
        {
            TryDelete(temp);
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendFollowingValidatedRedirectsAsync(
        string url,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        const int maxRedirects = 5;
        var current = url;
        for (var hop = 0; hop <= maxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await _http.SendAsync(request, completionOption, ct);
            var isRedirect = (int)response.StatusCode is 301 or 302 or 303 or 307 or 308;
            if (!isRedirect)
            {
                return response;
            }

            var location = response.Headers.Location;
            if (location is null)
            {
                return response;
            }

            var next = location.IsAbsoluteUri
                ? location.ToString()
                : new Uri(new Uri(current), location).ToString();
            response.Dispose();

            if (!_allowNonOfficialUrls && !IsOfficialSteamCdnUrl(next))
            {
                throw new IOException($"下载地址重定向到了非官方域名（{next}），已拒绝继续下载。");
            }

            current = next;
        }

        throw new IOException("下载地址重定向次数过多，已中止。");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static PrefetchDownloadResult Fail(string wid, string error, DiskSpaceEstimate? diskSpaceEstimate = null) => new()
    {
        WorkshopId = wid,
        Success = false,
        DiskSpaceEstimate = diskSpaceEstimate,
        Error = error,
    };
}
