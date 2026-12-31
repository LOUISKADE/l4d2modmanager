using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Optimization;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== SAFEHOUSE PLUG-IN BAY (一键插拔插件舱) ====================
    [ObservableProperty] private bool _isVmtFixInstalled;
    [ObservableProperty] private CoopFastJoinState _coopFastJoinState = CoopFastJoinState.NotInstalled;
    [ObservableProperty] private bool _isVmtFixFilesExpanded;
    [ObservableProperty] private bool _isCoopFastJoinFilesExpanded;

    // 目标 1：本地化免热加载硬链接代理
    [ObservableProperty] private bool _isLocalStagingActive;
    [ObservableProperty] private int _localStagingOutOfSyncCount;

    // 目标 2：外观/音效 VPK 智能合包加速
    [ObservableProperty] private bool _isVpkBundleActive;
    public bool HasVpkBundleFiles => _bundleStatus?.SourceKeys is { Count: > 0 };

    public bool IsCoopFastJoinInstalled => CoopFastJoinState == CoopFastJoinState.Installed;
    public bool IsCoopFastJoinPartial => CoopFastJoinState == CoopFastJoinState.PartiallyInstalled;
    public bool HasAnyCoopFastJoinConfig => IsCoopFastJoinInstalled || IsCoopFastJoinPartial;

    public string VmtFixStateBadgeText => _pluginCheckFailed ? PluginUnknown : IsVmtFixInstalled ? Loc.Pick("已生效", "Active") : Loc.Pick("未安装", "Off");

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Neutral=未安装）。</summary>
    public Tone VmtFixStateTone => IsVmtFixInstalled ? Tone.Ok : Tone.Neutral;

    public bool HasLocalStagingRecords => _stagingStatus is { StagedCount: > 0 } or { RetainedRecordCount: > 0 };
    public string LocalStagingBadgeText => _pluginCheckFailed ? PluginUnknown : IsLocalStagingActive
        ? (LocalStagingOutOfSyncCount > 0 ? Loc.Pick($"有 {LocalStagingOutOfSyncCount} 项待同步", $"{LocalStagingOutOfSyncCount} out of sync") : Loc.Pick("免热加载中", "Active"))
        : HasLocalStagingRecords ? Loc.Pick("已停用并保留", "Retained") : Loc.Pick("未开启", "Off");
    public Tone LocalStagingTone => IsLocalStagingActive
        ? (LocalStagingOutOfSyncCount > 0 ? Tone.Pending : Tone.Ok)
        : HasLocalStagingRecords ? Tone.Pending : Tone.Neutral;

    public string VpkBundleBadgeText => _pluginCheckFailed ? PluginUnknown : IsVpkBundleActive ? Loc.Pick("合包生效中", "Bundled") : Loc.Pick("未合包", "Off");
    public Tone VpkBundleTone => IsVpkBundleActive ? Tone.Ok : Tone.Neutral;

    partial void OnIsLocalStagingActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(LocalStagingBadgeText));
        OnPropertyChanged(nameof(LocalStagingTone));
        NotifyHomeHeroPropertiesChanged();
    }

    partial void OnLocalStagingOutOfSyncCountChanged(int value)
    {
        OnPropertyChanged(nameof(LocalStagingBadgeText));
        OnPropertyChanged(nameof(LocalStagingTone));
    }

    partial void OnIsVpkBundleActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(VpkBundleBadgeText));
        OnPropertyChanged(nameof(VpkBundleTone));
        NotifyHomeHeroPropertiesChanged();
    }

    public string CoopFastJoinStateBadgeText => _pluginCheckFailed ? PluginUnknown : CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => Loc.Pick("已生效", "Active"),
        CoopFastJoinState.PartiallyInstalled => Loc.Pick("部分安装", "Partial"),
        CoopFastJoinState.Unavailable => PluginUnknown,
        _ => Loc.Pick("未安装", "Off"),
    };

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Pending=部分安装 / Neutral=未安装）。</summary>
    public Tone CoopFastJoinStateTone => CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => Tone.Ok,
        CoopFastJoinState.PartiallyInstalled or CoopFastJoinState.Unavailable => Tone.Pending,
        _ => Tone.Neutral,
    };

    public string VmtFixFilesToggleText => IsVmtFixFilesExpanded ? Loc.Pick("收起写入文件明细", "Hide Written Files") : Loc.Pick("查看写入了哪些文件", "Inspect Written Files");
    public string CoopFastJoinFilesToggleText => IsCoopFastJoinFilesExpanded ? Loc.Pick("收起写入文件明细", "Hide Written Files") : Loc.Pick("查看写入了哪些文件", "Inspect Written Files");

    public string VmtFixWrittenFilesText =>
        $"addons\\{SafehousePluginService.VmtFixPatchFileName}\n" +
        Loc.Pick("addonlist.txt 仅登记修复包，原工坊文件保持不变。", "Registers the patch in addonlist.txt. Original Workshop files stay untouched.");

    public string CoopFastJoinWrittenFilesText => Loc.IsEnglish
        ? "cfg\\autoexec.cfg — cl_downloadfilter none + sv_consistency 0\n" +
          "cfg\\listenserver.cfg — sv_consistency 0\n" +
          "Removal keeps the original encoding and line endings. In-game speed has not been verified."
        :
        "cfg\\autoexec.cfg（标记块：cl_downloadfilter none + sv_consistency 0）\n" +
        "cfg\\listenserver.cfg（标记块：sv_consistency 0）\n" +
        "说明：带起止标记块，拔除即完整保留原文件编码与换行；游戏内提速效果未实测。";

    partial void OnIsVmtFixInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(VmtFixStateBadgeText));
        OnPropertyChanged(nameof(VmtFixStateTone));
    }

    partial void OnCoopFastJoinStateChanged(CoopFastJoinState value)
    {
        OnPropertyChanged(nameof(IsCoopFastJoinInstalled));
        OnPropertyChanged(nameof(IsCoopFastJoinPartial));
        OnPropertyChanged(nameof(HasAnyCoopFastJoinConfig));
        OnPropertyChanged(nameof(CoopFastJoinStateBadgeText));
        OnPropertyChanged(nameof(CoopFastJoinStateTone));
    }

    partial void OnIsVmtFixFilesExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(VmtFixFilesToggleText));

    partial void OnIsCoopFastJoinFilesExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(CoopFastJoinFilesToggleText));

    [RelayCommand]
    private void ToggleVmtFixFiles() => IsVmtFixFilesExpanded = !IsVmtFixFilesExpanded;

    [RelayCommand]
    private void ToggleCoopFastJoinFiles() => IsCoopFastJoinFilesExpanded = !IsCoopFastJoinFilesExpanded;

    [RelayCommand]
    private async Task ToggleVmtFixPluginAsync()
    {
        if (IsVmtFixInstalled)
        {
            await RemoveVmtFixPluginAsync();
        }
        else
        {
            await InstallVmtFixPluginAsync();
        }
    }

    private LocalStagingStatus? _stagingStatus;
    private VpkBundleStatus? _bundleStatus;
    private string[]? _lastVmtFixFiles;
    private bool _pluginCheckFailed;

    public bool CanManagePlugins => HasTrustedSnapshot && !_pluginCheckFailed;
    private string PluginCheckFailure => Loc.Pick("检查未完成，请刷新后重试。", "Plugin check failed. Refresh and try again.");
    private string PluginUnknown => Loc.Pick("未确认", "Unknown");

    public string LocalStagingStatusSummary => _pluginCheckFailed ? PluginCheckFailure : _stagingStatus switch
    {
        { RetainedRecordCount: > 0 } kept => Loc.Pick(
            $"加载 {kept.StagedCount} 项，保留 {kept.RetainedRecordCount} 条未生效的接管记录。补齐工坊原件后可选择「恢复工坊加载」。",
            $"{kept.StagedCount} active, {kept.RetainedRecordCount} inactive records retained. Redownload any missing originals, then select Restore Workshop loading."),
        { IsActive: true } status => Loc.Pick(
            $"代理 {status.StagedCount} 项 · 硬链接 {status.HardLinkCount} · 副本 {status.CopyCount} · 待同步 {status.OutOfSyncCount}",
            $"Staged {status.StagedCount} · Hard links {status.HardLinkCount} · Copies {status.CopyCount} · Out of sync {status.OutOfSyncCount}"),
        { } status => Loc.Pick($"可代理 {status.EligibleWorkshopCount} 个工坊包。优先使用硬链接，必要时会复制文件。",
            $"{status.EligibleWorkshopCount} Workshop packages eligible. Uses hard links where possible and copies when needed."),
        _ => Loc.Pick("在本地加载工坊包。优先使用硬链接，必要时会复制文件。", "Load Workshop packages locally with hard links or file copies."),
    };

    public string VpkBundleStatusSummary => _pluginCheckFailed ? PluginCheckFailure : _bundleStatus switch
    {
        { IsActive: true } b => Loc.Pick($"已将 {b.ConsolidatedModCount} 个 MOD 合并为 {b.BundleFileCount} 个 VPK，可随时拆包。",
            $"Combined {b.ConsolidatedModCount} mods into {b.BundleFileCount} VPKs. Unpack to restore the originals."),
        { SourceKeys.Count: > 0 } => Loc.Pick("合包已停用。可拆包清理文件，保留当前原件启停。",
            "Bundle disabled. Unpack to remove its files and keep the current original switches."),
        { } b => Loc.Pick($"可合并 {b.EligibleCandidateCount} 个外观或音效包，共 {b.EligibleCandidateBytes / 1048576d:F1} MiB。",
            $"Eligible cosmetic or audio packages — {b.EligibleCandidateCount} · {b.EligibleCandidateBytes / 1048576d:F1} MiB."),
        _ => Loc.Pick("合并外观与音效包，减少游戏挂载的文件数。", "Combine cosmetic and audio mods to reduce the number of files the game mounts."),
    };

    public string VmtFixStatusSummary => _pluginCheckFailed ? PluginCheckFailure
        : !IsVmtFixInstalled ? Loc.Pick("扫描磁盘上已启用的 MOD，立即安装独立修复包。", "Scan mods enabled on disk and install a separate patch immediately.")
        : _lastVmtFixFiles is { Length: > 0 } files
            ? Loc.Pick($"已修复 {files.Length} 个模型材质。", $"Repaired {files.Length} model materials. ") +
                string.Join(" · ", files.Take(4)) + (files.Length > 4 ? " …" : "")
            : Loc.Pick($"已检测到修复包 {SafehousePluginService.VmtFixPatchFileName}。", $"Found {SafehousePluginService.VmtFixPatchFileName}.");

    private void NotifyPluginStatus()
    {
        OnPropertyChanged(nameof(CanManagePlugins));
        OnPropertyChanged(nameof(VmtFixStatusSummary));
        OnPropertyChanged(nameof(HasLocalStagingRecords));
        OnPropertyChanged(nameof(LocalStagingTone));
        OnPropertyChanged(nameof(LocalStagingStatusSummary));
        OnPropertyChanged(nameof(VpkBundleStatusSummary));
        OnPropertyChanged(nameof(HasVpkBundleFiles));
        OnPropertyChanged(nameof(VmtFixWrittenFilesText));
        OnPropertyChanged(nameof(CoopFastJoinWrittenFilesText));
        OnPropertyChanged(nameof(VmtFixStateBadgeText));
        OnPropertyChanged(nameof(CoopFastJoinStateBadgeText));
        OnPropertyChanged(nameof(LocalStagingBadgeText));
        OnPropertyChanged(nameof(VpkBundleBadgeText));
    }

    private void ClearPluginStatus(bool checkFailed = false)
    {
        _pluginCheckFailed = checkFailed;
        _stagingStatus = null;
        _bundleStatus = null;
        _lastVmtFixFiles = null;
        IsVmtFixInstalled = false;
        CoopFastJoinState = CoopFastJoinState.NotInstalled;
        IsLocalStagingActive = false;
        LocalStagingOutOfSyncCount = 0;
        IsVpkBundleActive = false;
        NotifyPluginStatus();
    }

    [RelayCommand]
    private async Task ToggleCoopFastJoinPluginAsync()
    {
        if (IsCoopFastJoinInstalled)
        {
            await RemoveCoopFastJoinPluginAsync();
        }
        else
        {
            await InstallCoopFastJoinPluginAsync();
        }
    }

    private async Task RefreshSafehousePluginStateAsync(VpkBundleStatus? scannedStatus)
    {
        if (_installation is null)
        {
            ClearPluginStatus();
            return;
        }

        // 合包资格检查会打开启用的 VPK，不能阻塞界面线程。
        var installation = _installation;
        try
        {
            var (vmt, coop, staging, bundle) = await Task.Run(() => (
                _pluginService.IsVmtFixInstalled(installation),
                _pluginService.GetCoopFastJoinState(installation),
                _localStagingService.InspectStatus(installation),
                scannedStatus ?? _vpkBundleService.InspectStatus(installation)));
            if (!ReferenceEquals(installation, _installation)) return;
            _pluginCheckFailed = false;
            if (!vmt) _lastVmtFixFiles = null;
            IsVmtFixInstalled = vmt;
            CoopFastJoinState = coop;
            IsLocalStagingActive = staging.IsActive;
            LocalStagingOutOfSyncCount = staging.OutOfSyncCount;
            _stagingStatus = staging;
            IsVpkBundleActive = bundle.IsActive;
            _bundleStatus = bundle;
            NotifyPluginStatus();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!ReferenceEquals(installation, _installation)) return;
            DiagnosticLogs.Add($"[plugins] {ex.Message}");
            ClearPluginStatus(checkFailed: true);
        }
    }

    [RelayCommand]
    private async Task ToggleLocalStagingPluginAsync()
    {
        if (IsLocalStagingActive)
        {
            await DisableLocalStagingPluginAsync();
        }
        else
        {
            await SyncLocalStagingPluginAsync();
        }
    }

    private void ShowPluginFailure(string? reason, string severity = "error")
    {
        if (!string.IsNullOrWhiteSpace(reason)) DiagnosticLogs.Add($"[plugins] {reason}");
        var detail = reason ?? string.Empty;
        var message = detail switch
        {
            _ when IsGameRunning || detail.Contains("正在运行", StringComparison.Ordinal) =>
                "Exit the game before changing plugins.",
            _ when IsGameDirectoryReadOnly => "The game folder is read-only. Check write access first.",
            _ when !HasTrustedSnapshot => "Choose a game folder and refresh the library before changing plugins.",
            _ when detail.Contains("空间不足", StringComparison.Ordinal) =>
                "Insufficient disk space. Check the diagnostic log for the affected drive and free up space before retrying.",
            _ when detail.Contains("不再参与合包", StringComparison.Ordinal) =>
                "A changed mod is no longer eligible. Choose Unpack to review the current originals first.",
            _ when detail.Contains("至少需要 2 个", StringComparison.Ordinal) =>
                "At least two eligible cosmetic or audio packages are needed to build a bundle.",
            _ when detail.Contains("另一个", StringComparison.Ordinal) =>
                "Another operation is in progress. Wait for it to finish and retry.",
            _ when detail.Contains("未发现", StringComparison.Ordinal) =>
                "No matching files found. Check the enabled mods and refresh the library.",
            _ => "Could not finish the plugin operation. Review the diagnostic log before retrying.",
        };
        ShowLocalizedToast(string.IsNullOrWhiteSpace(detail) ? "插件操作未完成，请查看诊断日志。" : detail, message, severity);
    }

    private void ShowPluginResult(string? raw, string fallback, string english, IReadOnlyList<string>? warnings = null)
    {
        if (raw is not null) DiagnosticLogs.Add($"[plugins] {raw}");
        if (warnings is { Count: > 0 })
            foreach (var warning in warnings) DiagnosticLogs.Add($"[plugins] {warning}");

        if (raw?.StartsWith("配置已提交，暂存备份待确认清理", StringComparison.Ordinal) == true)
        {
            ShowToast(Loc.Pick(raw, "Settings were saved. Review temporary backups in recovery before cleanup."), "warning");
        }
        else if (warnings is { Count: > 0 })
        {
            ShowToast(Loc.Pick($"{raw ?? fallback} 有 {warnings.Count} 项提醒，请查看诊断日志。",
                $"{english} Check the diagnostic log for {warnings.Count} warnings."), "warning");
        }
        else
        {
            ShowToast(Loc.Pick(raw ?? fallback, english), "success");
        }
    }

    // Switching storage changes which physical rows represent a user's choices.
    // An unapplied proxy/bundle edit would otherwise disappear with those rows.
    private bool CanConvertModSwitches(bool workshopOnly)
    {
        if (!HasPendingChanges || !_allMods.Any(m => m.IsModified &&
            (m.IsWorkshop || m.IsLocalStagedProxy || IsBundleOutput(m) || !workshopOnly && !m.IsSafehousePlugin)))
            return true;

        ShowLocalizedToast("此操作会转换磁盘上的 MOD 启停状态。请先应用或放弃草稿。",
            "This operation converts saved mod switches. Apply or discard your draft first.", "warning");
        return false;
    }

    [RelayCommand]
    private async Task SyncLocalStagingPluginAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("开启或同步本地化免热加载");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        if (!CanConvertModSwitches(workshopOnly: true)) return;
        var installation = guard.Installation;
        var lease = BeginBusy("local-staging-sync", Loc.Pick("正在通过 NTFS 硬链接同步工坊 MOD 至本地目录…", "Syncing local Workshop files…"));
        try
        {
            var res = await Task.Run(() => _localStagingService.EnableAndSync(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("开启/同步本地化免热加载", "Synced local Workshop files"), Loc.Pick($"代理 {res.StagedCount} 个工坊 MOD", $"Staged {res.StagedCount} Workshop mods"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "已完成本地化免热加载同步。", $"Staged {res.StagedCount} Workshop mods. Updated {res.UpdatedCount}.", res.Warnings);
                return;
            }

            ShowPluginFailure(res.Error, "warning");
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task DisableLocalStagingPluginAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("还原标准工坊加载模式");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        if (!CanConvertModSwitches(workshopOnly: true)) return;
        var installation = guard.Installation;
        var lease = BeginBusy("local-staging-restore", Loc.Pick("正在还原工坊条目并清理本地硬链接代理…", "Restoring Workshop loading and removing managed copies…"));
        try
        {
            var res = await Task.Run(() => _localStagingService.DisableAndRestore(installation, requireGameStopped: true));
            if (res.MissingOriginals is { } review)
            {
                EndBusy(ref lease);
                var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
                {
                    Title = Loc.Pick("部分工坊原件缺失", "Some Workshop originals are missing"),
                    Message = Loc.Pick("保留这些代理文件和记录，仅停用它们，并将其他可验证的项目还原为工坊加载。是否继续？",
                        "Keep these local files and their records, disable their proxies, and restore the remaining verified items. Continue?"),
                    DetailText = review.WorkshopIds,
                    PrimaryButtonText = Loc.Pick("保留并停用，继续还原", "Keep, disable and restore"),
                    CancelButtonText = Loc.Pick("取消", "Cancel"),
                    DefaultFocus = ConfirmDefaultFocus.Cancel,
                    Tone = Tone.Pending,
                });
                if (choice != ConfirmResult.Primary || IsBusy || IsLaunchPending || IsGameRunning) return;
                if (!CanConvertModSwitches(workshopOnly: true)) return;
                var current = _targetGuard.ValidateGameMutation("还原标准工坊加载模式");
                if (!current.Allowed || !ReferenceEquals(installation, current.Installation))
                {
                    ShowPluginFailure(current.Reason, "warning");
                    return;
                }
                lease = BeginBusy("local-staging-restore", Loc.Pick("正在还原工坊条目…", "Restoring Workshop items…"));
                res = await Task.Run(() => _localStagingService.DisableAndRestore(installation, requireGameStopped: true, keepMissing: review));
            }
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("还原标准工坊加载模式", "Restored Workshop loading"), Loc.Pick($"还原 {res.RestoredCount} 项", $"Restored {res.RestoredCount}"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "已还原为标准工坊加载模式。", $"Restored {res.RestoredCount} Workshop mods. Unverified files were kept.", res.Warnings);
                return;
            }

            ShowPluginFailure(res.Error, "error");
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task ToggleVpkBundlePluginAsync()
    {
        if (IsVpkBundleActive)
        {
            await RemoveVpkBundlesAsync();
        }
        else
        {
            await BuildVpkBundlesAsync();
        }
    }

    [RelayCommand]
    private async Task BuildVpkBundlesAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("执行外观/音效 VPK 合包加速");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        if (!CanConvertModSwitches(workshopOnly: false)) return;
        var installation = guard.Installation;
        var lease = BeginBusy("vpk-bundle-build", Loc.Pick("正在流式无损合并安全的外观/音效小包…", "Combining eligible cosmetic and audio packages…"));
        try
        {
            var res = await Task.Run(() => _vpkBundleService.BuildBundles(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("开启 VPK 合包加速", "Bundled VPKs"), Loc.Pick($"合并 {res.ConsolidatedModCount} 个小包为 {res.BundleFileCount} 个大包", $"{res.ConsolidatedModCount} mods · {res.BundleFileCount} VPKs"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "合包加速完成。", $"Combined {res.ConsolidatedModCount} mods into {res.BundleFileCount} VPKs.");
                return;
            }

            ShowPluginFailure(res.Error, "warning");
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RemoveVpkBundlesAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("拆包还原原始 MOD");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        if (!CanConvertModSwitches(workshopOnly: false)) return;
        var installation = guard.Installation;
        var lease = BeginBusy("vpk-bundle-remove", Loc.Pick("正在拆包并还原所有原始外观/音效 MOD…", "Restoring the original cosmetic and audio mods…"));
        try
        {
            var res = await Task.Run(() => _vpkBundleService.RemoveBundles(installation, requireGameStopped: true));
            if (res.UpdatedOriginals is { } review)
            {
                EndBusy(ref lease);
                var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
                {
                    Title = Loc.Pick("拆包并启用更新后的原件？", "Unpack and enable updated originals?"),
                    Message = Loc.Pick("下列 MOD 在合包后已更新，可能包含新脚本或配置。拆包将清理合包并启用现有原件，不会覆盖原件。",
                        "These mods changed after bundling and may include new scripts or settings. Unpacking removes the bundle and enables the current originals without overwriting them."),
                    DetailText = review.Keys,
                    PrimaryButtonText = Loc.Pick("拆包并启用原件", "Unpack and enable"),
                    CancelButtonText = Loc.Pick("取消", "Cancel"),
                    DefaultFocus = ConfirmDefaultFocus.Cancel,
                    Tone = Tone.Pending,
                });
                if (choice != ConfirmResult.Primary || IsBusy || IsLaunchPending || IsGameRunning) return;
                if (!CanConvertModSwitches(workshopOnly: false)) return;
                var current = _targetGuard.ValidateGameMutation("拆包还原原始 MOD");
                if (!current.Allowed || !ReferenceEquals(installation, current.Installation))
                {
                    ShowPluginFailure(current.Reason, "warning");
                    return;
                }
                lease = BeginBusy("vpk-bundle-remove", Loc.Pick("正在核对并拆包…", "Checking and unpacking…"));
                res = await Task.Run(() => _vpkBundleService.RemoveBundles(installation, reviewed: review));
            }
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("拆包还原原始 MOD", "Restored original mods"), Loc.Pick($"还原 {res.ConsolidatedModCount} 项", $"Restored {res.ConsolidatedModCount}"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "已拆包。", res.ConsolidatedModCount == 0
                        ? "Removed the disabled bundle and kept the original switches."
                        : $"Restored {res.ConsolidatedModCount} original mods.");
                return;
            }

            ShowPluginFailure(res.Error, "error");
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task InstallVmtFixPluginAsync()
    {
        if (IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation("安装着色器修复插件");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        if (HasPendingChanges)
        {
            ShowLocalizedToast("材质补丁只使用磁盘上已启用的 MOD。请先应用或放弃草稿。",
                "The patch uses mods enabled on disk. Apply or discard your draft first.", "warning");
            return;
        }
        var installation = guard.Installation;
        var lease = BeginBusy("plugin-vmt-install", Loc.Pick("正在扫描启用 MOD 中的坏模型材质并生成安全屋修复 MOD…", "Checking model materials and building a repair patch…"));
        try
        {
            var enabledVpks = _allMods
                .Where(m => m.DiskEnabled
                            && !m.IsSafehousePlugin
                            && !m.HasProblem
                            && !string.IsNullOrWhiteSpace(m.PrimaryPath)
                            && OperationTargetGuard.IsPathInsideRoot(installation.InstallRoot, m.PrimaryPath))
                .Select(m => m.PrimaryPath!)
                .ToList();

            var res = await Task.Run(() => _pluginService.InstallVmtFixMod(installation, enabledVpks, requireGameStopped: true));
            if (res.Success)
            {
                _lastVmtFixFiles = res.Details.ToArray();
                OnPropertyChanged(nameof(VmtFixStatusSummary));
                Activity.Record(ActivityKind.Plugin, Loc.Pick("安装着色器修复插件", "Created shader repair patch"), Loc.Pick($"修复 {res.AffectedCount} 个模型材质", $"Repaired {res.AffectedCount} model materials"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "已插上安全屋着色器修复 MOD。", $"Repaired {res.AffectedCount} model materials.");
                return;
            }

            ShowPluginFailure(res.Error, "warning");
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RemoveVmtFixPluginAsync()
    {
        if (IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation("拔除着色器修复插件");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-vmt-remove", Loc.Pick("正在拔除安全屋着色器修复 MOD…", "Removing the shader repair patch…"));
        try
        {
            var res = await Task.Run(() => _pluginService.RemoveVmtFixMod(installation, requireGameStopped: true));
            if (res.Success)
            {
                _lastVmtFixFiles = null;
                OnPropertyChanged(nameof(VmtFixStatusSummary));
                Activity.Record(ActivityKind.Plugin, Loc.Pick("拔除着色器修复插件", "Removed shader repair patch"));
                EndBusy(ref lease);
                if (await ReloadAfterSwitchWriteAsync(installation))
                    ShowPluginResult(res.Message, "已拔除安全屋着色器修复 MOD。", "Removed the shader repair patch.");
                return;
            }

            ShowPluginFailure(res.Error);
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task InstallCoopFastJoinPluginAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("开启联机秒进优化插件");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-coop-install", Loc.Pick("正在安全写入联机秒进配置块…", "Updating co-op settings…"));
        try
        {
            var res = await Task.Run(() => _pluginService.InstallCoopFastJoin(installation, requireGameStopped: true));
            CoopFastJoinState = await Task.Run(() => _pluginService.GetCoopFastJoinState(installation));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("开启联机秒进优化插件", "Co-op settings applied."));
                ShowPluginResult(res.Message, "已插上联机秒进防卡顿插件。", "Co-op settings applied.");
            }
            else ShowPluginFailure(res.Error);
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RemoveCoopFastJoinPluginAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("拔除联机秒进优化插件");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowPluginFailure(guard.Reason, "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-coop-remove", Loc.Pick("正在安全拔除联机秒进配置块…", "Removing managed co-op settings…"));
        try
        {
            var res = await Task.Run(() => _pluginService.RemoveCoopFastJoin(installation, requireGameStopped: true));
            CoopFastJoinState = await Task.Run(() => _pluginService.GetCoopFastJoinState(installation));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, Loc.Pick("拔除联机秒进优化插件", "Removed managed co-op settings."));
                ShowPluginResult(res.Message, "已拔除联机秒进防卡顿插件。", "Removed managed co-op settings.");
            }
            else ShowPluginFailure(res.Error);
        }
        catch (Exception ex)
        {
            ShowPluginFailure(ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }
}
