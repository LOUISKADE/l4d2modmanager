using System.Diagnostics;
using System.Globalization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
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

    private static int _clientInUse;

    public bool TryInit(uint appId, out string? error)
    {
        error = null;
        if (Interlocked.CompareExchange(ref _clientInUse, 1, 0) != 0)
        {
            error = "Steam 正在处理另一项请求，请稍后再试。";
            return false;
        }

        var oldApp = System.Environment.GetEnvironmentVariable("SteamAppId");
        var oldGame = System.Environment.GetEnvironmentVariable("SteamGameId");
        var success = false;
        try
        {
            if (!SteamAPI.IsSteamRunning())
            {
                error = "请先启动 Steam 并登录，再操作创意工坊订阅。";
                return false;
            }
            var id = appId.ToString(CultureInfo.InvariantCulture);
            System.Environment.SetEnvironmentVariable("SteamAppId", id);
            System.Environment.SetEnvironmentVariable("SteamGameId", id);
            if (!SteamAPI.Init())
            {
                error = "无法初始化 Steamworks，请确认客户端已登录且可使用此游戏。";
                return false;
            }
            _initialized = true;
            if (SteamUtils.GetAppID().m_AppId != appId || !SteamUser.BLoggedOn() ||
                !SteamApps.BIsSubscribedApp(new AppId_t(appId)))
            {
                error = "Steam 当前会话离线、游戏不匹配或没有游戏使用权。未更改订阅。";
                return false;
            }
            success = true;
            return true;
        }
        catch (Exception errorLoading) when (SteamComponent.IsUnavailable(errorLoading, loading: true))
        {
            error = SteamComponent.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = $"Steamworks 初始化异常：{ex.Message}";
            return false;
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("SteamAppId", oldApp);
            System.Environment.SetEnvironmentVariable("SteamGameId", oldGame);
            if (!success)
            {
                if (_initialized) Shutdown();
                else Volatile.Write(ref _clientInUse, 0);
            }
        }
    }

    public ulong? GetCurrentUserSteamId64()
    {
        if (!_initialized) return null;
        try
        {
            if (!SteamUser.BLoggedOn()) return null;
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

        ct.ThrowIfCancellationRequested();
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
            if (result.m_nPublishedFileId.m_PublishedFileId != workshopId)
                return new UnsubscribeCallOutcome { Succeeded = false, Error = "Steam 返回的条目与请求不一致，请在工坊核对。" };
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

        ct.ThrowIfCancellationRequested();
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
            if (result.m_nPublishedFileId.m_PublishedFileId != workshopId)
                return new UnsubscribeCallOutcome { Succeeded = false, Error = "Steam 返回的条目与请求不一致，请在工坊核对。" };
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
        Volatile.Write(ref _clientInUse, 0);
    }
}

internal static class SteamComponent
{
    internal const string Message = "Steamworks 组件缺失或不兼容（Steamworks.NET / steam_api64.dll）。请在 Steam 工坊核对订阅，本地 MOD 浏览仍可用。";

    internal static bool IsUnavailable(Exception error, bool loading = false) => error.GetBaseException() switch
    {
        // A local VPK or subscription file can disappear after a cloud call.
        // Preserve the actual recovery error instead of diagnosing a missing DLL.
        FileNotFoundException => loading,
        DllNotFoundException or FileLoadException or EntryPointNotFoundException or BadImageFormatException
            or TypeLoadException or MissingMethodException or PlatformNotSupportedException => true,
        _ => false,
    };
}

