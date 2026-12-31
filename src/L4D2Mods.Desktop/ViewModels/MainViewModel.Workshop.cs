using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== PRE-SYNC QUEUE (D + P) ====================
    public ObservableCollection<PendingSyncItemViewModel> PendingSyncItems { get; } = new();
    [ObservableProperty] private bool _isPrefetching;
    [ObservableProperty] private double _prefetchPercent;
    [ObservableProperty] private string _prefetchProgressText = string.Empty;
    [ObservableProperty] private string _pendingSyncBannerText = string.Empty;

    private string? _pendingSizeText;
    private int _workshopAccountGeneration;
    private CancellationTokenSource? _workshopCloudCts;

    // The same installation can be reopened by a different account while a request
    // is outstanding. A matching path or a newly valid session alone is insufficient.
    private int WorkshopAccountGeneration => Volatile.Read(ref _workshopAccountGeneration);
    private bool IsWorkshopCurrent(int generation) =>
        generation == WorkshopAccountGeneration && Volatile.Read(ref _shutdownExecuted) == 0 && IsAccountCurrent();

    private bool EnsureWorkshopCurrent(int generation, bool requireSubscriptions = false)
    {
        if (generation != WorkshopAccountGeneration || Volatile.Read(ref _shutdownExecuted) != 0 || !EnsureAccountCurrent())
            return false;
        if (!requireSubscriptions || CanUseAccountSubscriptions) return true;
        ShowLocalizedToast("请登录 Steam 并刷新，确认当前账号后再操作工坊订阅。",
            "Sign in to Steam and refresh to verify the account before managing subscriptions.", "warning");
        return false;
    }

    private void ClearPendingWorkshopItems()
    {
        PendingSyncItems.Clear();
        _pendingSizeText = null;
        PendingSyncBannerText = string.Empty;
        _targetGuard.ClearPendingSync();
        OnPropertyChanged(nameof(HasPendingSync));
    }

    private void ResetAccountWorkshopState()
    {
        Interlocked.Increment(ref _workshopAccountGeneration);
        Interlocked.Increment(ref _workshopSyncGeneration);
        CancelAutomaticSync();
        _prefetchCts?.Cancel();
        _workshopCloudCts?.Cancel();
        ClearPendingWorkshopItems();
        ClearSubscriptionState();
        PrefetchPercent = 0;
        PrefetchProgressText = string.Empty;
        if (_workshopFailure is { } failure && BackgroundStatusText == failure.Text) ClearBackgroundStatus();
        _workshopFailure = null;
    }

    private void RefreshWorkshopLabels()
    {
        if (_workshopFailure is { } failure && !string.IsNullOrEmpty(BackgroundStatusText))
            BackgroundStatusText = failure.Text;
        if (_pendingSizeText is not { } size || PendingSyncItems.Count == 0) return;
        foreach (var item in PendingSyncItems) item.RefreshKind();
        PendingSyncBannerText = Loc.Pick(
            $"有 {PendingSyncItems.Count} 项新订阅或更新可下载，共 {size}。",
            $"{PendingSyncItems.Count} new subscriptions or updates ready to download · {size}.");
    }

    private UiMessage? _workshopFailure;

    private void ReportWorkshopFailure(string original)
    {
        _workshopFailure = new UiMessage(original, "Workshop sync failed. Check your connection or the diagnostic log.");
        ReportBackgroundFailure(_workshopFailure.Value.Text);
    }

    private static string PrefetchStage(string stage) => !Loc.IsEnglish ? stage : stage switch
    {
        "连接 Valve 官方 CDN…" => "Connecting to Valve…",
        "正在从 Steam CDN 预下载…" => "Downloading…",
        "校验 VPK 结构…" => "Checking VPK…",
        _ => stage,
    };

    public bool HasPendingSync => PendingSyncItems.Count > 0;
    public bool IsNotPrefetching => !IsPrefetching;

    partial void OnIsPrefetchingChanged(bool value) => OnPropertyChanged(nameof(IsNotPrefetching));

    // ==================== WORKSHOP METADATA & UPDATE CHECK ====================
    private int _workshopSyncGeneration;
    private readonly UiPreferencesStore _syncPreferences;
    private CancellationTokenSource? _autoSyncCts;
    [ObservableProperty] private bool _autoSyncWorkshop;

    partial void OnAutoSyncWorkshopChanged(bool value)
    {
        if (!value) CancelAutomaticSync();
        var current = _syncPreferences.Load();
        if (!_syncPreferences.Save(current with { AutoSyncWorkshop = value }))
            ShowToast(Loc.Pick("工坊设置仅在本次运行生效，无法保存。", "Unable to save Workshop settings. This change is temporary."), "warning");
        else
            ShowToast(value
                ? Loc.Pick("下次刷新时将自动查询缺失的工坊信息。", "Missing Workshop details will refresh on the next scan.")
                : Loc.Pick("已停止自动查询。仍可手动同步工坊。", "Automatic lookups stopped. Manual sync is still available."), "info");
    }

    private void CancelAutomaticSync()
    {
        var active = Interlocked.Exchange(ref _autoSyncCts, null);
        if (active is null) return;
        Interlocked.Increment(ref _workshopSyncGeneration);
        try { active.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RunPostScanBackgroundWorkshopTasksAsync(GameInstallation installation, IReadOnlyList<string> missingMetaIds,
        SubscriptionSnapshot? subscriptions)
    {
        if (!AutoSyncWorkshop) return;
        var accountGeneration = WorkshopAccountGeneration;
        CancelAutomaticSync();
        using var source = new CancellationTokenSource();
        _autoSyncCts = source;
        var token = source.Token;
        try
        {
            if (!IsWorkshopCurrent(accountGeneration))
            {
                return;
            }

            // 1) 若还有未拉取过工坊名称且未处于 24h 下架冷却期的条目，先后台静默补全
            if (missingMetaIds.Count > 0)
            {
                await SyncWorkshopMetadataInternalAsync(missingMetaIds, silent: true, expectedInstallRoot: installation.InstallRoot, token: token);
            }

            if (!IsWorkshopCurrent(accountGeneration))
            {
                return;
            }

            // 2) 检测 Steam 本地 550_subscriptions.vdf 中的新订阅 / 待更新项（D 通道）
            token.ThrowIfCancellationRequested();
            await RefreshPendingSubscriptionsAsync(installation, token, subscriptions);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsWorkshopCurrent(accountGeneration)) return;
            DiagnosticLogs.Add($"[workshop-sync] 后台巡检异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally { Interlocked.CompareExchange(ref _autoSyncCts, null, source); }
    }

    [RelayCommand]
    private async Task SyncWorkshopMetadataAsync()
    {
        if (IsBusy) return;
        CancelAutomaticSync();
        // 先重扫本地 addons / addons\workshop 目录，确保刚下载的新地图/新 VPK 立刻刷进列表；
        // 关闭内部自动后台同步，避免与下方手动全量同步并发触发两次重复请求。
        await LoadAndIndexInternalAsync(_manualRootOverride, skipPreFlush: false, triggerBackgroundWorkshopSync: false);
        if (_installation is null || !HasTrustedSnapshot || !EnsureAccountCurrent()) return;

        var ids = _allMods
            .Where(m => (m.IsWorkshop || m.IsLocalStagedProxy) && !string.IsNullOrWhiteSpace(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (ids.Count == 0)
        {
            var accountGeneration = WorkshopAccountGeneration;
            try
            {
                await RefreshPendingSubscriptionsAsync(_installation);
                if (!IsWorkshopCurrent(accountGeneration) || HasPendingSync) return;
                ShowLocalizedToast("已刷新本地 MOD 列表（当前库里没有可查询的 Steam 工坊条目）。", "Library refreshed. No Workshop items to check.", "info");
            }
            catch (Exception ex)
            {
                if (IsWorkshopCurrent(accountGeneration)) ReportWorkshopFailure($"工坊同步异常：{ex.Message}");
            }
            return;
        }

        await SyncWorkshopMetadataInternalAsync(ids, silent: false, expectedInstallRoot: _installation?.InstallRoot);
    }

    private async Task SyncWorkshopMetadataInternalAsync(IReadOnlyList<string> ids, bool silent, string? expectedInstallRoot = null, CancellationToken token = default)
    {
        var generation = Interlocked.Increment(ref _workshopSyncGeneration);
        var accountGeneration = WorkshopAccountGeneration;
        bool Current() => generation == Volatile.Read(ref _workshopSyncGeneration) && IsWorkshopCurrent(accountGeneration)
            && (string.IsNullOrWhiteSpace(expectedInstallRoot) || OperationTargetGuard.PathsEqual(_installation?.InstallRoot, expectedInstallRoot));

        if (!silent)
        {
            SetStatus($"正在向 Steam 工坊同步 {ids.Count} 项名称与更新状态…",
                $"Checking names and updates for {ids.Count} Workshop items…");
        }

        try
        {
            var sync = await _fetchWorkshopMetadata(ids, token);
            token.ThrowIfCancellationRequested();
            if (!Current()) return;

            var metadataUpdated = false;
            foreach (var mod in _allMods)
            {
                if (!string.IsNullOrWhiteSpace(mod.WorkshopId) && sync.Items.TryGetValue(mod.WorkshopId, out var meta))
                {
                    mod.UpdateWorkshopMetadata(meta);
                    metadataUpdated = true;
                }
            }

            // 仅当工坊元数据确有更新时才刷新冲突对比台里的真实名称（避免空返回引发无谓后台冲突重建与锁态竞态，R-07）
            if (metadataUpdated && _previewCoordinator.ActiveReport is not null)
            {
                await RebuildConflictsFromActiveReportAsync();
            }

            token.ThrowIfCancellationRequested();
            if (!Current()) return;
            UpdateStats();

            // C3：工坊元数据异步返回后立即刷新列表筛选（确保 OnlyHasUpdate 与按新标题搜索立刻生效）
            if (metadataUpdated)
            {
                _modSearchDebouncer.CancelPending();
                ApplyFilter();
                _profilePickerSearchDebouncer.CancelPending();
                ApplyProfilePickerFilter();
            }

            if (sync.NetworkSucceeded)
            {
                ClearBackgroundStatus();

                if (!string.IsNullOrWhiteSpace(sync.UsedEndpointHost))
                {
                    DiagnosticLogs.Add($"[workshop-sync] 已通过 {sync.UsedEndpointHost} 同步 {sync.UpdatedCount}/{sync.Requested} 项工坊元数据。");
                }
            }
            else
            {
                // v3.0 B4：后台同步失败不再静默吞掉，统一挂到状态胶囊与诊断日志
                ReportWorkshopFailure($"工坊同步失败：{sync.Error}");

                DiagnosticLogs.Add($"[workshop-sync] 同步失败：{sync.Error}");
            }

            if (!silent)
            {
                var subscriptionsChecked = _installation is not null && await RefreshPendingSubscriptionsAsync(_installation, token);
                if (!Current()) return;

                if (sync.NetworkSucceeded)
                {
                    var nodeNote = !string.IsNullOrWhiteSpace(sync.UsedEndpointHost)
                        && !string.Equals(sync.UsedEndpointHost, "api.steampowered.com", StringComparison.OrdinalIgnoreCase)
                        ? $"（已自动经 {sync.UsedEndpointHost} 节点同步）"
                        : string.Empty;
                    var msg = RemoteUpdateCount > 0
                        ? $"已刷新本地目录并同步 {sync.UpdatedCount} 项工坊名称{nodeNote}；检测到 {RemoteUpdateCount} 项工坊有新版，另有 {PendingSyncItems.Count} 项可预下载。"
                        : PendingSyncItems.Count > 0
                            ? $"已刷新本地目录并同步 {sync.UpdatedCount} 项工坊名称{nodeNote}；发现 {PendingSyncItems.Count} 个游戏外新订阅待预下载。"
                            : $"已刷新本地目录并同步 {sync.UpdatedCount} 项工坊名称{nodeNote}。";
                    var missingNames = Math.Max(0, sync.Requested - sync.UpdatedCount);
                    if (missingNames > 0)
                        msg = $"已同步 {sync.UpdatedCount}/{sync.Requested} 项工坊名称，另有 {missingNames} 项未更新，已保留原有信息。";
                    var english = $"Workshop names updated {sync.UpdatedCount}/{sync.Requested}. " +
                        (missingNames > 0 ? "Previous details were kept for remaining items. " : "") +
                        $"New versions {RemoteUpdateCount} · Ready to download {PendingSyncItems.Count}.";
                    if (!subscriptionsChecked)
                    {
                        msg += " 未能核对当前账号的订阅记录。";
                        english += " Current account subscriptions could not be verified.";
                    }
                    SetStatus(msg, english);
                    ShowStatusToast(missingNames > 0 || RemoteUpdateCount > 0 || PendingSyncItems.Count > 0 ? "warning" : "success");
                }
                else
                {
                    var warn = $"已刷新本地目录，但连接 Steam 工坊 API 失败（已保留本地离线效果标注）：{sync.Error}";
                    SetStatus(warn, "Could not sync Workshop details. Local data was kept. Check the diagnostic log.");
                    ShowStatusToast("warning");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !Current()) return;
            // v3.0 B4：后台异常显式进入状态胶囊与诊断日志，不静默吞掉
            ReportWorkshopFailure($"工坊同步异常：{ex.Message}");

            DiagnosticLogs.Add($"[workshop-sync] 同步异常：{ex.GetType().Name}: {ex.Message}");
            if (!silent)
            {
                var warn = $"连接 Steam 工坊 API 异常（已保留本地列表）：{ex.Message}";
                SetStatus(warn, "Could not sync Workshop details. Local data was kept. Check the diagnostic log.");
                ShowStatusToast("warning");
            }
        }
    }

    /// <summary>
    /// D 通道：读取 Steam\userdata\&lt;uid&gt;\ugc\550_subscriptions.vdf，
    /// 找出「已订阅但 addons\workshop 里尚未下载」以及「远端有新版」的条目。
    /// </summary>
    private async Task<bool> RefreshPendingSubscriptionsAsync(GameInstallation? targetInstallation = null,
        CancellationToken token = default, SubscriptionSnapshot? preloaded = null)
    {
        var installation = targetInstallation ?? _installation;
        if (installation is null || _lastDetection is null || !_targetGuard.HasTrustedSnapshot) return false;
        var accountGeneration = WorkshopAccountGeneration;
        var generation = Volatile.Read(ref _workshopSyncGeneration);
        bool Current() => generation == Volatile.Read(ref _workshopSyncGeneration)
            && OperationTargetGuard.PathsEqual(_installation?.InstallRoot, installation.InstallRoot)
            && CanUseAccountSubscriptions && IsWorkshopCurrent(accountGeneration);
        ClearPendingWorkshopItems();
        if (!Current()) return false;
        var steamRoot = _lastDetection.SteamRoot;
        var account = _lastDetection.Account;

        var snapshot = preloaded ?? await Task.Run(() =>
            _subscriptionReader.ReadForExactAccount(steamRoot, account), token);
        token.ThrowIfCancellationRequested();
        if (!Current()) return false;
        if (preloaded is null) UpdateAccountSummary(snapshot);
        if (!snapshot.Found || snapshot.Problem is not null) return false;

        // 本地代理 _lm_<id>.vpk 与原工坊 workshop\<id>.vpk 可共享同一 WorkshopId，改用 HashSet 杜绝键重复异常
        var localWorkshopIds = _allMods
            .Where(m => !string.IsNullOrWhiteSpace(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .ToHashSet(StringComparer.Ordinal);

        var subscribedIds = snapshot.Items
            .Where(s => !s.DisabledLocally)
            .Select(s => s.WorkshopId)
            .ToHashSet(StringComparer.Ordinal);
        var missingIds = subscribedIds.Where(id => !localWorkshopIds.Contains(id)).ToHashSet(StringComparer.Ordinal);

        var outdatedIds = _allMods
            .Where(m => m.IsWorkshop && m.HasRemoteUpdate && m.WorkshopId is not null && subscribedIds.Contains(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .ToList();

        var candidateIds = missingIds.Concat(outdatedIds).Distinct(StringComparer.Ordinal).ToList();
        if (candidateIds.Count == 0) return true;

        // 拉取这些待同步条目的官方元数据（含 file_url 与 file_size）；统一走可注入委托避免测试期外网泄漏
        var sync = await _fetchWorkshopMetadata(candidateIds, token);
        token.ThrowIfCancellationRequested();
        if (!Current()) return false;

        long totalBytes = 0;

        foreach (var id in candidateIds)
        {
            sync.Items.TryGetValue(id, out var meta);
            var isNew = missingIds.Contains(id);
            var size = meta?.FileSize ?? 0;
            totalBytes = totalBytes + Math.Min(long.MaxValue - totalBytes, Math.Max(0, size));

            PendingSyncItems.Add(new PendingSyncItemViewModel
            {
                WorkshopId = id,
                Title = string.IsNullOrWhiteSpace(meta?.Title) ? $"Workshop #{id}" : meta.Title,
                IsWorkshopUpdate = true,
                RegisterNewSubscription = isNew,
                KindText = isNew ? "游戏外新订阅" : "工坊有新版",
                SizeBytes = size,
                Metadata = meta,
                HasDirectUrl = !string.IsNullOrWhiteSpace(meta?.FileUrl),
            });
        }

        _targetGuard.RecordPendingSync(installation);

        var sizeText = totalBytes >= 1024L * 1024 * 1024
            ? $"{totalBytes / 1024.0 / 1024.0 / 1024.0:F2} GB"
            : $"{totalBytes / 1024.0 / 1024.0:F1} MB";

        _pendingSizeText = sizeText;
        RefreshWorkshopLabels();
        OnPropertyChanged(nameof(HasPendingSync));
        return true;
    }

    [RelayCommand]
    private async Task PrefetchAllPendingAsync()
    {
        if (PendingSyncItems.Count == 0 || IsPrefetching || IsBusy) return;
        var accountGeneration = WorkshopAccountGeneration;
        if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;

        var guard = _targetGuard.ValidateGameMutation(
            "预下载工坊 MOD",
            scopedArtifactInstallRoot: _targetGuard.PendingSyncInstallRoot,
            scopedArtifactLabel: "待预下载队列",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许执行预下载。", "Check the game folder and refresh before downloading.", "warning");
            return;
        }

        var installation = guard.Installation;

        var items = PendingSyncItems.ToList();
        await RunPrefetchBatchAsync(installation, fromPack: false, async (batch, ct) =>
        {
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;
                var item = items[i];

                if (item.Metadata is null || string.IsNullOrWhiteSpace(item.Metadata.FileUrl))
                {
                    // 再尝试刷一次最新元数据拿直链
                    var fresh = await _fetchWorkshopMetadata([item.WorkshopId], ct);
                    if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;
                    fresh.Items.TryGetValue(item.WorkshopId, out var freshMeta);
                    item.Metadata = freshMeta;
                }

                if (item.Metadata is null || string.IsNullOrWhiteSpace(item.Metadata.FileUrl))
                {
                    batch.Failures.Add($"#{item.WorkshopId} {item.Title}（无官方 CDN 直链 / No official CDN link）");
                    continue;
                }

                var res = await _prefetcher.DownloadAndInstallAsync(
                    installation,
                    item.Metadata,
                    enableInAddonList: item.RegisterNewSubscription,
                    requireGameStopped: true,
                    progress: PrefetchProgressFor(i + 1, items.Count, ct),
                    cancellationToken: ct,
                    isAccountCurrent: () => IsWorkshopCurrent(accountGeneration));
                batch.Record(res, item.Title);
                if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;
            }
        });
    }

    [RelayCommand]
    private void CancelPrefetch()
    {
        _prefetchCts?.Cancel();
    }

    [RelayCommand]
    private async Task DownloadMissingFromLoadedPackAsync()
    {
        if (IsPrefetching) return;
        if (IsBusy)
        {
            ShowLocalizedToast("当前有扫描或写入操作正在进行，请稍候再下载缺失 MOD。", "Wait for the current scan or write to finish before downloading.", "warning");
            return;
        }

        var accountGeneration = WorkshopAccountGeneration;
        if (!EnsureWorkshopCurrent(accountGeneration)) return;
        var guard = _targetGuard.ValidateGameMutation(
            "下载联机包缺失工坊 MOD",
            scopedArtifactInstallRoot: _targetGuard.LoadedPackInstallRoot,
            scopedArtifactLabel: "已载入的联机包清单",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许下载缺失 MOD。", "The current game folder is unavailable for downloads.", "warning");
            return;
        }

        var installation = guard.Installation;

        var missingIds = ImportItems
            .Where(i => i.Action == ImportAction.NeedDownload && i.CanOpenWorkshop && !string.IsNullOrWhiteSpace(i.WorkshopId))
            .Select(i => i.WorkshopId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (missingIds.Count == 0)
        {
            ShowLocalizedToast("没有需要云端下载的工坊 MOD。", "There are no missing Workshop mods to download.", "info");
            return;
        }

        if (!SteamLocator.IsGameConfirmedStopped())
        {
            ShowLocalizedToast("L4D2 正在运行，请先退出游戏后再一键下载缺失的工坊 MOD。", "Exit the game before downloading missing mods.", "warning");
            return;
        }

        // Freeze this batch's decisions before metadata lookup or the first download can yield.
        var allowLatest = AllowLatestWorkshopVersion;
        var asLocalProxy = ImportWorkshopAsLocalProxy;
        var manifest = LoadedManifest;
        await RunPrefetchBatchAsync(installation, fromPack: true, async (batch, ct) =>
        {
            PrefetchProgressText = Loc.Pick($"正在从 Steam 创意工坊获取 {missingIds.Count} 个缺失 MOD 的官方下载地址…", $"Looking up download links for {missingIds.Count} missing mods…");
            var sync = await _fetchWorkshopMetadata(missingIds, ct);
            if (!EnsureWorkshopCurrent(accountGeneration)) return;
            var manifestByWid = manifest?.Items
                .Where(m => !string.IsNullOrWhiteSpace(m.WorkshopId))
                .GroupBy(m => m.WorkshopId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                ?? new Dictionary<string, L4D2Mods.Core.Packing.ModPackItem>(StringComparer.Ordinal);

            for (var i = 0; i < missingIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!EnsureWorkshopCurrent(accountGeneration)) return;
                var id = missingIds[i];
                if (!sync.Items.TryGetValue(id, out var meta) || string.IsNullOrWhiteSpace(meta.FileUrl))
                {
                    batch.Failures.Add(meta is null
                        ? $"#{id}（未获取工坊信息 / Workshop metadata unavailable）"
                        : $"#{id}（无官方 CDN 直链 / No official CDN link）");
                    continue;
                }

                manifestByWid.TryGetValue(id, out var manifestItem);
                var primaryMember = manifestItem?.Members.FirstOrDefault();
                var desiredEnabled = manifestItem?.Enabled ?? true;
                var expectedSha = primaryMember?.Sha256;
                long? expectedBytes = primaryMember is { Bytes: > 0 } ? primaryMember.Bytes : null;

                var res = await _prefetcher.DownloadAndInstallAsync(
                    installation,
                    meta,
                    enableInAddonList: desiredEnabled,
                    requireGameStopped: true,
                    progress: PrefetchProgressFor(i + 1, missingIds.Count, ct),
                    cancellationToken: ct,
                    desiredEnabledState: desiredEnabled,
                    expectedSha256: expectedSha,
                    expectedBytes: expectedBytes,
                    overwriteExisting: false,
                    allowVersionMismatch: allowLatest,
                    installAsLocalProxy: asLocalProxy,
                    isAccountCurrent: () => IsWorkshopCurrent(accountGeneration));
                batch.Record(res, meta.Title);
                if (!EnsureWorkshopCurrent(accountGeneration)) return;
            }
        });
    }

    // Keep the completion of a committed item independent of cancellation of later
    // items or its optional preview image. Both queues share the same receipt.
    internal sealed class PrefetchBatch
    {
        public int Installed { get; private set; }
        public int Applied { get; private set; }
        public int Unverified { get; private set; }
        public int Mismatched { get; private set; }
        public List<string> Failures { get; } = [];
        public List<string> Warnings { get; } = [];

        public void Record(PrefetchDownloadResult result, string? title)
        {
            var label = $"#{result.WorkshopId} {title}";
            if (result.Success)
            {
                Installed++;
                if (result.ConfigApplied) Applied++;
                if (result.VersionUnverified) Unverified++;
                if (!string.IsNullOrWhiteSpace(result.Warning)) Warnings.Add($"{label}（{result.Warning}）");
                return;
            }

            if (result.VersionMismatch) Mismatched++;
            var detail = result.VersionMismatch ? "版本差异未采用 / Version mismatch"
                : result.DiskSpaceEstimate?.InsufficientSpaceMessage ?? result.Error;
            Failures.Add($"{label}（{detail}）");
        }
    }

    private IProgress<PrefetchProgress> PrefetchProgressFor(int index, int total, CancellationToken ct) =>
        new Progress<PrefetchProgress>(p =>
        {
            if (ct.IsCancellationRequested || _prefetchCts?.Token != ct || !IsPrefetching) return;
            PrefetchPercent = p.Percent;
            var mbDone = p.BytesDownloaded / 1024.0 / 1024.0;
            var mbTotal = p.TotalBytes / 1024.0 / 1024.0;
            var speed = p.BytesPerSecond / 1024.0 / 1024.0;
            PrefetchProgressText = $"[{index}/{total}] {p.Title} · {PrefetchStage(p.Stage)} {mbDone:F1} / {mbTotal:F1} MB ({speed:F1} MB/s)";
        });

    internal async Task RunPrefetchBatchAsync(GameInstallation installation, bool fromPack,
        Func<PrefetchBatch, CancellationToken, Task> download)
    {
        var generation = WorkshopAccountGeneration;
        var batch = new PrefetchBatch();
        var lease = BeginBusy(fromPack ? "prefetch-pack" : "prefetch",
            Loc.Pick("正在从 Steam 官方 CDN 下载并校验 MOD…", "Downloading and verifying Workshop mods…"));
        using var source = new CancellationTokenSource();
        _prefetchCts = source;
        IsPrefetching = true;
        PrefetchPercent = 0;
        try
        {
            try { await download(batch, source.Token); }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception ex) { batch.Failures.Add($"{ex.GetType().Name}: {ex.Message}"); }
            finally { EndBusy(ref lease); }

            // Keep IsPrefetching set until the receipt is ready. Closing the window
            // during a download waits for this signal before disposing the view model.
            if (!IsWorkshopCurrent(generation)) return;
            var packPath = fromPack ? LoadedPackPath : null;
            var attempted = batch.Installed > 0 || batch.Failures.Count > 0;
            var refreshed = !attempted || await ReloadAfterSwitchWriteAsync(installation, changed: batch.Applied > 0);
            if (!IsWorkshopCurrent(generation)) return;
            if (refreshed && attempted && File.Exists(packPath))
            {
                await LoadPackForImportAsync(packPath);
                if (!IsWorkshopCurrent(generation)) return;
            }

            // A scan clears DiagnosticLogs. Publish all details after the reload.
            foreach (var detail in batch.Failures.Concat(batch.Warnings)) DiagnosticLogs.Add($"[prefetch] {detail}");
            if (!refreshed || (fromPack && LoadedPackInspectionFailed && batch.Failures.Count == 0)) return;

            var result = fromPack
                ? SharePackFeedbackCoordinator.BuildPackPrefetchFeedback(batch.Installed, batch.Applied, batch.Unverified,
                    batch.Mismatched, batch.Failures.Count - batch.Mismatched, batch.Failures)
                : SharePackFeedbackCoordinator.BuildPendingPrefetchFeedback(batch.Installed, batch.Unverified, batch.Failures);
            var stopped = source.IsCancellationRequested;
            var warning = batch.Warnings.Count > 0;
            var details = warning || batch.Failures.Count > 0;
            var message = stopped ? $"已停止下载，已安装 {batch.Installed} 项，失败 {batch.Failures.Count} 项。" : result.Message;
            ShowLocalizedToast(message + (warning || stopped && details ? "请查看诊断日志。" : ""),
                (stopped ? "Download stopped. " : "") +
                $"Installed {batch.Installed} · Settings applied {batch.Applied} · Unverified {batch.Unverified} · Version conflicts {batch.Mismatched} · Failed {batch.Failures.Count - batch.Mismatched}." +
                (details ? " See the diagnostic log." : ""), details ? "warning" : stopped ? "info" : result.Severity);
        }
        catch (Exception ex)
        {
            if (IsWorkshopCurrent(generation))
                ShowOperationError("下载后刷新失败，请手动刷新", "Refresh after download failed. Refresh manually.", ex.Message);
        }
        finally
        {
            if (fromPack) AllowLatestWorkshopVersion = false;
            _prefetchCts = null;
            PrefetchPercent = 0;
            PrefetchProgressText = string.Empty;
            IsPrefetching = false;
        }
    }

    [RelayCommand]
    private async Task UnsubscribeWorkshopModAsync(ModItemViewModel? mod)
    {
        mod ??= SelectedMod;
        if (mod is null || !mod.CanUnsubscribeDirectly || string.IsNullOrWhiteSpace(mod.WorkshopId) || IsBusy) return;
        var accountGeneration = WorkshopAccountGeneration;
        if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;

        var guard = _targetGuard.ValidateGameMutation("云端退订并清理本地 MOD");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许退订清理。", "The current game folder is unavailable for cleanup.", "warning");
            return;
        }

        if (!_allMods.Contains(mod))
        {
            ShowLocalizedToast("该 MOD 不属于当前已加载的游戏目录快照，已阻止退订清理。", "This mod is no longer in the current library. Refresh before unsubscribing.", "warning");
            return;
        }

        var installation = guard.Installation;

        // G5：退订前检查覆盖补丁清单是否引用此 MOD 作为来源，并在确认框里显式预警
        var dependentRuleCount = 0;
        try
        {
            var rules = _overrideService.LoadRules();
            dependentRuleCount = rules.Count(r =>
                string.Equals(r.WinnerStableKey, mod.StableKey, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 清单不可读时不阻塞退订确认框
        }

        var account = _lastDetection?.Account;
        var steamRoot = _lastDetection?.SteamRoot;
        string DescribeCleanup()
        {
            var detail = WorkshopAccountHint() + "\n\n" + Loc.Pick(
                "Steam 确认退订后会同步本地状态。只有账号、订阅记录、配置和文件都能核对时，管理器才会停用并清理本地文件。其他账号仍订阅时将保留共用文件。Steam 也可能自行移除文件。",
                "Steam may remove the files after confirming. The manager only disables and cleans verified files when the account, subscription list and local state agree. Files shared by another local account are kept.");
            if (dependentRuleCount > 0)
                detail += Loc.Pick($"\n\n{dependentRuleCount} 条覆盖规则依赖此 MOD。退订不会自动撤销已生成的覆盖补丁。",
                    $"\n\n{dependentRuleCount} override rules depend on this mod. Existing patches will remain.");
            return detail;
        }

        var confirm = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("确认 Steam 退订", "Unsubscribe from Steam Workshop"),
            Message = Loc.Pick($"退订「{mod.DisplayName}」并清理本地副本？", $"Unsubscribe from “{mod.DisplayName}” and clean the local copy?"),
            DetailText = $"#{mod.WorkshopId}\n{DescribeCleanup()}",
            PrimaryButtonText = Loc.Pick("确认退订并清理", "Unsubscribe and clean"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Danger, IsDestructive = true, DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (confirm != ConfirmResult.Primary || !EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;
        var current = _targetGuard.ValidateGameMutation("退订工坊 MOD");
        if (IsBusy || !mod.CanUnsubscribeDirectly || !current.Allowed || !ReferenceEquals(installation, current.Installation)
            || account != _lastDetection?.Account || !_allMods.Contains(mod))
        {
            ShowToast(Loc.Pick("游戏库、账号或运行状态已变化，请重新确认。", "The library or Steam session changed. Review again."), "warning");
            return;
        }

        var lease = BeginBusy("unsubscribe", Loc.Pick($"正在三阶段确认退订「{mod.DisplayName}」(#{mod.WorkshopId})…", $"Confirming unsubscription for {mod.DisplayName} (#{mod.WorkshopId})…"));
        using var cloud = new CancellationTokenSource();
        _workshopCloudCts = cloud;

        try
        {
            var res = await _unsubscriber.UnsubscribeAndCleanAsync(
                installation,
                mod.WorkshopId,
                steamRoot,
                account,
                requireGameStopped: true,
                ct: cloud.Token);

            if (!EnsureWorkshopCurrent(accountGeneration, requireSubscriptions: true)) return;
            if (res.CloudConfirmed)
            {
                var status = Loc.Pick(res.Success ? $"已退订并清理「{mod.DisplayName}」" : $"已退订「{mod.DisplayName}」，本地待核对",
                    res.Success ? $"Unsubscribed and cleaned “{mod.DisplayName}”" : $"Unsubscribed from “{mod.DisplayName}”. Local files need review.");
                if (res.Success && res.PreservedFileCount > 0)
                    status += Loc.Pick($"，另保留 {res.PreservedFileCount} 个独立或归属不明的文件",
                        $". Kept {res.PreservedFileCount} separate or unverified files.");
                Activity.Record(ActivityKind.Unsubscribe, status, $"Workshop #{mod.WorkshopId} · {res.LocalCleanupStatus}");
                EndBusy(ref lease);
                if (!await ReloadAfterSwitchWriteAsync(installation, changed: res.Success, unsubscribedId: mod.WorkshopId) ||
                    !IsWorkshopCurrent(accountGeneration)) return;
                if (!res.Success) DiagnosticLogs.Add($"[unsubscribe] {res.Error}");
                ShowToast(res.Success || Loc.IsEnglish ? status : $"{status} · {res.Error}", res.Success ? "success" : "warning");
                return;
            }

            DiagnosticLogs.Add($"[unsubscribe] {res.Error}");
            ShowLocalizedToast($"云端退订未完成（未修改本地文件）：{res.Error}", "Unsubscription was not confirmed. No local files changed. Check the diagnostic log.", "error");
        }
        catch (Exception ex)
        {
            if (!EnsureWorkshopCurrent(accountGeneration)) return;
            ShowLocalizedToast($"云端退订异常（请重新扫描确认订阅与本地状态）：{ex.GetType().Name}: {ex.Message}", $"Unsubscription failed. Refresh to check subscriptions and local files. {ex.Message}", "error");
        }
        finally
        {
            Interlocked.CompareExchange(ref _workshopCloudCts, null, cloud);
            EndBusy(ref lease);
        }
    }
}
