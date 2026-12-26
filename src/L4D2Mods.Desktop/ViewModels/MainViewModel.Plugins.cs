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
    [ObservableProperty] private string _vmtFixStatusSummary = "可扫描启用 MOD 中错写为 LightmappedGeneric 的模型材质并一键生成独立修复 MOD。";
    [ObservableProperty] private bool _isVmtFixFilesExpanded;
    [ObservableProperty] private bool _isCoopFastJoinFilesExpanded;

    // 目标 1：本地化免热加载硬链接代理
    [ObservableProperty] private bool _isLocalStagingActive;
    [ObservableProperty] private int _localStagingOutOfSyncCount;
    [ObservableProperty] private string _localStagingStatusSummary = "把已启用工坊 VPK 零空间硬链接至 addons 根目录，消除进游戏主菜单热加载等待与离线清表。";

    // 目标 2：外观/音效 VPK 智能合包加速
    [ObservableProperty] private bool _isVpkBundleActive;
    [ObservableProperty] private string _vpkBundleStatusSummary = "按优先级将零散外观/音效小包无损合并为 1~2 个大包，缩短引擎挂载链，随时可一键拆包还原。";

    public bool IsCoopFastJoinInstalled => CoopFastJoinState == CoopFastJoinState.Installed;
    public bool IsCoopFastJoinPartial => CoopFastJoinState == CoopFastJoinState.PartiallyInstalled;
    public bool HasAnyCoopFastJoinConfig => CoopFastJoinState != CoopFastJoinState.NotInstalled;

    public string VmtFixStateBadgeText => IsVmtFixInstalled ? Loc.Pick("已生效", "Active") : Loc.Pick("未安装", "Off");

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Neutral=未安装）。</summary>
    public Tone VmtFixStateTone => IsVmtFixInstalled ? Tone.Ok : Tone.Neutral;

    public string LocalStagingBadgeText => IsLocalStagingActive
        ? (LocalStagingOutOfSyncCount > 0 ? Loc.Pick($"有 {LocalStagingOutOfSyncCount} 项待同步", $"{LocalStagingOutOfSyncCount} out of sync") : Loc.Pick("免热加载中", "Active"))
        : Loc.Pick("未开启", "Off");
    public Tone LocalStagingTone => IsLocalStagingActive
        ? (LocalStagingOutOfSyncCount > 0 ? Tone.Pending : Tone.Ok)
        : Tone.Neutral;

    public string VpkBundleBadgeText => IsVpkBundleActive ? Loc.Pick("合包生效中", "Bundled") : Loc.Pick("未合包", "Off");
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

    public string CoopFastJoinStateBadgeText => CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => Loc.Pick("已生效", "Active"),
        CoopFastJoinState.PartiallyInstalled => Loc.Pick("部分安装", "Partial"),
        _ => Loc.Pick("未安装", "Off"),
    };

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Pending=部分安装 / Neutral=未安装）。</summary>
    public Tone CoopFastJoinStateTone => CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => Tone.Ok,
        CoopFastJoinState.PartiallyInstalled => Tone.Pending,
        _ => Tone.Neutral,
    };

    public string VmtFixFilesToggleText => IsVmtFixFilesExpanded ? Loc.Pick("收起写入文件明细", "Hide Written Files") : Loc.Pick("查看写入了哪些文件", "Inspect Written Files");
    public string CoopFastJoinFilesToggleText => IsCoopFastJoinFilesExpanded ? Loc.Pick("收起写入文件明细", "Hide Written Files") : Loc.Pick("查看写入了哪些文件", "Inspect Written Files");

    public string VmtFixWrittenFilesText =>
        $"addons\\{SafehousePluginService.VmtFixPatchFileName}\n" +
        "addonlist.txt（仅登记该独立修复条目；原工坊 VPK 零修改，随时可一键拔除）";

    public string CoopFastJoinWrittenFilesText =>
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

    private string? _lastVmtFixDetailedSummary;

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
            IsVmtFixInstalled = false;
            CoopFastJoinState = CoopFastJoinState.NotInstalled;
            IsLocalStagingActive = false;
            LocalStagingOutOfSyncCount = 0;
            IsVpkBundleActive = false;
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
            IsVmtFixInstalled = vmt;
            CoopFastJoinState = coop;
            IsLocalStagingActive = staging.IsActive;
            LocalStagingOutOfSyncCount = staging.OutOfSyncCount;
            LocalStagingStatusSummary = staging.Summary;
            IsVpkBundleActive = bundle.IsActive;
            VpkBundleStatusSummary = bundle.Summary;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!ReferenceEquals(installation, _installation)) return;
            DiagnosticLogs.Add($"[plugins] {ex.Message}");
            VpkBundleStatusSummary = LocalStagingStatusSummary = Loc.Pick("检查失败，请刷新重试。", "Check failed. Refresh and try again.");
            return;
        }
        if (IsVmtFixInstalled)
        {
            VmtFixStatusSummary = !string.IsNullOrWhiteSpace(_lastVmtFixDetailedSummary)
                ? _lastVmtFixDetailedSummary
                : $"独立插件 addons\\{SafehousePluginService.VmtFixPatchFileName} 正在生效，已修正坏模型材质，随时可一键拔除。";
        }
        else
        {
            _lastVmtFixDetailedSummary = null;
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

    [RelayCommand]
    private async Task SyncLocalStagingPluginAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("开启或同步本地化免热加载");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许写入。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("local-staging-sync", "正在通过 NTFS 硬链接同步工坊 MOD 至本地目录…");
        try
        {
            var res = await Task.Run(() => _localStagingService.EnableAndSync(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "开启/同步本地化免热加载", $"代理 {res.StagedCount} 个工坊 MOD");
                ShowToast(res.Message ?? "已完成本地化免热加载同步。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast(res.Error ?? "本地化同步失败。", "warning");
        }
        catch (Exception ex)
        {
            ShowToast($"本地化同步异常：{ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许还原。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("local-staging-restore", "正在还原工坊条目并清理本地硬链接代理…");
        try
        {
            var res = await Task.Run(() => _localStagingService.DisableAndRestore(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "还原标准工坊加载模式", $"还原 {res.RestoredCount} 项");
                ShowToast(res.Message ?? "已还原为标准工坊加载模式。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast(res.Error ?? "还原失败。", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"还原异常：{ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许合包。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("vpk-bundle-build", "正在流式无损合并安全的外观/音效小包…");
        try
        {
            var res = await Task.Run(() => _vpkBundleService.BuildBundles(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "开启 VPK 合包加速", $"合并 {res.ConsolidatedModCount} 个小包为 {res.BundleFileCount} 个大包");
                ShowToast(res.Message ?? "合包加速完成。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast(res.Error ?? "合包失败。", "warning");
        }
        catch (Exception ex)
        {
            ShowToast($"合包异常：{ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许拆包。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("vpk-bundle-remove", "正在拆包并还原所有原始外观/音效 MOD…");
        try
        {
            var res = await Task.Run(() => _vpkBundleService.RemoveBundles(installation, requireGameStopped: true));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "拆包还原原始 MOD", $"还原 {res.ConsolidatedModCount} 项");
                ShowToast(res.Message ?? "已一键拆包还原。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast(res.Error ?? "拆包还原失败。", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"拆包异常：{ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许安装插件。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-vmt-install", "正在扫描启用 MOD 中的坏模型材质并生成安全屋修复 MOD…");
        try
        {
            var enabledVpks = _allMods
                .Where(m => m.DraftEnabled
                            && !m.IsSafehousePlugin
                            && !string.IsNullOrWhiteSpace(m.PrimaryPath)
                            && OperationTargetGuard.IsPathInsideRoot(installation.InstallRoot, m.PrimaryPath))
                .Select(m => m.PrimaryPath!)
                .ToList();

            var res = await Task.Run(() => _pluginService.InstallVmtFixMod(installation, enabledVpks, requireGameStopped: true));
            if (res.Success)
            {
                _lastVmtFixDetailedSummary = $"已修复 {res.AffectedCount} 个模型材质：{string.Join("；", res.Details.Take(4))}{(res.Details.Count > 4 ? " 等" : "")}";
                VmtFixStatusSummary = _lastVmtFixDetailedSummary;
                Activity.Record(ActivityKind.Plugin, "安装着色器修复插件", $"修复 {res.AffectedCount} 个模型材质");
                ShowToast(res.Message ?? "已插上安全屋着色器修复 MOD。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast(res.Error ?? "生成修复 MOD 失败。", "warning");
        }
        catch (Exception ex)
        {
            ShowToast($"生成修复 MOD 异常：{ex.GetType().Name}: {ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许拔除插件。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-vmt-remove", "正在拔除安全屋着色器修复 MOD…");
        try
        {
            var res = await Task.Run(() => _pluginService.RemoveVmtFixMod(installation, requireGameStopped: true));
            if (res.Success)
            {
                _lastVmtFixDetailedSummary = null;
                VmtFixStatusSummary = "已拔除修复 MOD，可随时再次扫描并插上。";
                Activity.Record(ActivityKind.Plugin, "拔除着色器修复插件");
                ShowToast(res.Message ?? "已拔除安全屋着色器修复 MOD。", "success");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                return;
            }

            ShowToast($"拔除失败：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"拔除修复 MOD 异常：{ex.GetType().Name}: {ex.Message}", "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许写入插件配置。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-coop-install", "正在安全写入联机秒进配置块…");
        try
        {
            var res = await Task.Run(() => _pluginService.InstallCoopFastJoin(installation, requireGameStopped: true));
            CoopFastJoinState = await Task.Run(() => _pluginService.GetCoopFastJoinState(installation));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "开启联机秒进优化插件");
            }

            ShowToast(res.Success ? (res.Message ?? "已插上联机秒进防卡顿插件。") : $"开启失败：{res.Error}", res.Success ? "success" : "error");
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
            ShowToast(guard.Reason ?? "当前目录状态不允许拔除插件配置。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("plugin-coop-remove", "正在安全拔除联机秒进配置块…");
        try
        {
            var res = await Task.Run(() => _pluginService.RemoveCoopFastJoin(installation, requireGameStopped: true));
            CoopFastJoinState = await Task.Run(() => _pluginService.GetCoopFastJoinState(installation));
            if (res.Success)
            {
                Activity.Record(ActivityKind.Plugin, "拔除联机秒进优化插件");
            }

            ShowToast(res.Success ? (res.Message ?? "已拔除联机秒进防卡顿插件。") : $"拔除失败：{res.Error}", res.Success ? "success" : "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }
}
