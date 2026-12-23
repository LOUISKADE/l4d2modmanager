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

    public bool IsCoopFastJoinInstalled => CoopFastJoinState == CoopFastJoinState.Installed;
    public bool IsCoopFastJoinPartial => CoopFastJoinState == CoopFastJoinState.PartiallyInstalled;
    public bool HasAnyCoopFastJoinConfig => CoopFastJoinState != CoopFastJoinState.NotInstalled;

    public string VmtFixStateBadgeText => IsVmtFixInstalled ? "已生效" : "未安装";

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Neutral=未安装）。</summary>
    public Tone VmtFixStateTone => IsVmtFixInstalled ? Tone.Ok : Tone.Neutral;

    public string CoopFastJoinStateBadgeText => CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => "已生效",
        CoopFastJoinState.PartiallyInstalled => "部分安装",
        _ => "未安装",
    };

    /// <summary>v3.0 语义状态色调（§4.6：Ok=已生效 / Pending=部分安装 / Neutral=未安装）。</summary>
    public Tone CoopFastJoinStateTone => CoopFastJoinState switch
    {
        CoopFastJoinState.Installed => Tone.Ok,
        CoopFastJoinState.PartiallyInstalled => Tone.Pending,
        _ => Tone.Neutral,
    };

    public string VmtFixFilesToggleText => IsVmtFixFilesExpanded ? "收起写入文件明细" : "查看写入了哪些文件";
    public string CoopFastJoinFilesToggleText => IsCoopFastJoinFilesExpanded ? "收起写入文件明细" : "查看写入了哪些文件";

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

    private void RefreshSafehousePluginState()
    {
        if (_installation is null)
        {
            IsVmtFixInstalled = false;
            CoopFastJoinState = CoopFastJoinState.NotInstalled;
            return;
        }

        IsVmtFixInstalled = _pluginService.IsVmtFixInstalled(_installation);
        CoopFastJoinState = _pluginService.GetCoopFastJoinState(_installation);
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
            RefreshSafehousePluginState();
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
            RefreshSafehousePluginState();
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
