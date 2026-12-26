using System.Diagnostics;
using System.Globalization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Prefetch;
using Steamworks;

namespace L4D2Mods.Infrastructure.Steam;

public sealed record UnsubscribeCallOutcome
{
    public required bool Succeeded { get; init; }
    public string? Error { get; init; }
}

/// <summary>Steamworks UGC 退订客户端抽象（便于真实 Steamworks 与单元测试切换）。</summary>
public interface ISteamUgcClient
{
    bool TryInit(uint appId, out string? error);
    ulong? GetCurrentUserSteamId64();
    Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct);
    Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(new UnsubscribeCallOutcome { Succeeded = false, Error = "当前 Steamworks 客户端未实现订阅接口。" });
    uint GetItemState(ulong workshopId);
    void PumpCallbacks();
    void Shutdown();
}

/// <summary>基于官方 Steamworks.NET (steam_api64.dll) 的真实 UGC 客户端。</summary>
public sealed class SteamworksNetUgcClient : ISteamUgcClient
{
    private bool _initialized;

    public bool TryInit(uint appId, out string? error)
    {
        error = null;
        try
        {
            System.Environment.SetEnvironmentVariable("SteamAppId", appId.ToString());
            System.Environment.SetEnvironmentVariable("SteamGameId", appId.ToString());

            if (!SteamAPI.IsSteamRunning())
            {
                error = "未检测到正在运行的 Steam 客户端。请先启动并登录 Steam 后再执行云端退订。";
                return false;
            }

            if (!SteamAPI.Init())
            {
                error = "Steamworks 初始化失败（请确认 Steam 客户端已登录且未在启动 L4D2）。";
                return false;
            }

            _initialized = true;
            return true;
        }
        catch (DllNotFoundException ex)
        {
            error = $"缺少 steam_api64.dll 运行库：{ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Steamworks 初始化异常：{ex.Message}";
            return false;
        }
    }

    public ulong? GetCurrentUserSteamId64()
    {
        if (!_initialized) return null;
        try
        {
            var id = SteamUser.GetSteamID().m_SteamID;
            return id > 76561197960265728UL ? id : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct)
    {
        if (!_initialized)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = "Steamworks 尚未初始化。" };
        }

        var tcs = new TaskCompletionSource<RemoteStorageUnsubscribePublishedFileResult_t>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callResult = CallResult<RemoteStorageUnsubscribePublishedFileResult_t>.Create((res, ioFailure) =>
        {
            if (ioFailure)
            {
                tcs.TrySetException(new IOException("Steamworks IPC 通信失败（ioFailure=true）。"));
            }
            else
            {
                tcs.TrySetResult(res);
            }
        });

        var handle = SteamUGC.UnsubscribeItem(new PublishedFileId_t(workshopId));
        if (handle == SteamAPICall_t.Invalid)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = "SteamUGC.UnsubscribeItem 返回无效调用句柄。" };
        }

        callResult.Set(handle);
        var sw = Stopwatch.StartNew();

        while (!tcs.Task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            SteamAPI.RunCallbacks();
            if (sw.Elapsed >= timeout)
            {
                return new UnsubscribeCallOutcome { Succeeded = false, Error = $"等待 Steam 云端退订确认超时（>{timeout.TotalSeconds:F0} 秒），未删除任何本地文件。" };
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        try
        {
            var result = await tcs.Task.ConfigureAwait(false);
            if (result.m_eResult == EResult.k_EResultOK)
            {
                return new UnsubscribeCallOutcome { Succeeded = true };
            }

            return new UnsubscribeCallOutcome
            {
                Succeeded = false,
                Error = $"Steam 服务器返回退订失败：{result.m_eResult}（未删除任何本地文件）。",
            };
        }
        catch (Exception ex)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = ex.Message };
        }
    }

    public async Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct)
    {
        if (!_initialized)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = "Steamworks 尚未初始化。" };
        }

        var tcs = new TaskCompletionSource<RemoteStorageSubscribePublishedFileResult_t>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callResult = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((res, ioFailure) =>
        {
            if (ioFailure)
            {
                tcs.TrySetException(new IOException("Steamworks IPC 通信失败（ioFailure=true）。"));
            }
            else
            {
                tcs.TrySetResult(res);
            }
        });

        var handle = SteamUGC.SubscribeItem(new PublishedFileId_t(workshopId));
        if (handle == SteamAPICall_t.Invalid)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = "SteamUGC.SubscribeItem 返回无效调用句柄。" };
        }

        callResult.Set(handle);
        var sw = Stopwatch.StartNew();

        while (!tcs.Task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            SteamAPI.RunCallbacks();
            if (sw.Elapsed >= timeout)
            {
                return new UnsubscribeCallOutcome { Succeeded = false, Error = $"等待 Steam 云端订阅确认超时（>{timeout.TotalSeconds:F0} 秒）。" };
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        try
        {
            var result = await tcs.Task.ConfigureAwait(false);
            if (result.m_eResult == EResult.k_EResultOK)
            {
                return new UnsubscribeCallOutcome { Succeeded = true };
            }

            return new UnsubscribeCallOutcome
            {
                Succeeded = false,
                Error = $"Steam 服务器返回订阅失败：{result.m_eResult}。",
            };
        }
        catch (Exception ex)
        {
            return new UnsubscribeCallOutcome { Succeeded = false, Error = ex.Message };
        }
    }

    public uint GetItemState(ulong workshopId)
    {
        if (!_initialized) return 0;
        return SteamUGC.GetItemState(new PublishedFileId_t(workshopId));
    }

    public void PumpCallbacks()
    {
        if (_initialized) SteamAPI.RunCallbacks();
    }

    public void Shutdown()
    {
        if (!_initialized) return;
        try { SteamAPI.Shutdown(); } catch { }
        _initialized = false;
    }
}

