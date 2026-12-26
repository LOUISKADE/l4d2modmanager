using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== EXPORT & IMPORT STATE (F10 + Share v2 / Collection / ShareCode) ====================
    [ObservableProperty] private bool _includeOverridesInShare = true;
    [ObservableProperty] private bool _importWorkshopAsLocalProxy;
    [ObservableProperty] private bool _allowLatestWorkshopVersion;
    [ObservableProperty] private string _shareQuickInputText = string.Empty;

    private static readonly JsonSerializerOptions ShareManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private bool _exportWithFiles = true;
    public bool ExportWithFiles
    {
        get => _exportWithFiles;
        set
        {
            if (!SetProperty(ref _exportWithFiles, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ExportManifestOnly));
            OnPropertyChanged(nameof(ExportButtonLabel));
            OnPropertyChanged(nameof(CanExportCurrent));
            NotifyExportSelectionSummary();
        }
    }

    public bool ExportManifestOnly
    {
        get => !_exportWithFiles;
        set => ExportWithFiles = !value;
    }

    public bool CanExportCurrent => PickedModCount > 0;
    public bool CanExportNow => IsNotBusy && CanExportCurrent && HasTrustedSnapshot;
    public string ExportButtonLabel => ExportWithFiles
        ? Loc.Pick("生成完整离线包 (.l4d2pack)", "Build Offline Bundle (.l4d2pack)")
        : Loc.Pick("生成轻量联机清单 (.l4d2mods.json)", "Export Manifest (.l4d2mods.json)");

    public int PickedLocalModCount => _allMods.Count(m => m.IsPickedForProfile && !m.IsWorkshop);
    public int PickedBrokenModCount => _allMods.Count(m => m.IsPickedForProfile && m.HasEffectiveProblem);
    public bool HasPickedLocalMods => PickedLocalModCount > 0;
    public bool HasPickedBrokenMods => PickedBrokenModCount > 0;

    public string ExportRiskSummaryText
    {
        get
        {
            if (PickedModCount == 0)
            {
                return Loc.Pick(
                    "请先在左侧勾选至少 1 个 MOD，或点击「仅影响全员」一键挑选。",
                    "Select at least 1 mod on the left, or click \"Lobby-All Only\".");
            }

            if (PickedBrokenModCount > 0)
            {
                return Loc.Pick(
                    $"含 {PickedBrokenModCount} 项异常/缺卷 MOD，导出前请先排查或取消勾选。",
                    $"Includes {PickedBrokenModCount} broken/incomplete mod(s). Resolve or uncheck before exporting.");
            }

            if (PickedLocalModCount > 0)
            {
                return ExportWithFiles
                    ? Loc.Pick(
                        $"{PickedLocalModCount} 项为本地 VPK，将随离线包一并打入（含 SHA-256 校验）。",
                        $"{PickedLocalModCount} local VPK(s) will be bundled with SHA-256 verification.")
                    : Loc.Pick(
                        $"{PickedLocalModCount} 项为本地 VPK，轻量清单不含文件本体，朋友需手动提供。",
                        $"{PickedLocalModCount} local VPK(s) are not included in manifest-only mode.");
            }

            return Loc.Pick(
                "全部为工坊 MOD，导出前自动执行流式校验与多卷磁盘空间预估。",
                "All selected items are Steam Workshop mods; streaming checksum & space checks run automatically.");
        }
    }

    public Tone ExportRiskTone => PickedBrokenModCount > 0
        ? Tone.Danger
        : (PickedLocalModCount > 0 ? Tone.Pending : Tone.Neutral);

    [ObservableProperty] private string? _lastExportedPath;
    [ObservableProperty] private string? _lastExportedFileName;
    [ObservableProperty] private string? _lastExportedSummary;
    [ObservableProperty] private string? _lastExportedSpaceSummary;
    [ObservableProperty] private bool _lastExportWasOfflinePack;
    [ObservableProperty] private int _lastExportItemCount;

    public bool HasLastExport => !string.IsNullOrWhiteSpace(LastExportedPath);
    public bool HasLastExportSpaceSummary => !string.IsNullOrWhiteSpace(LastExportedSpaceSummary);

    partial void OnLastExportedPathChanged(string? value) => OnPropertyChanged(nameof(HasLastExport));
    partial void OnLastExportedSpaceSummaryChanged(string? value) => OnPropertyChanged(nameof(HasLastExportSpaceSummary));

    partial void OnPickedModCountChanged(int value)
    {
        OnPropertyChanged(nameof(CanExportCurrent));
        OnPropertyChanged(nameof(CanExportNow));
        NotifyExportSelectionSummary();
    }

    private void NotifyExportSelectionSummary()
    {
        OnPropertyChanged(nameof(PickedLocalModCount));
        OnPropertyChanged(nameof(PickedBrokenModCount));
        OnPropertyChanged(nameof(HasPickedLocalMods));
        OnPropertyChanged(nameof(HasPickedBrokenMods));
        OnPropertyChanged(nameof(ExportRiskSummaryText));
        OnPropertyChanged(nameof(ExportRiskTone));
    }

    [RelayCommand]
    private void SetExportMode(string mode) =>
        ExportWithFiles = !string.Equals(mode, "Manifest", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void CopyShareInstructions()
    {
        if (string.IsNullOrWhiteSpace(LastExportedFileName))
        {
            return;
        }

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"【L4D2 联机 MOD 包】{LastExportedFileName}（共 {LastExportItemCount} 项）");
            sb.AppendLine(LastExportWasOfflinePack
                ? "1. 打开「L4D2 安全屋 MOD 管理器」，把 .l4d2pack 文件直接拖进窗口任意位置；"
                : "1. 打开「L4D2 安全屋 MOD 管理器」，把 .l4d2mods.json 清单直接拖进窗口任意位置；");
            sb.AppendLine("2. 等待自动 SHA-256 校验与空间预检完成（仅检查，不改动现有 Steam 原件）；");
            sb.AppendLine(LastExportWasOfflinePack
                ? "3. 点击「安装并应用」即可同步全部 MOD 与启停方案。"
                : "3. 点击「下载缺失工坊 MOD」，完成后点击「应用方案启停配置」。");

            _shellService.SetClipboardText(sb.ToString().TrimEnd());
            ShowToast("已复制给朋友的安装说明到剪贴板。", "success");
        }
        catch (Exception ex)
        {
            ShowToast($"复制说明失败：{ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void UnpickBrokenForExport()
    {
        if (IsBusy || IsProfileEditorOpen) return;
        var removed = 0;
        foreach (var mod in _allMods.Where(m => m.IsPickedForProfile && m.HasEffectiveProblem))
        {
            mod.SetPickedSilent(false);
            removed++;
        }
        RecalculatePickedCount();
        ShowToast(Loc.Pick($"本次分享已排除 {removed} 项异常内容，未更改游戏配置。", $"Excluded {removed} issues from this export. Game settings unchanged."), "info");
    }

    [RelayCommand]
    private async Task ExportCurrentProfileAsync()
    {
        if (PickedModCount == 0)
        {
            ShowToast("还没有勾选任何 MOD。请先在左侧勾选要分享的项（或点「按当前启用」），再导出。", "warning");
            return;
        }

        var pickedKeys = _allMods.Where(m => m.IsPickedForProfile).Select(m => m.StableKey).ToHashSet(StringComparer.Ordinal);
        if (pickedKeys.Count == 0)
        {
            ShowToast("勾选的 MOD 已不在当前列表中，请重新勾选后再导出。", "warning");
            return;
        }

        await ExportInternalAsync(
            selectedKeys: pickedKeys,
            defaultName: string.IsNullOrWhiteSpace(ExportPackName) ? "我的联机方案" : ExportPackName.Trim());
    }

    [RelayCommand]
    private async Task ExportSelectedModAsync()
    {
        if (SelectedMod is null) return;
        await ExportInternalAsync(
            selectedKeys: new HashSet<string>(StringComparer.Ordinal) { SelectedMod.StableKey },
            defaultName: SelectedMod.DisplayName);
    }

    private async Task ExportInternalAsync(IReadOnlySet<string>? selectedKeys, string defaultName)
    {
        if (IsBusy) return;

        var preGuard = _targetGuard.ValidateExport("导出联机包");
        if (!preGuard.Allowed || preGuard.Installation is null)
        {
            ShowToast(preGuard.Reason ?? "当前尚无可信目录快照，无法导出。", "warning");
            return;
        }

        if (ExportWithFiles && selectedKeys is not null &&
            _allMods.Any(m => selectedKeys.Contains(m.StableKey) && m.HasEffectiveProblem))
        {
            ShowToast(Loc.Pick("离线包不能包含损坏或缺卷的 MOD，请先排除异常项。", "Exclude incomplete or broken mods before bundling."), "warning");
            return;
        }
        var installationBeforeDialog = preGuard.Installation;
        var withFiles = ExportWithFiles;
        var targetPath = _fileDialogService.PickSaveFile(
            title: withFiles ? "导出带文件的联机包 (.l4d2pack)" : "导出轻量联机清单 (.l4d2mods.json)",
            defaultFileName: SanitizeFileName(defaultName) + (withFiles ? ".l4d2pack" : ".l4d2mods.json"),
            filter: withFiles
                ? "L4D2 联机包 (*.l4d2pack)|*.l4d2pack"
                : "L4D2 联机清单 (*.l4d2mods.json)|*.l4d2mods.json");

        if (string.IsNullOrWhiteSpace(targetPath)) return;
        if (IsBusy) return;

        var postGuard = _targetGuard.ValidateExport("导出联机包");
        if (!postGuard.Allowed
            || postGuard.Installation is null
            || !OperationTargetGuard.PathsEqual(postGuard.Installation.InstallRoot, installationBeforeDialog.InstallRoot))
        {
            ShowToast("选择导出路径期间游戏目录已变化，已取消本次导出，请重新操作。", "warning");
            return;
        }

        var installation = postGuard.Installation;
        var lease = BeginBusy("export-pack", withFiles ? "正在流式计算 SHA-256 并打包 VPK…" : "正在生成联机清单…");

        try
        {
            var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
            var (overrideRules, loadOrder) = IncludeOverridesInShare
                ? BuildShareV2Extras()
                : ((IReadOnlyList<ModPackOverrideRule>?)null, (IReadOnlyList<string>?)null);

            var res = await Task.Run(() => new ModPackExporter(_diskSpaceProbe).Export(
                installation,
                targetPath,
                defaultName,
                withFiles: withFiles,
                selectedStableKeys: selectedKeys,
                titleByKey: titles,
                overrideRules: overrideRules,
                loadOrder: loadOrder));

            if (res.DiskSpaceEstimate is not null)
            {
                DiagnosticLogs.Add($"[export] {res.DiskSpaceEstimate.Summary}");
            }

            if (res.Success)
            {
                var finalPath = string.IsNullOrWhiteSpace(res.OutputPath) ? targetPath : res.OutputPath;
                LastExportedPath = finalPath;
                LastExportedFileName = Path.GetFileName(finalPath);
                LastExportWasOfflinePack = withFiles;
                LastExportItemCount = res.ItemCount;
                LastExportedSummary = $"{res.ItemCount} 项 MOD · {(withFiles ? "完整离线包（已附 SHA-256 校验）" : "轻量清单")}";
                LastExportedSpaceSummary = res.DiskSpaceEstimate?.Summary;

                Activity.Record(
                    ActivityKind.Export,
                    withFiles ? $"导出离线包：{defaultName}" : $"导出联机清单：{defaultName}",
                    Path.GetFileName(finalPath));
            }

            var feedback = SharePackFeedbackCoordinator.BuildExportFeedback(res);
            ShowToast(feedback.Message, feedback.Severity);
        }
        catch (Exception ex)
        {
            ShowToast($"导出异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    private (IReadOnlyList<ModPackOverrideRule>? OverrideRules, IReadOnlyList<string>? LoadOrder) BuildShareV2Extras()
    {
        var rules = _overrideService.LoadRules()
            .Select(r => new ModPackOverrideRule
            {
                ConflictPaths = r.ConflictPath.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                WinnerKey = r.WinnerStableKey,
                WinnerTitle = r.WinnerDisplayName,
            })
            .Where(r => r.ConflictPaths.Count > 0)
            .ToList();

        List<string>? loadOrder = null;
        if (_baselineDocument is { Exists: true, Problem: null })
        {
            var keyByNormAddon = _allMods
                .Where(m => !m.IsSafehousePlugin && !string.IsNullOrWhiteSpace(m.AddonListKey))
                .GroupBy(m => AddonListDocument.Normalize(m.AddonListKey!), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var m = g.First();
                        var stagedWid = L4D2Mods.Infrastructure.Optimization.LocalStagingService.TryExtractWorkshopId(m.AddonListKey);
                        return stagedWid is not null ? $"workshop:{stagedWid}" : m.StableKey;
                    },
                    StringComparer.OrdinalIgnoreCase);

            loadOrder = _baselineDocument.Entries
                .Where(e => e.Enabled)
                .Select(e => keyByNormAddon.TryGetValue(e.NormalizedKey, out var stableKey) ? stableKey : null)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return (rules.Count > 0 ? rules : null, loadOrder is { Count: > 0 } ? loadOrder : null);
    }

    [RelayCommand]
    private void CopyShareCode()
    {
        var pickedWorkshopIds = _allMods
            .Where(m => m.IsPickedForProfile && !m.IsSafehousePlugin)
            .Select(m => m.WorkshopId ?? L4D2Mods.Infrastructure.Optimization.LocalStagingService.TryExtractWorkshopId(m.AddonListKey))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (pickedWorkshopIds.Count == 0)
        {
            ShowToast("请先勾选至少 1 个工坊 MOD（短分享码仅传输工坊 ID、加载顺序与混搭规则）。", "warning");
            return;
        }

        var (overrides, loadOrder) = IncludeOverridesInShare
            ? BuildShareV2Extras()
            : ((IReadOnlyList<ModPackOverrideRule>?)null, (IReadOnlyList<string>?)null);

        var pickedSet = pickedWorkshopIds.Select(id => $"workshop:{id}").ToHashSet(StringComparer.OrdinalIgnoreCase);

        try
        {
            var code = ShareCodeCodec.Encode(new ShareCodePayload
            {
                Name = string.IsNullOrWhiteSpace(ExportPackName) ? "我的联机方案" : ExportPackName.Trim(),
                WorkshopIds = pickedWorkshopIds,
                LoadOrder = loadOrder?.Where(pickedSet.Contains).ToList(),
                Overrides = overrides?.Where(o => pickedSet.Contains(o.WinnerKey)).ToList(),
            });

            _shellService.SetClipboardText(code);
            Activity.Record(ActivityKind.Export, "生成并复制联机短分享码", $"{pickedWorkshopIds.Count} 项工坊 MOD");
            ShowToast($"已复制短分享码（含 {pickedWorkshopIds.Count} 项工坊 MOD，长 {code.Length} 字符），可直接粘贴发给好友！", "success");
        }
        catch (Exception ex)
        {
            ShowToast($"生成或复制短分享码失败：{ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task ImportFromShareCodeOrCollectionAsync()
    {
        if (IsBusy) return;
        var input = ShareQuickInputText?.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            ShowToast("请先粘贴好友发来的 L4D2M1:... 分享码或 Steam 创意工坊合集链接。", "warning");
            return;
        }

        var guard = _targetGuard.ValidateReadOnlyView("解析分享码或工坊合集");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "请先定位 Left 4 Dead 2 目录。", "warning");
            return;
        }

        ModPackManifest? manifest = null;
        var lease = BeginBusy("parse-share-input", "正在解析分享码或 Steam 创意工坊合集…");

        try
        {
            if (input.Contains(ShareCodeCodec.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!ShareCodeCodec.TryDecode(input, out var payload, out var err) || payload is null)
                {
                    ShowToast(err ?? "分享码解析失败。", "error");
                    return;
                }

                // 拉取工坊标题以方便预览
                var titles = new Dictionary<string, string>(StringComparer.Ordinal);
                if (payload.WorkshopIds.Count > 0)
                {
                    var sync = await _workshopClient.FetchAndCacheAsync(payload.WorkshopIds);
                    foreach (var (wid, meta) in sync.Items)
                    {
                        if (!string.IsNullOrWhiteSpace(meta.Title)) titles[wid] = meta.Title!;
                    }
                }

                manifest = ShareCodeCodec.ToManifest(payload, titles);
            }
            else
            {
                var col = await _workshopClient.FetchCollectionAsync(input);
                if (!col.Success)
                {
                    ShowToast(col.Error ?? "解析 Steam 合集失败。", "error");
                    return;
                }

                var titles = col.ItemMetadata
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.Title))
                    .ToDictionary(kv => kv.Key, kv => kv.Value.Title!, StringComparer.Ordinal);

                manifest = ShareCodeCodec.ToManifest(new ShareCodePayload
                {
                    Name = col.Title ?? $"Steam 合集 #{col.CollectionId}",
                    WorkshopIds = col.ChildWorkshopIds,
                }, titles);
            }

            // 将解析后的清单写入持久化临时目录，再走统一的 LoadPackForImportAsync 安全预检流水线
            var importDir = Path.Combine(AppDataPaths.RootDirectory, "imported-manifests");
            Directory.CreateDirectory(importDir);
            var fileName = $"{SanitizeFileName(manifest.Name)}-{DateTime.Now:HHmmss}.l4d2mods.json";
            var manifestPath = Path.Combine(importDir, fileName);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ShareManifestJsonOptions), new UTF8Encoding(false));

            ShareQuickInputText = string.Empty;
            EndBusy(ref lease);
            await LoadPackForImportAsync(manifestPath);
        }
        catch (Exception ex)
        {
            ShowToast($"解析输入异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task SubscribeMissingOnSteamAsync()
    {
        if (IsBusy || IsPrefetching) return;

        var missingIds = ImportItems
            .Where(i => i.Action == ImportAction.NeedDownload && i.CanOpenWorkshop && !string.IsNullOrWhiteSpace(i.WorkshopId))
            .Select(i => i.WorkshopId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (missingIds.Count == 0)
        {
            ShowToast("没有需要通过 Steam 订阅的缺失工坊 MOD。", "info");
            return;
        }

        var lease = BeginBusy("steam-subscribe-batch", $"正在通过 Steamworks 批量订阅 {missingIds.Count} 项工坊 MOD…");
        try
        {
            var progress = new Progress<(int Done, int Total, string CurrentId)>(p =>
            {
                UpdateBusy(lease, $"正在订阅工坊 MOD ({p.Done + 1}/{p.Total})：#{p.CurrentId}…");
            });

            var res = await _unsubscriber.SubscribeBatchAsync(missingIds, requireGameStopped: true, progress: progress);
            if (res.SubscribedCount > 0)
            {
                Activity.Record(ActivityKind.Import, $"Steam 批量订阅 {res.SubscribedCount} 项工坊 MOD");
            }

            ShowToast(res.Message ?? res.Error ?? "订阅操作结束。", res.Success ? "success" : (res.SubscribedCount > 0 ? "warning" : "error"));
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

}