public sealed record WorkshopBatchSubscribeResult
{
    public required bool Success { get; init; }
    public int RequestedCount { get; init; }
    public int SubscribedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<string> ConfirmedIds { get; init; } = Array.Empty<string>();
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
    public int PreservedFileCount { get; init; }
    public string CloudStatus { get; init; } = string.Empty;
    public string AddonListStatus { get; init; } = string.Empty;
    public string LocalCleanupStatus { get; init; } = string.Empty;
    public string? Message { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 退订时依次核实实时账号、Steam 确认和本机文件状态。
/// - 阶段 1：调用官方 ISteamUGC::UnsubscribeItem，阻塞等待云端回调 k_EResultOK；失败或超时立刻中止，不动本地文件；
/// - 阶段 2：必须同时确认：
///   (2A) Steamworks 内存中 Subscribed / Downloading / DownloadPending 位均明确清零（超时未清零则拒绝删本地文件）；
///   (2B) 正确账号（绝不回退其他账号）的 550_subscriptions.vdf 存在、可读、解析无错，且明确不含目标 ID；
/// - 阶段 3：复核其他账号、文件身份和配置。将本地清理与停用纳入同一条可恢复记录。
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

    // An absent managed Steamworks assembly can fail during JIT, before the
    // client's own TryInit body and its native-library exception handler run.
    private bool TryStartSteam(out string? error)
    {
        try { return _ugcClient.TryInit(L4D2AppId, out error); }
        catch (Exception ex) when (SteamComponent.IsUnavailable(ex, loading: true))
        {
            error = SteamComponent.Message;
            return false;
        }
    }

    /// <summary>通过官方 Steamworks ISteamUGC::SubscribeItem 批量订阅好友分享的缺失工坊 MOD。</summary>
    public async Task<WorkshopBatchSubscribeResult> SubscribeBatchAsync(
        IReadOnlyList<string> workshopIds,
        bool requireGameStopped = true,
        IProgress<(int Done, int Total, string CurrentId)>? progress = null,
        CancellationToken ct = default,
        AccountScope? expectedAccount = null)
    {
        if (ct.IsCancellationRequested) return new() { Success = false, Error = "操作已取消，未调用 Steam。" };
        var parsedIds = new List<(string Text, ulong Id)>();
        foreach (var raw in workshopIds ?? Array.Empty<string>())
        {
            if (ulong.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            {
                parsedIds.Add((id.ToString(CultureInfo.InvariantCulture), id));
            }
            else return new() { Success = false, Error = "订阅清单包含无效工坊编号，请先检查。未调用 Steam。" };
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

        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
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

        if (!TryStartSteam(out var initErr))
        {
            return new WorkshopBatchSubscribeResult
            {
                Success = false,
                RequestedCount = parsedIds.Count,
                Error = initErr ?? "无法连接 Steam 客户端。",
            };
        }

        var confirmed = new List<string>();
        var failed = new List<string>();
        string? interruption = null;
        try
        {
            var account = RequireLiveAccount(expectedAccount);
            for (var i = 0; i < parsedIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                RequireLiveAccount(account);
                if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                    throw new IOException("游戏已经启动，已停止后续订阅。");
                var (text, id) = parsedIds[i];
                progress?.Report((i, parsedIds.Count, text));
                var outcome = await _ugcClient.SubscribeAndAwaitAsync(id, _cloudTimeout, ct).ConfigureAwait(false);
                if (outcome.Succeeded) confirmed.Add(text);
                else failed.Add($"#{text}: {outcome.Error ?? "订阅失败"}");
                RequireLiveAccount(account);
            }
        }
        catch (OperationCanceledException) { interruption = "订阅已停止，请在 Steam 中核对最后一项。"; }
        catch (Exception ex) { interruption = SteamComponent.IsUnavailable(ex) ? SteamComponent.Message : ex.Message; }
        finally { _ugcClient.Shutdown(); }

        var ok = confirmed.Count;
        var done = ok + failed.Count;
        progress?.Report((done, parsedIds.Count, string.Empty));
        var message = $"已确认订阅 {ok}/{parsedIds.Count} 项";
        if (failed.Count > 0) message += $"，未确认 {failed.Count} 项。{string.Join("；", failed.Take(3))}";
        if (interruption is not null) message += $"。{interruption}";
        else if (ok == parsedIds.Count) message += "。下载进度请在 Steam 中查看。";
        return new WorkshopBatchSubscribeResult
        {
            Success = ok == parsedIds.Count && interruption is null,
            RequestedCount = parsedIds.Count, SubscribedCount = ok, ConfirmedIds = confirmed,
            FailedCount = failed.Count, FailedDetails = failed,
            Message = message, Error = interruption ?? (ok == 0 ? failed.FirstOrDefault() : null),
        };
    }

    private AccountScope RequireLiveAccount(AccountScope? expected)
    {
        if (_ugcClient.GetCurrentUserSteamId64() is not ulong sid || sid <= 76561197960265728UL)
            throw new IOException("无法确认 Steam 当前登录账号，已停止操作。请登录后刷新。");
        var text = sid.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(expected?.SteamId64) && expected.SteamId64 != text)
            throw new IOException("检测到 Steam 账号已切换，已停止操作。请重新扫描并核对账号。");
        return new AccountScope { SteamId64 = text, Confidence = AccountConfidence.High, Evidence = "steamworks-live" };
    }

    public async Task<WorkshopUnsubscribeResult> UnsubscribeAndCleanAsync(
        GameInstallation installation,
        string workshopIdText,
        string? steamRoot = null,
        AccountScope? account = null,
        bool requireGameStopped = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (!ulong.TryParse(workshopIdText?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var workshopId) || workshopId == 0)
        {
            return Fail("无效的创意工坊 ID。");
        }

        // 校验 VDF 与 addonlist 时必须使用与删除路径相同的规范十进制字符串。
        // 前导零只在入口处理，后续的路径和比较都使用同一个规范编号。
        if (ct.IsCancellationRequested) return Fail("操作已取消，未调用 Steam。");
        var canonicalWorkshopId = workshopId.ToString(CultureInfo.InvariantCulture);

        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return Fail("L4D2 正在运行，请先退出游戏后再退订工坊 MOD。");
        }

        var lockPath = Path.Combine(_workRoot, "workshop_unsubscribe.lock");
        using var writeLock = WriteLock.TryAcquire(lockPath, "unsubscribe");
        if (!writeLock.IsHeld)
        {
            return Fail("另一个退订操作正在进行中，请稍候。");
        }

        // Keep a staging sync from taking ownership between local review and cloud confirmation.
        var staging = new LocalStagingService(_workRoot);
        using var stagingLock = staging.TryAcquireStagingLock(installation, "unsubscribe");
        if (!stagingLock.IsHeld) return Fail("正在处理本地工坊代理，请稍后再退订。");
        var snapshot = await Task.Run(() => CaptureLocalState(installation, canonicalWorkshopId, ct)).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return Fail("操作已取消，未调用 Steam。");
        if (snapshot.Error is not null) return Fail(snapshot.Error);
        if (staging.UnsubscribeBlocker(installation, canonicalWorkshopId, snapshot.Document!) is { } blocker)
            return Fail(blocker);
        if (!TryStartSteam(out var initErr))
            return Fail(initErr ?? "无法连接 Steam 客户端。");

        var cloudConfirmed = false;
        var stateCleared = false;
        var vdfConfirmed = false;
        var steam = string.IsNullOrWhiteSpace(steamRoot) ? installation.SteamLibraryRoot : steamRoot;
        try
        {
            var live = RequireLiveAccount(account);
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                return Fail("游戏正在运行，已停止退订。");
            ct.ThrowIfCancellationRequested();
            installation.VerifySessionForWrite();
            if (LibraryStamp.Read(installation.AddonListPath) != snapshot.Config)
                return Fail("游戏配置已变化，请刷新后再退订。");
            if (staging.UnsubscribeBlocker(installation, canonicalWorkshopId, snapshot.Document!) is { } changed)
                return Fail(changed);
            var cloud = await _ugcClient.UnsubscribeAndAwaitAsync(workshopId, _cloudTimeout, ct).ConfigureAwait(false);
            if (!cloud.Succeeded) return Fail(cloud.Error ?? "未收到 Steam 退订确认，保留本地文件。");
            cloudConfirmed = true;

            bool Inactive()
            {
                ct.ThrowIfCancellationRequested();
                _ugcClient.PumpCallbacks();
                RequireLiveAccount(live);
                var bits = _ugcClient.GetItemState(workshopId);
                return (bits & (ItemStateSubscribed | ItemStateDownloading | ItemStateDownloadPending)) == 0;
            }

            var timer = Stopwatch.StartNew();
            while (!(stateCleared = Inactive()))
            {
                if (timer.Elapsed >= _itemStateTimeout)
                    throw new IOException("Steam 仍显示已订阅、正在下载或等待下载。");
                await Task.Delay(80, ct).ConfigureAwait(false);
            }

            var check = await WaitForExactAccountVdfRemovalAsync(steam, live, canonicalWorkshopId, ct).ConfigureAwait(false);
            if (!check.ConfirmedClean) throw new IOException(check.Reason);
            if (_postVdfDelay > TimeSpan.Zero) await Task.Delay(_postVdfDelay, ct).ConfigureAwait(false);

            void VerifySubscriptions()
            {
                stateCleared = false;
                stateCleared = Inactive();
                if (!stateCleared) throw new IOException("等待期间 Steam 订阅状态发生变化。");
                var latest = _subscriptionReader.ReadForExactAccount(steam, live);
                vdfConfirmed = latest.Found && latest.Problem is null && !latest.Items.Any(i => i.WorkshopId == canonicalWorkshopId);
                if (!vdfConfirmed) throw new IOException("当前账号的订阅记录未能确认清除。");
                SteamSubscriptionReader.VerifyNoOtherSubscriber(steam, latest.VdfPath!, canonicalWorkshopId);
            }

            VerifySubscriptions();
            var current = CaptureLocalState(installation, canonicalWorkshopId, ct);
            if (current.Error is not null || snapshot.Config != current.Config ||
                current.Files.Any(kv => !snapshot.Files.TryGetValue(kv.Key, out var stamp) || stamp != kv.Value))
                throw new IOException("等待期间配置或文件已更改，保留现场。");
            var doc = current.Document!;
            if (!doc.HasSameSemantics(snapshot.Document) ||
                staging.UnsubscribeBlocker(installation, canonicalWorkshopId, doc) is not null)
                throw new IOException("游戏配置或本地代理状态已变化，保留现场。");

            var changes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { $"{canonicalWorkshopId}.vpk", $"{canonicalWorkshopId}_dir.vpk" })
                if (doc.Find($@"workshop\{name}") is { Enabled: true } entry) changes[entry.Key] = false;
            var edit = new AddonListEditor().Compute(doc, changes);
            using var transaction = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.WorkshopCleanup, requireGameStopped);
            var targets = ConfirmedCleanupTargets(installation, canonicalWorkshopId, current, ct);
            foreach (var path in targets) transaction.Remove(path, current.Files[path]);
            transaction.Commit(edit, ct, beforeManifest: VerifySubscriptions);

            var note = transaction.CleanupWarning;
            var retained = current.Files.Count - targets.Count;
            var status = targets.Count == 0 ? "没有可清理的残留文件" : $"已清理 {targets.Count} 个文件";
            if (retained > 0) status += $"，另保留 {retained} 个独立或归属不明的文件";
            return new WorkshopUnsubscribeResult
            {
                Success = note is null, CloudConfirmed = true, ItemStateCleared = true, VdfConfirmedClean = true,
                AddonListDisabled = true, LocalFilesDeleted = targets.Count > 0 && note is null,
                PreservedFileCount = retained,
                DeferredLocalCleanup = note is not null, CloudStatus = $"Steam 已确认退订 #{canonicalWorkshopId}",
                AddonListStatus = changes.Count > 0 ? "已停用" : "无需修改",
                LocalCleanupStatus = note ?? status,
                Message = note ?? "已确认退订并核对本地配置与文件。", Error = note,
            };
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException ? "操作已取消，请核对 Steam 状态。"
                : SteamComponent.IsUnavailable(ex) ? SteamComponent.Message : ex.Message;
            if (!cloudConfirmed) return Fail(reason);
            return new WorkshopUnsubscribeResult
            {
                Success = false, CloudConfirmed = true, ItemStateCleared = stateCleared, VdfConfirmedClean = vdfConfirmed,
                AddonListDisabled = false, LocalFilesDeleted = false, DeferredLocalCleanup = true,
                CloudStatus = $"Steam 已确认退订 #{canonicalWorkshopId}",
                AddonListStatus = "未确认更改", LocalCleanupStatus = $"本地清理已暂停。{reason}",
                Message = $"Steam 已退订，本地清理未完成。{reason}", Error = reason,
            };
        }
        finally { _ugcClient.Shutdown(); }
    }

    private sealed record LocalState(LibraryStamp? Config, Dictionary<string, LibraryStamp> Files, string? Error, AddonListDocument? Document = null);

    // 等 Steam 处理完再判定归属。文件名只能划定观察范围，不能单凭 _NNN 后缀删除。
    private static List<string> ConfirmedCleanupTargets(GameInstallation game, string id, LocalState state, CancellationToken token)
    {
        var targets = new List<string>();
        var candidates = new List<FileInfo>();
        foreach (var path in state.Files.Keys)
        {
            if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) targets.Add(path);
            else candidates.Add(new FileInfo(path));
        }

        foreach (var group in ModScanner.GroupFiles(candidates, ModSource.Workshop, game))
        {
            if (!group.HasIndex || ModScanner.ResolveWorkshopId(group) != id) continue;
            targets.Add(group.Primary.FullName);
            if (group.IndexFile is null || group.Volumes.Count == 0) continue;

            // 只认当前索引实际引用的卷。即使索引仍在引用，独立包头或独立配置条目也优先保留。
            using var index = group.IndexFile.OpenRead();
            var summary = new ValvePakVpkReader().Read(group.IndexFile.FullName, token);
            if (!summary.Succeeded) continue;
            var referenced = summary.ReferencedArchiveIndices.ToHashSet();
            foreach (var (seq, file) in group.Volumes)
            {
                token.ThrowIfCancellationRequested();
                if (!referenced.Contains(seq) || state.Document!.Find($@"workshop\{file.Name}") is not null) continue;
                using var volume = file.OpenRead();
                if (!ArchiveHeaderSniffer.HasValidVpkMagic(volume)) targets.Add(file.FullName);
            }
        }
        return targets;
    }

    private static LocalState CaptureLocalState(GameInstallation game, string id, CancellationToken token)
    {
        var files = new Dictionary<string, LibraryStamp>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = new AddonListReader().Read(game.AddonListPath);
            if (!doc.Exists || doc.Problem is not null)
                return new(null, files, doc.Problem ?? "缺少 addonlist.txt。");
            var config = new LibraryStamp(doc.Sha256, LocalStagingService.IdentityOf(game.AddonListPath));
            foreach (var folder in new[] { game.AddonsRoot, game.WorkshopAddonsRoot })
                if (Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("保留重定向的工坊目录。");
            if (Directory.Exists(game.WorkshopAddonsRoot))
            {
                foreach (var path in Directory.EnumerateFiles(game.WorkshopAddonsRoot, id + "*"))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    if (!PrefetchInspector.IsExactWorkshopVpkFileName(name, id)
                        && !name.Equals(id + ".jpg", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals(id + "_dir.jpg", StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add(path, LibraryStamp.Read(path) ?? throw new IOException("工坊文件正在变动。"));
                }
            }
            return new(config, files, null, doc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(null, files, $"无法核对本地文件。{ex.Message}");
        }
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