public sealed record WorkshopBatchSubscribeResult
{
    public required bool Success { get; init; }
    public int RequestedCount { get; init; }
    public int SubscribedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<string> FailedDetails { get; init; } = Array.Empty<string>();
    public string? Message { get; init; }
    public string? Error { get; init; }
}

public sealed record WorkshopUnsubscribeResult
{
    public required bool Success { get; init; }
    public required bool CloudConfirmed { get; init; }
    public required bool ItemStateCleared { get; init; }
    public required bool VdfConfirmedClean { get; init; }
    public required bool AddonListDisabled { get; init; }
    public required bool LocalFilesDeleted { get; init; }
    public required bool DeferredLocalCleanup { get; init; }
    public string CloudStatus { get; init; } = string.Empty;
    public string AddonListStatus { get; init; } = string.Empty;
    public string LocalCleanupStatus { get; init; } = string.Empty;
    public string? Message { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 严格三阶段强确认 Steam 创意工坊退订器（杜绝过早删文件导致 Steam 误判缺文件重新拉取）：
/// - 阶段 1：调用官方 ISteamUGC::UnsubscribeItem，阻塞等待云端回调 k_EResultOK；失败或超时立刻中止，不动本地文件；
/// - 阶段 2：必须同时确认：
///   (2A) Steamworks 内存中 Subscribed / Downloading / DownloadPending 位均明确清零（超时未清零则拒绝删本地文件）；
///   (2B) 正确账号（绝不回退其他账号）的 550_subscriptions.vdf 存在、可读、解析无错，且明确不含目标 ID；
/// - 阶段 3：先停用 addonlist.txt（停用失败则保留本地文件并报具体原因），全部确认后才删除本地 .vpk 与 .jpg。
/// </summary>
public sealed class SteamWorkshopUnsubscriber
{
    private const uint L4D2AppId = 550;
    private const uint ItemStateSubscribed = 1;
    private const uint ItemStateDownloading = 16;
    private const uint ItemStateDownloadPending = 32;

    private readonly ISteamUgcClient _ugcClient;
    private readonly SteamSubscriptionReader _subscriptionReader;
    private readonly string _workRoot;
    private readonly TimeSpan _cloudTimeout;
    private readonly TimeSpan _itemStateTimeout;
    private readonly TimeSpan _vdfSettleTimeout;
    private readonly TimeSpan _postVdfDelay;

    public SteamWorkshopUnsubscriber(
        ISteamUgcClient? ugcClient = null,
        SteamSubscriptionReader? subscriptionReader = null,
        string? workRoot = null,
        TimeSpan? cloudTimeout = null,
        TimeSpan? itemStateTimeout = null,
        TimeSpan? vdfSettleTimeout = null,
        TimeSpan? postVdfDelay = null)
    {
        _ugcClient = ugcClient ?? new SteamworksNetUgcClient();
        _subscriptionReader = subscriptionReader ?? new SteamSubscriptionReader();
        _workRoot = workRoot ?? AddonListApplier.DefaultWorkDirectory;
        _cloudTimeout = cloudTimeout ?? TimeSpan.FromSeconds(15);
        _itemStateTimeout = itemStateTimeout ?? TimeSpan.FromSeconds(4);
        _vdfSettleTimeout = vdfSettleTimeout ?? TimeSpan.FromSeconds(6);
        _postVdfDelay = postVdfDelay ?? TimeSpan.FromMilliseconds(350);
    }

    /// <summary>通过官方 Steamworks ISteamUGC::SubscribeItem 批量订阅好友分享的缺失工坊 MOD。</summary>
    public async Task<WorkshopBatchSubscribeResult> SubscribeBatchAsync(
        IReadOnlyList<string> workshopIds,
        bool requireGameStopped = true,
        IProgress<(int Done, int Total, string CurrentId)>? progress = null,
        CancellationToken ct = default)
    {
        var parsedIds = new List<(string Text, ulong Id)>();
        foreach (var raw in workshopIds ?? Array.Empty<string>())
        {
            if (ulong.TryParse(raw?.Trim(), out var id) && id > 0)
            {
                parsedIds.Add((id.ToString(CultureInfo.InvariantCulture), id));
            }
        }

        parsedIds = parsedIds.DistinctBy(x => x.Id).ToList();
        if (parsedIds.Count == 0)
        {
            return new WorkshopBatchSubscribeResult
            {
                Success = false,
                Error = "没有有效的创意工坊 ID 可订阅。",
            };
        }

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return new WorkshopBatchSubscribeResult
            {
                Success = false,
                RequestedCount = parsedIds.Count,
                Error = "L4D2 正在运行，请先退出游戏后再批量订阅工坊 MOD。",
            };
        }

        var lockPath = Path.Combine(_workRoot, "workshop_unsubscribe.lock");
        using var writeLock = WriteLock.TryAcquire(lockPath, "subscribe-batch");
        if (!writeLock.IsHeld)
        {
            return new WorkshopBatchSubscribeResult
            {
                Success = false,
                RequestedCount = parsedIds.Count,
                Error = "另一个 Steam 订阅/退订操作正在进行，请稍候。",
            };
        }

        if (!_ugcClient.TryInit(L4D2AppId, out var initErr))
        {
            return new WorkshopBatchSubscribeResult
            {
                Success = false,
                RequestedCount = parsedIds.Count,
                Error = initErr ?? "无法连接 Steam 客户端。",
            };
        }

        var ok = 0;
        var failed = new List<string>();
        try
        {
            for (var i = 0; i < parsedIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (text, id) = parsedIds[i];
                progress?.Report((i, parsedIds.Count, text));
                var outcome = await _ugcClient.SubscribeAndAwaitAsync(id, _cloudTimeout, ct).ConfigureAwait(false);
                if (outcome.Succeeded)
                {
                    ok++;
                }
                else
                {
                    failed.Add($"#{text}: {outcome.Error ?? "订阅失败"}");
                }
            }

            progress?.Report((parsedIds.Count, parsedIds.Count, string.Empty));
        }
        finally
        {
            _ugcClient.Shutdown();
        }

        return new WorkshopBatchSubscribeResult
        {
            Success = ok > 0 && failed.Count == 0,
            RequestedCount = parsedIds.Count,
            SubscribedCount = ok,
            FailedCount = failed.Count,
            FailedDetails = failed,
            Message = failed.Count == 0
                ? $"已通过 Steamworks 成功订阅全部 {ok} 项工坊 MOD，Steam 客户端将同步管理其更新。"
                : $"已订阅 {ok}/{parsedIds.Count} 项，失败 {failed.Count} 项：{string.Join("；", failed.Take(3))}",
            Error = ok == 0 ? (failed.FirstOrDefault() ?? "批量订阅失败。") : null,
        };
    }

    public async Task<WorkshopUnsubscribeResult> UnsubscribeAndCleanAsync(
        GameInstallation installation,
        string workshopIdText,
        string? steamRoot = null,
        AccountScope? account = null,
        bool requireGameStopped = true,
        CancellationToken ct = default)
    {
        if (!ulong.TryParse(workshopIdText?.Trim(), out var workshopId) || workshopId == 0)
        {
            return Fail("无效的创意工坊 ID。");
        }

        // 校验 VDF 与 addonlist 时必须使用与删除路径相同的规范十进制字符串。
        // 否则 "0555001"/"+555001" 会通过解析、按 555001 删除文件，却拿原始字符串去查 VDF/addonlist，绕过门禁。
        if (ct.IsCancellationRequested) return Fail("操作已取消，未调用 Steam。");
        var canonicalWorkshopId = workshopId.ToString(CultureInfo.InvariantCulture);

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return Fail("L4D2 正在运行，请先退出游戏后再退订工坊 MOD。");
        }

        var lockPath = Path.Combine(_workRoot, "workshop_unsubscribe.lock");
        using var writeLock = WriteLock.TryAcquire(lockPath, "unsubscribe");
        if (!writeLock.IsHeld)
        {
            return Fail("另一个退订操作正在进行中，请稍候。");
        }

        // ==================== 阶段 1：官方 Steamworks 云端退订并等待 k_EResultOK ====================
        if (!_ugcClient.TryInit(L4D2AppId, out var initErr))
        {
            return Fail(initErr ?? "无法连接 Steam 客户端。");
        }

        var cloudConfirmed = false;
        bool itemStateCleared = false;
        uint lastItemState = 0;
        AccountScope? effectiveAccount = account;

        try
        {
            // Steamworks 实时会话返回的 SteamID64 置信度最高，始终优先于 loginusers.vdf 历史猜测
            var liveSid64 = _ugcClient.GetCurrentUserSteamId64();
            if (liveSid64 is ulong sid)
            {
                effectiveAccount = new AccountScope { SteamId64 = sid.ToString(), Confidence = AccountConfidence.High, Evidence = "steamworks-live" };
            }

            var cloudRes = await _ugcClient.UnsubscribeAndAwaitAsync(workshopId, _cloudTimeout, ct).ConfigureAwait(false);
            if (!cloudRes.Succeeded)
            {
                return Fail(cloudRes.Error ?? "Steam 云端退订未确认成功，已保留本地文件。");
            }

            // 阶段 2A：必须明确观察到 Subscribed / Downloading / DownloadPending 状态位全部清零
            cloudConfirmed = true;
            var stateSw = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _ugcClient.PumpCallbacks();
                lastItemState = _ugcClient.GetItemState(workshopId);
                var stillActive = (lastItemState & (ItemStateSubscribed | ItemStateDownloading | ItemStateDownloadPending)) != 0;
                if (!stillActive)
                {
                    itemStateCleared = true;
                    break;
                }

                if (stateSw.Elapsed >= _itemStateTimeout)
                {
                    break;
                }

                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return new WorkshopUnsubscribeResult
            {
                Success = false,
                CloudConfirmed = cloudConfirmed,
                ItemStateCleared = false,
                VdfConfirmedClean = false,
                AddonListDisabled = false,
                LocalFilesDeleted = false,
                DeferredLocalCleanup = true,
                CloudStatus = cloudConfirmed ? "云端已确认退订，本地清理已取消" : "操作已取消（请检查 Steam 订阅状态）",
                AddonListStatus = "未修改",
                LocalCleanupStatus = "已保留本地 VPK 与预览图",
                Error = "退订操作已取消，未删除任何本地文件。",
            };
        }
        finally
        {
            _ugcClient.Shutdown();
        }

        var cloudStatus = $"云端已确认退订 #{workshopId}（请勿重复点击退订）";

        // ==================== 阶段 2B：严格校验当前精确账号的 550_subscriptions.vdf ====================
        var resolvedSteamRoot = string.IsNullOrWhiteSpace(steamRoot) ? installation.SteamLibraryRoot : steamRoot;
        var vdfConfirmedClean = false;
        string vdfReason;
        try
        {
            (vdfConfirmedClean, vdfReason) = await WaitForExactAccountVdfRemovalAsync(
                resolvedSteamRoot, effectiveAccount, canonicalWorkshopId, ct).ConfigureAwait(false);
            if (itemStateCleared && vdfConfirmedClean && _postVdfDelay > TimeSpan.Zero)
            {
                await Task.Delay(_postVdfDelay, ct).ConfigureAwait(false);
                // Steam 可能在等待期间重写缓存或恢复订阅，落盘前重新核对。
                var latest = _subscriptionReader.ReadForExactAccount(resolvedSteamRoot, effectiveAccount!);
                vdfConfirmedClean = latest.Found && string.IsNullOrEmpty(latest.Problem)
                    && !latest.Items.Any(i => i.WorkshopId == canonicalWorkshopId);
                if (!vdfConfirmedClean) vdfReason = "等待期间 Steam 订阅状态发生变化，已保留文件。";
            }
        }
        catch (OperationCanceledException)
        {
            vdfConfirmedClean = false;
            vdfReason = "等待本地订阅状态时已取消。";
        }

        var canChange = itemStateCleared && vdfConfirmedClean && !ct.IsCancellationRequested
            && !(requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"));
        var (addonDisabled, addonStatus) = canChange
            ? DisableInAddonList(installation, canonicalWorkshopId, requireGameStopped)
            : (false, "未满足清理条件，配置未更改");

        if (!itemStateCleared || !vdfConfirmedClean || !addonDisabled)
        {
            var reasons = new List<string>();
            if (!itemStateCleared)
            {
                reasons.Add($"Steam 客户端内存状态仍未清除（state=0x{lastItemState:X}）");
            }
            if (!vdfConfirmedClean)
            {
                reasons.Add(vdfReason);
            }
            if (!addonDisabled)
            {
                reasons.Add($"addonlist.txt 停用失败（{addonStatus}）");
            }

            var combinedReason = string.Join("；", reasons);
            return new WorkshopUnsubscribeResult
            {
                Success = false,
                CloudConfirmed = true,
                ItemStateCleared = itemStateCleared,
                VdfConfirmedClean = vdfConfirmedClean,
                AddonListDisabled = addonDisabled,
                LocalFilesDeleted = false,
                DeferredLocalCleanup = true,
                CloudStatus = cloudStatus,
                AddonListStatus = addonStatus,
                LocalCleanupStatus = $"已保守保留本地 VPK 与预览图（原因：{combinedReason}）",
                Message = $"{cloudStatus}。配置状态：{addonStatus}。为杜绝误删触发 Steam 重新拉取，已保留本地 VPK（{combinedReason}）。",
                Error = combinedReason,
            };
        }


        // ==================== 阶段 3：全部屏障确认通过，安全删除本地单文件或拆卷 VPK 与预览图 ====================
        var deletedAny = false;

        try
        {
            if (ct.IsCancellationRequested || (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2")))
                throw new IOException("操作已取消或游戏已经启动，已保留本地文件。");
            if (Directory.Exists(installation.WorkshopAddonsRoot))
            {
                // 精确匹配 <id>.vpk / <id>_dir.vpk / <id>_NNN.vpk，绝不按前缀误删兄弟工坊 ID
                var matchingVpks = Directory.EnumerateFiles(installation.WorkshopAddonsRoot, $"{canonicalWorkshopId}*.vpk", SearchOption.TopDirectoryOnly)
                    .Where(path => PrefetchInspector.IsExactWorkshopVpkFileName(Path.GetFileName(path), canonicalWorkshopId))
                    .ToList();

                foreach (var vpkPath in matchingVpks)
                {
                    if (File.Exists(vpkPath))
                    {
                        File.Delete(vpkPath);
                        deletedAny = true;
                    }
                }

                foreach (var previewName in new[] { $"{canonicalWorkshopId}.jpg", $"{canonicalWorkshopId}_dir.jpg" })
                {
                    var previewPath = Path.Combine(installation.WorkshopAddonsRoot, previewName);
                    if (File.Exists(previewPath))
                    {
                        File.Delete(previewPath);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new WorkshopUnsubscribeResult
            {
                Success = false,
                CloudConfirmed = true,
                ItemStateCleared = true,
                VdfConfirmedClean = true,
                AddonListDisabled = true,
                LocalFilesDeleted = false,
                DeferredLocalCleanup = true,
                CloudStatus = cloudStatus,
                AddonListStatus = addonStatus,
                LocalCleanupStatus = $"本地文件删除失败：{ex.Message}",
                Error = $"{cloudStatus}；配置已停用，但删除本地文件失败（可能被占用）：{ex.Message}",
            };
        }

        return new WorkshopUnsubscribeResult
        {
            Success = true,
            CloudConfirmed = true,
            ItemStateCleared = true,
            VdfConfirmedClean = true,
            AddonListDisabled = true,
            LocalFilesDeleted = deletedAny,
            DeferredLocalCleanup = false,
            CloudStatus = cloudStatus,
            AddonListStatus = addonStatus,
            LocalCleanupStatus = deletedAny ? "已安全删除本地 VPK 与预览图" : "本地无残留 VPK 文件",
            Message = $"已完成三阶段确认退订 #{workshopId}：云端已退订、Steam 状态与当前账号 VDF 均已确认清除、配置已停用且本地文件已清理。",
        };
    }

    private async Task<(bool ConfirmedClean, string Reason)> WaitForExactAccountVdfRemovalAsync(
        string? steamRoot,
        AccountScope? account,
        string workshopId,
        CancellationToken ct)
    {
        if (account is null || !account.IsKnown)
        {
            return (false, "当前 Steam 账号不明确，无法核对对应账号的 550_subscriptions.vdf");
        }

        var sw = Stopwatch.StartNew();
        string lastProblem = "等待 550_subscriptions.vdf 刷新超时";

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var snap = _subscriptionReader.ReadForExactAccount(steamRoot, account);
            if (snap.Found && string.IsNullOrEmpty(snap.Problem))
            {
                var stillPresent = snap.Items.Any(i => string.Equals(i.WorkshopId, workshopId, StringComparison.Ordinal));
                if (!stillPresent)
                {
                    return (true, "当前账号 550_subscriptions.vdf 已确认不含目标 ID");
                }

                lastProblem = $"当前账号 550_subscriptions.vdf 仍包含 #{workshopId}（Steam 本地缓存尚未刷新）";
            }
            else
            {
                lastProblem = snap.Problem ?? "当前账号 550_subscriptions.vdf 缺失或无法解析";
            }

            if (sw.Elapsed >= _vdfSettleTimeout)
            {
                return (false, lastProblem);
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    private (bool Success, string Status) DisableInAddonList(GameInstallation installation, string workshopId, bool requireGameStopped)
    {
        try
        {
            var reader = new AddonListReader();
            var doc = reader.Read(installation.AddonListPath);
            if (!doc.Exists || doc.Problem is not null)
            {
                return (false, doc.Problem ?? "缺少或无法读取 addonlist.txt");
            }

            // 同时兼容单文件 workshop\<id>.vpk 与拆卷 workshop\<id>_dir.vpk
            var candidateKeys = new[]
            {
                $@"workshop\{workshopId}.vpk",
                $@"workshop\{workshopId}_dir.vpk",
            };

            var toDisable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var anyListed = false;
            foreach (var key in candidateKeys)
            {
                var existing = doc.Find(key);
                if (existing is null) continue;
                anyListed = true;
                if (existing.Enabled)
                {
                    toDisable[existing.Key] = false;
                }
            }

            if (toDisable.Count == 0)
            {
                return (true, anyListed ? "addonlist.txt 已为停用状态" : "addonlist.txt 中未列出（无需停用）");
            }

            var edit = new AddonListEditor().Compute(doc, toDisable);
            if (!edit.Changed)
            {
                return (true, "addonlist.txt 无需修改");
            }

            var res = new AddonListApplier(_workRoot).Apply(installation, edit, requireGameStopped);
            if (!res.Success)
            {
                return (false, res.Error ?? "写入 addonlist.txt 失败");
            }

            var verify = reader.Read(installation.AddonListPath);
            foreach (var key in toDisable.Keys)
            {
                if (verify.Find(key)?.Enabled == true)
                {
                    return (false, $"写入后校验发现条目 {key} 仍处于启用状态");
                }
            }

            return (true, "addonlist.txt 已安全停用");
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static WorkshopUnsubscribeResult Fail(string error) => new()
    {
        Success = false,
        CloudConfirmed = false,
        ItemStateCleared = false,
        VdfConfirmedClean = false,
        AddonListDisabled = false,
        LocalFilesDeleted = false,
        DeferredLocalCleanup = false,
        CloudStatus = $"未完成：{error}",
        AddonListStatus = "未修改",
        LocalCleanupStatus = "未删除本地文件",
        Error = error,
    };
}
