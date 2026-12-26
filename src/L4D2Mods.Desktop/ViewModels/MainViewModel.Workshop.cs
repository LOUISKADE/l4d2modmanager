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

    private async Task RunPostScanBackgroundWorkshopTasksAsync(GameInstallation installation, IReadOnlyList<string> missingMetaIds)
    {
        if (!AutoSyncWorkshop) return;
        CancelAutomaticSync();
        using var source = new CancellationTokenSource();
        _autoSyncCts = source;
        var token = source.Token;
        try
        {
            if (Volatile.Read(ref _shutdownExecuted) != 0)
            {
                return;
            }

            // 1) 若还有未拉取过工坊名称且未处于 24h 下架冷却期的条目，先后台静默补全
            if (missingMetaIds.Count > 0)
            {
                await SyncWorkshopMetadataInternalAsync(missingMetaIds, silent: true, expectedInstallRoot: installation.InstallRoot, token: token);
            }

            if (Volatile.Read(ref _shutdownExecuted) != 0)
            {
                return;
            }

            // 2) 检测 Steam 本地 550_subscriptions.vdf 中的新订阅 / 待更新项（D 通道）
            token.ThrowIfCancellationRequested();
            await RefreshPendingSubscriptionsAsync(installation, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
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
        if (_installation is null || !HasTrustedSnapshot) return;

        var ids = _allMods
            .Where(m => (m.IsWorkshop || m.IsLocalStagedProxy) && !string.IsNullOrWhiteSpace(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (ids.Count == 0)
        {
            ShowToast("已刷新本地 MOD 列表（当前库里没有可查询的 Steam 工坊条目）。", "info");
            return;
        }

        await SyncWorkshopMetadataInternalAsync(ids, silent: false, expectedInstallRoot: _installation?.InstallRoot);
    }

    private async Task SyncWorkshopMetadataInternalAsync(IReadOnlyList<string> ids, bool silent, string? expectedInstallRoot = null, CancellationToken token = default)
    {
        var generation = Interlocked.Increment(ref _workshopSyncGeneration);

        if (!silent)
        {
            StatusLine = $"正在向 Steam 工坊同步 {ids.Count} 项名称与更新状态…";
        }

        try
        {
            var sync = await _fetchWorkshopMetadata(ids, token);
            token.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _workshopSyncGeneration)) return;

            if (Volatile.Read(ref _shutdownExecuted) != 0)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(expectedInstallRoot)
                && (_installation is null || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, expectedInstallRoot)))
            {
                return;
            }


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
            if (generation != Volatile.Read(ref _workshopSyncGeneration)) return;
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
                ReportBackgroundFailure($"工坊同步失败：{sync.Error}");

                DiagnosticLogs.Add($"[workshop-sync] 同步失败：{sync.Error}");
            }

            if (!silent)
            {
                if (_installation is not null)
                {
                    await RefreshPendingSubscriptionsAsync(_installation, token);
                }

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
                            : $"已刷新本地目录并同步 {sync.UpdatedCount} 项工坊名称{nodeNote}，全部订阅均已就绪。";
                    ShowToast(msg, (RemoteUpdateCount > 0 || PendingSyncItems.Count > 0) ? "warning" : "success");
                    StatusLine = msg;
                }
                else
                {
                    var warn = $"已刷新本地目录，但连接 Steam 工坊 API 失败（已保留本地离线效果标注）：{sync.Error}";
                    ShowToast(warn, "warning");
                    StatusLine = warn;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _workshopSyncGeneration)) return;
            // v3.0 B4：后台异常显式进入状态胶囊与诊断日志，不静默吞掉
            ReportBackgroundFailure($"工坊同步异常：{ex.Message}");

            DiagnosticLogs.Add($"[workshop-sync] 同步异常：{ex.GetType().Name}: {ex.Message}");
            if (!silent)
            {
                var warn = $"连接 Steam 工坊 API 异常（已保留本地列表）：{ex.Message}";
                ShowToast(warn, "warning");
                StatusLine = warn;
            }
        }
    }

    /// <summary>
    /// D 通道：读取 Steam\userdata\&lt;uid&gt;\ugc\550_subscriptions.vdf，
    /// 找出「已订阅但 addons\workshop 里尚未下载」以及「远端有新版」的条目。
    /// </summary>
    private async Task RefreshPendingSubscriptionsAsync(GameInstallation? targetInstallation = null, CancellationToken token = default)
    {
        var installation = targetInstallation ?? _installation;
        if (installation is null || _lastDetection is null || !_targetGuard.HasTrustedSnapshot) return;
        var steamRoot = _lastDetection.SteamRoot;
        var account = _lastDetection.Account;

        var snapshot = await Task.Run(() =>
            _subscriptionReader.Read(steamRoot, account), token);
        token.ThrowIfCancellationRequested();

        if (_installation is null || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, installation.InstallRoot))
        {
            return;
        }

        PendingSyncItems.Clear();
        _targetGuard.ClearPendingSync();

        if (!snapshot.Found)
        {
            OnPropertyChanged(nameof(HasPendingSync));
            return;
        }

        // 本地代理 _lm_<id>.vpk 与原工坊 workshop\<id>.vpk 可共享同一 WorkshopId，改用 HashSet 杜绝键重复异常
        var localWorkshopIds = _allMods
            .Where(m => !string.IsNullOrWhiteSpace(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .ToHashSet(StringComparer.Ordinal);

        var missingIds = snapshot.Items
            .Where(s => !s.DisabledLocally && !localWorkshopIds.Contains(s.WorkshopId))
            .Select(s => s.WorkshopId)
            .ToList();

        var outdatedIds = _allMods
            .Where(m => m.IsWorkshop && m.HasRemoteUpdate && !string.IsNullOrWhiteSpace(m.WorkshopId))
            .Select(m => m.WorkshopId!)
            .ToList();

        var candidateIds = missingIds.Concat(outdatedIds).Distinct(StringComparer.Ordinal).ToList();
        if (candidateIds.Count == 0)
        {
            OnPropertyChanged(nameof(HasPendingSync));
            return;
        }

        // 拉取这些待同步条目的官方元数据（含 file_url 与 file_size）；统一走可注入委托避免测试期外网泄漏
        var sync = await _fetchWorkshopMetadata(candidateIds, token);
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _shutdownExecuted) != 0
            || _installation is null
            || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, installation.InstallRoot))
        {
            return;
        }

        long totalBytes = 0;

        foreach (var id in candidateIds)
        {
            sync.Items.TryGetValue(id, out var meta);
            var isNew = missingIds.Contains(id);
            var size = meta?.FileSize ?? 0;
            totalBytes += size;

            PendingSyncItems.Add(new PendingSyncItemViewModel
            {
                WorkshopId = id,
                Title = meta?.Title ?? $"工坊 #{id}",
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

        PendingSyncBannerText = $"检测到 {PendingSyncItems.Count} 个游戏外订阅 / 待更新 MOD（共 {sizeText}）—— 可直接预下载到游戏目录，启动 L4D2 免等待！";
        OnPropertyChanged(nameof(HasPendingSync));
    }

    [RelayCommand]
    private async Task PrefetchAllPendingAsync()
    {
        if (PendingSyncItems.Count == 0 || IsPrefetching || IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation(
            "预下载工坊 MOD",
            scopedArtifactInstallRoot: _targetGuard.PendingSyncInstallRoot,
            scopedArtifactLabel: "待预下载队列",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许执行预下载。", "warning");
            return;
        }

        var installation = guard.Installation;

        // 与扫描/写配置/导入共用 BusyLease 互斥：下载期间禁止另一条路径改 addonlist。
        var lease = BeginBusy("prefetch", "正在从 Steam 官方 CDN 预下载并校验 MOD…");
        IsPrefetching = true;
        PrefetchPercent = 0;
        _prefetchCts = new CancellationTokenSource();
        var ct = _prefetchCts.Token;

        var items = PendingSyncItems.ToList();
        var succeeded = 0;
        var unverified = 0;
        var failed = new List<string>();

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = items[i];

                if (item.Metadata is null || string.IsNullOrWhiteSpace(item.Metadata.FileUrl))
                {
                    // 再尝试刷一次最新元数据拿直链
                    var fresh = await _workshopClient.FetchAndCacheAsync(new[] { item.WorkshopId }, ct);
                    fresh.Items.TryGetValue(item.WorkshopId, out var freshMeta);
                    item.Metadata = freshMeta;
                }

                if (item.Metadata is null || string.IsNullOrWhiteSpace(item.Metadata.FileUrl))
                {
                    failed.Add($"{item.Title}（无官方 CDN 直链）");
                    continue;
                }

                var index = i + 1;
                var total = items.Count;
                var progress = new Progress<PrefetchProgress>(p =>
                {
                    PrefetchPercent = p.Percent;
                    var mbDone = p.BytesDownloaded / 1024.0 / 1024.0;
                    var mbTotal = p.TotalBytes / 1024.0 / 1024.0;
                    var speed = p.BytesPerSecond / 1024.0 / 1024.0;
                    PrefetchProgressText = $"[{index}/{total}] {p.Title} · {p.Stage} {mbDone:F1} / {mbTotal:F1} MB ({speed:F1} MB/s)";
                });

                var res = await _prefetcher.DownloadAndInstallAsync(
                    installation,
                    item.Metadata,
                    enableInAddonList: item.RegisterNewSubscription,
                    requireGameStopped: true,
                    progress: progress,
                    cancellationToken: ct);

                if (res.Success)
                {
                    succeeded++;
                    if (res.VersionUnverified)
                    {
                        unverified++;
                    }
                }
                else
                {
                    var detail = res.DiskSpaceEstimate is { HasSufficientSpace: false } est
                        ? (est.InsufficientSpaceMessage ?? res.Error)
                        : res.Error;
                    failed.Add($"{item.Title}（{detail}）");
                }
            }

            var feedback = SharePackFeedbackCoordinator.BuildPendingPrefetchFeedback(succeeded, unverified, failed);
            ShowToast(feedback.Message, feedback.Severity);
        }
        catch (OperationCanceledException)
        {
            ShowToast("已取消预下载（未完成的临时文件已清理）。", "info");
        }
        catch (Exception ex)
        {
            ShowToast($"预下载异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            IsPrefetching = false;
            EndBusy(ref lease);
            PrefetchPercent = 0;
            PrefetchProgressText = string.Empty;
            _prefetchCts?.Dispose();
            _prefetchCts = null;
        }

        if (succeeded > 0)
        {
            await LoadAndIndexAsync(installation.InstallRoot);
        }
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
            ShowToast("当前有扫描或写入操作正在进行，请稍候再下载缺失 MOD。", "warning");
            return;
        }

        var guard = _targetGuard.ValidateGameMutation(
            "下载联机包缺失工坊 MOD",
            scopedArtifactInstallRoot: _targetGuard.LoadedPackInstallRoot,
            scopedArtifactLabel: "已载入的联机包清单",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许下载缺失 MOD。", "warning");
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
            ShowToast("没有需要云端下载的工坊 MOD。", "info");
            return;
        }

        if (SteamLocator.IsProcessRunning("left4dead2"))
        {
            ShowToast("L4D2 正在运行，请先退出游戏后再一键下载缺失的工坊 MOD。", "warning");
            return;
        }

        var lease = BeginBusy("prefetch-pack", "正在从 Steam 官方 CDN 下载缺失的工坊 MOD…");
        IsPrefetching = true;
        PrefetchPercent = 0;
        PrefetchProgressText = $"正在从 Steam 创意工坊获取 {missingIds.Count} 个缺失 MOD 的官方下载地址…";
        _prefetchCts = new CancellationTokenSource();

        try
        {
            var ct = _prefetchCts.Token;
            var sync = await _workshopClient.FetchAndCacheAsync(missingIds, ct);
            var manifestByWid = LoadedManifest?.Items
                .Where(m => !string.IsNullOrWhiteSpace(m.WorkshopId))
                .GroupBy(m => m.WorkshopId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                ?? new Dictionary<string, L4D2Mods.Core.Packing.ModPackItem>(StringComparer.Ordinal);

            var ok = 0;
            var configApplied = 0;
            var unverified = 0;
            var mismatched = 0;
            var fail = 0;
            var failedNames = new List<string>();

            for (var i = 0; i < missingIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var id = missingIds[i];
                if (!sync.Items.TryGetValue(id, out var meta) || string.IsNullOrWhiteSpace(meta.FileUrl))
                {
                    fail++;
                    failedNames.Add(id);
                    continue;
                }

                manifestByWid.TryGetValue(id, out var manifestItem);
                var primaryMember = manifestItem?.Members.FirstOrDefault();
                var desiredEnabled = manifestItem?.Enabled ?? true;
                var expectedSha = primaryMember?.Sha256;
                long? expectedBytes = primaryMember is { Bytes: > 0 } ? primaryMember.Bytes : null;

                var idx = i + 1;
                var total = missingIds.Count;
                var progress = new Progress<PrefetchProgress>(p =>
                {
                    PrefetchPercent = p.Percent;
                    var mbDone = p.BytesDownloaded / 1024.0 / 1024.0;
                    var mbTotal = p.TotalBytes / 1024.0 / 1024.0;
                    var speed = p.BytesPerSecond / 1024.0 / 1024.0;
                    PrefetchProgressText = $"[{idx}/{total}] {p.Title} · {p.Stage} {mbDone:F1} / {mbTotal:F1} MB ({speed:F1} MB/s)";
                });

                var res = await _prefetcher.DownloadAndInstallAsync(
                    installation,
                    meta,
                    enableInAddonList: desiredEnabled,
                    requireGameStopped: true,
                    progress: progress,
                    cancellationToken: ct,
                    desiredEnabledState: desiredEnabled,
                    expectedSha256: expectedSha,
                    expectedBytes: expectedBytes,
                    overwriteExisting: false,
                    allowVersionMismatch: AllowLatestWorkshopVersion,
                    installAsLocalProxy: ImportWorkshopAsLocalProxy);

                if (res.Success)
                {
                    ok++;
                    if (res.ConfigApplied) configApplied++;
                    if (res.VersionUnverified) unverified++;
                }
                else if (res.VersionMismatch)
                {
                    mismatched++;
                    failedNames.Add($"{(string.IsNullOrWhiteSpace(meta.Title) ? id : meta.Title)}(版本差异未采用)");
                }
                else
                {
                    fail++;
                    var detail = res.DiskSpaceEstimate is { HasSufficientSpace: false } est
                        ? (est.InsufficientSpaceMessage ?? res.Error)
                        : res.Error;
                    failedNames.Add($"{(string.IsNullOrWhiteSpace(meta.Title) ? id : meta.Title)}({detail})");
                }
            }

            PrefetchPercent = 100;
            var packPrefetchFeedback = SharePackFeedbackCoordinator.BuildPackPrefetchFeedback(
                ok,
                configApplied,
                unverified,
                mismatched,
                fail,
                failedNames);
            ShowToast(packPrefetchFeedback.Message, packPrefetchFeedback.Severity);

            IsPrefetching = false;
            EndBusy(ref lease);
            var reloadPackPath = LoadedPackPath;
            await LoadAndIndexAsync(installation.InstallRoot);
            if (!string.IsNullOrWhiteSpace(reloadPackPath) && File.Exists(reloadPackPath))
            {
                await LoadPackForImportAsync(reloadPackPath);
            }
        }
        catch (OperationCanceledException)
        {
            ShowToast("已取消云端下载。", "info");
        }
        catch (Exception ex)
        {
            ShowToast($"云端下载失败：{ex.Message}", "error");
        }
        finally
        {
            IsPrefetching = false;
            EndBusy(ref lease);
            PrefetchProgressText = string.Empty;
            _prefetchCts?.Dispose();
            _prefetchCts = null;
        }
    }

    [RelayCommand]
    private async Task UnsubscribeWorkshopModAsync(ModItemViewModel? mod)
    {
        mod ??= SelectedMod;
        if (mod is null || !mod.IsWorkshop || string.IsNullOrWhiteSpace(mod.WorkshopId) || IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation("云端退订并清理本地 MOD");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许退订清理。", "warning");
            return;
        }

        if (!_allMods.Contains(mod))
        {
            ShowToast("该 MOD 不属于当前已加载的游戏目录快照，已阻止退订清理。", "warning");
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
        var detail = WorkshopAccountHint() + "\n\n" + Loc.Pick(
            "Steam 确认退订后会同步本地状态。只有账号、订阅记录、配置和文件都能核对时，管理器才会停用并清理本地文件。其他账号仍订阅时将保留共用文件。Steam 也可能自行移除文件。",
            "Steam may remove the files after confirming. The manager only disables and cleans verified files when the account, subscription list and local state agree. Files shared by another local account are kept.");
        if (dependentRuleCount > 0)
            detail += Loc.Pick($"\n\n{dependentRuleCount} 条覆盖规则依赖此 MOD。退订不会自动撤销已生成的覆盖补丁。",
                $"\n\n{dependentRuleCount} override rules depend on this mod. Existing patches will remain.");

        var confirm = await _dialogService.ConfirmAsync(new ConfirmRequest
        {
            Title = Loc.Pick("确认 Steam 退订", "Unsubscribe from Steam Workshop"),
            Message = Loc.Pick($"退订「{mod.DisplayName}」并清理本地副本？", $"Unsubscribe from “{mod.DisplayName}” and clean the local copy?"),
            DetailText = $"#{mod.WorkshopId}\n{detail}",
            PrimaryButtonText = Loc.Pick("确认退订并清理", "Unsubscribe and clean"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Danger, IsDestructive = true, DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (confirm != ConfirmResult.Primary) return;
        var current = _targetGuard.ValidateGameMutation("退订工坊 MOD");
        if (IsBusy || !current.Allowed || !ReferenceEquals(installation, current.Installation)
            || account != _lastDetection?.Account || !_allMods.Contains(mod))
        {
            ShowToast(Loc.Pick("游戏库、账号或运行状态已变化，请重新确认。", "The library or Steam session changed. Review again."), "warning");
            return;
        }

        var lease = BeginBusy("unsubscribe", $"正在三阶段确认退订「{mod.DisplayName}」(#{mod.WorkshopId})…");

        try
        {
            var res = await _unsubscriber.UnsubscribeAndCleanAsync(
                installation,
                mod.WorkshopId,
                steamRoot,
                account,
                requireGameStopped: true);

            if (res.CloudConfirmed)
            {
                var status = Loc.Pick(res.Success ? $"已退订并清理「{mod.DisplayName}」" : $"已退订「{mod.DisplayName}」，本地待核对",
                    res.Success ? $"Unsubscribed and cleaned “{mod.DisplayName}”" : $"Unsubscribed from “{mod.DisplayName}”. Local files need review.");
                Activity.Record(ActivityKind.Unsubscribe, status, $"Workshop #{mod.WorkshopId} · {res.LocalCleanupStatus}");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                ShowToast(res.Success ? status : $"{status} · {res.Error}", res.Success ? "success" : "warning");
                return;
            }

            ShowToast($"云端退订未完成（未修改本地文件）：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"云端退订异常（请重新扫描确认订阅与本地状态）：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }
}
