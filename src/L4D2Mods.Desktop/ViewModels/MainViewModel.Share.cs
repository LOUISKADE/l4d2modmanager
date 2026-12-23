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
        ? "生成完整离线包 (.l4d2pack)"
        : "生成轻量联机清单 (.l4d2mods.json)";

    public int PickedLocalModCount => _allMods.Count(m => m.IsPickedForProfile && !m.IsWorkshop);
    public int PickedBrokenModCount => _allMods.Count(m => m.IsPickedForProfile && m.HasProblem);
    public bool HasPickedLocalMods => PickedLocalModCount > 0;
    public bool HasPickedBrokenMods => PickedBrokenModCount > 0;

    public string ExportRiskSummaryText
    {
        get
        {
            if (PickedModCount == 0)
            {
                return "请先在左侧勾选至少 1 个 MOD，或点击「仅影响全员」一键挑选。";
            }

            if (PickedBrokenModCount > 0)
            {
                return $"含 {PickedBrokenModCount} 项异常/缺卷 MOD，导出前请先排查或取消勾选。";
            }

            if (PickedLocalModCount > 0)
            {
                return ExportWithFiles
                    ? $"{PickedLocalModCount} 项为本地 VPK，将随离线包一并打入（含 SHA-256 校验）。"
                    : $"{PickedLocalModCount} 项为本地 VPK，轻量清单不含文件本体，朋友需手动提供。";
            }

            return "全部为工坊 MOD，导出前自动执行流式校验与多卷磁盘空间预估。";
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

    // Import state
    [ObservableProperty] private string? _loadedPackPath;
    [ObservableProperty] private string? _loadedPackName;
    [ObservableProperty] private string? _loadedPackSummary;
    [ObservableProperty] private string? _loadedPackSpaceSummary;
    [ObservableProperty] private bool _hasLoadedPackSpaceWarning;
    [ObservableProperty] private bool _hasLoadedPack;
    [ObservableProperty] private bool _canCommitImport;
    [ObservableProperty] private string _commitImportButtonLabel = "安装随包 MOD 并应用配置";
    [ObservableProperty] private int _missingWorkshopCountInLoadedPack;
    [ObservableProperty] private int _importReuseCount;
    [ObservableProperty] private int _importCopyCount;
    [ObservableProperty] private int _importNeedDownloadCount;
    [ObservableProperty] private int _importBlockedOrDiffCount;
    [ObservableProperty] private int _importUnverifiedDigestCount;
    [ObservableProperty] private bool _loadedPackInspectionFailed;

    public bool HasMissingWorkshopInLoadedPack => MissingWorkshopCountInLoadedPack > 0;
    public bool HasLoadedPackSpaceSummary => !string.IsNullOrWhiteSpace(LoadedPackSpaceSummary);
    public bool HasImportUnverifiedDigest => ImportUnverifiedDigestCount > 0;
    public string ImportUnverifiedBadgeText => $"版本未验证 ({ImportUnverifiedDigestCount})";
    public Tone LoadedPackSpaceTone => HasLoadedPackSpaceWarning ? Tone.Pending : Tone.Neutral;
    public Tone LoadedPackHeaderTone => LoadedPackInspectionFailed
        ? Tone.Danger
        : (HasImportUnverifiedDigest || ImportBlockedOrDiffCount > 0 ? Tone.Pending : Tone.Ok);

    partial void OnMissingWorkshopCountInLoadedPackChanged(int value) => OnPropertyChanged(nameof(HasMissingWorkshopInLoadedPack));
    partial void OnLoadedPackSpaceSummaryChanged(string? value) => OnPropertyChanged(nameof(HasLoadedPackSpaceSummary));
    partial void OnImportUnverifiedDigestCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasImportUnverifiedDigest));
        OnPropertyChanged(nameof(ImportUnverifiedBadgeText));
        OnPropertyChanged(nameof(LoadedPackHeaderTone));
    }

    partial void OnImportBlockedOrDiffCountChanged(int value) => OnPropertyChanged(nameof(LoadedPackHeaderTone));
    partial void OnLoadedPackInspectionFailedChanged(bool value) => OnPropertyChanged(nameof(LoadedPackHeaderTone));

    partial void OnHasLoadedPackSpaceWarningChanged(bool value)
    {
        OnPropertyChanged(nameof(LoadedPackSpaceTone));
    }

    public ObservableCollection<ImportItemViewModel> ImportItems { get; } = new();

    [RelayCommand]
    private void ClearLoadedPack()
    {
        LoadedPackPath = null;
        LoadedPackName = null;
        LoadedPackSummary = null;
        LoadedPackSpaceSummary = null;
        HasLoadedPackSpaceWarning = false;
        HasLoadedPack = false;
        CanCommitImport = false;
        MissingWorkshopCountInLoadedPack = 0;
        ImportReuseCount = 0;
        ImportCopyCount = 0;
        ImportNeedDownloadCount = 0;
        ImportBlockedOrDiffCount = 0;
        ImportUnverifiedDigestCount = 0;
        LoadedPackInspectionFailed = false;
        _verifiedLoadedPackSha256 = null;
        _loadedManifest = null;
        _targetGuard.ClearLoadedPack();
        ImportItems.Clear();
    }

    // ==================== EXPORT & IMPORT COMMANDS ====================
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

    [RelayCommand]
    private async Task PickPackToImportAsync()
    {
        var packPath = _fileDialogService.PickOpenFile(
            title: "选择朋友发来的联机包或清单",
            filter: "L4D2 联机包或清单 (*.l4d2pack;*.l4d2mods.json)|*.l4d2pack;*.l4d2mods.json|所有文件 (*.*)|*.*");

        if (!string.IsNullOrWhiteSpace(packPath))
        {
            await LoadPackForImportAsync(packPath);
        }
    }

    public async Task LoadPackForImportAsync(string packPath)
    {
        var guard = _targetGuard.ValidateReadOnlyView("校验并预览联机包");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "请先定位并刷新 Left 4 Dead 2 安装目录后再导入。", "warning");
            return;
        }

        if (IsBusy)
        {
            ShowToast("当前有扫描/下载/写入操作正在进行，请稍候再导入联机包。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("load-pack", "正在安全校验联机包并比对本机 MOD…");

        try
        {
            // 先执行安全与大小校验；校验未通过立即停止，绝不再调用 BuildPlan 重复读取不受信任文件！
            var inspection = await Task.Run(() => new ModPackInspector().Inspect(packPath));

            ActiveSection = "Profiles";
            ShareSubTab = "Import";
            LoadedPackPath = packPath;
            LoadedPackName = Path.GetFileName(packPath);
            LoadedPackSpaceSummary = null;
            HasLoadedPackSpaceWarning = false;
            HasLoadedPack = true;
            MissingWorkshopCountInLoadedPack = 0;
            ImportReuseCount = 0;
            ImportCopyCount = 0;
            ImportNeedDownloadCount = 0;
            ImportBlockedOrDiffCount = 0;
            ImportUnverifiedDigestCount = 0;
            LoadedPackInspectionFailed = false;
            _verifiedLoadedPackSha256 = null;
            _loadedManifest = null;
            _targetGuard.ClearLoadedPack();
            ImportItems.Clear();

            if (!inspection.Ok || inspection.Manifest is null)
            {
                CanCommitImport = false;
                LoadedPackInspectionFailed = true;
                var errs = string.Join("；", inspection.Issues.Where(i => i.Severity == "error").Select(i => i.Message));
                LoadedPackSummary = $"安全校验未通过：{errs}";
                ShowToast($"联机包校验失败：{errs}", "error");
                return;
            }

            // 复用已校验的 Manifest 生成计划并执行多卷磁盘空间预估（目标卷 / 暂存卷 / 备份卷）
            var (plan, spaceEstimate) = await Task.Run(() =>
            {
                var builtPlan = new ModPackImporter().BuildPlan(packPath, installation, inspection.Manifest);
                var estimate = SharePackFeedbackCoordinator.EstimateImportPlanSpace(
                    builtPlan,
                    installation,
                    AddonListApplier.DefaultWorkDirectory,
                    _diskSpaceProbe);
                return (builtPlan, estimate);
            });
            _verifiedLoadedPackSha256 = inspection.PackFileSha256;
            _loadedManifest = inspection.Manifest;
            _targetGuard.RecordLoadedPack(installation);

            if (plan.Manifest is not null)
            {
                LoadedPackName = string.IsNullOrWhiteSpace(plan.Manifest.Name)
                    ? Path.GetFileName(packPath)
                    : plan.Manifest.Name;

                var manifestByKey = plan.Manifest.Items.ToDictionary(i => i.Key, StringComparer.Ordinal);
                foreach (var item in plan.Items)
                {
                    manifestByKey.TryGetValue(item.Key, out var mItem);
                    ImportItems.Add(new ImportItemViewModel(item, mItem?.WorkshopId, mItem?.Scope ?? "review"));
                }

                ImportReuseCount = plan.ReuseCount;
                ImportCopyCount = plan.ImportCount;
                ImportNeedDownloadCount = plan.NeedDownloadCount;
                ImportBlockedOrDiffCount = plan.BlockedCount + plan.VersionDiffersCount;
                ImportUnverifiedDigestCount = plan.Manifest.Items.Count(m =>
                    !string.Equals(m.VersionState, "known", StringComparison.OrdinalIgnoreCase)
                    || m.Members.Count == 0
                    || m.Members.Any(mem => string.IsNullOrWhiteSpace(mem.Sha256)));

                MissingWorkshopCountInLoadedPack = ImportItems.Count(i =>
                    i.Action == ImportAction.NeedDownload && i.CanOpenWorkshop);

                CanCommitImport = plan.HasEffectiveChanges;
                CommitImportButtonLabel = plan.ImportCount > 0
                    ? $"安装并应用（复制 {plan.ImportCount} / 改配置 {plan.PlannedConfigChanges}）"
                    : $"应用方案启停配置（复制 0 / 改配置 {plan.PlannedConfigChanges}）";

                DiagnosticLogs.Add($"[import-preview] {spaceEstimate.Summary}");
                var previewFeedback = SharePackFeedbackCoordinator.BuildImportPreviewFeedback(
                    plan,
                    MissingWorkshopCountInLoadedPack,
                    spaceEstimate);
                LoadedPackSummary = previewFeedback.SummaryText;
                LoadedPackSpaceSummary = previewFeedback.SpaceSummaryText;
                HasLoadedPackSpaceWarning = previewFeedback.HasInsufficientSpace;
                ShowToast(previewFeedback.ToastMessage, previewFeedback.ToastSeverity);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"读取联机包失败：{ex.Message}", "error");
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
        var code = ShareCodeCodec.Encode(new ShareCodePayload
        {
            Name = string.IsNullOrWhiteSpace(ExportPackName) ? "我的联机方案" : ExportPackName.Trim(),
            WorkshopIds = pickedWorkshopIds,
            LoadOrder = loadOrder?.Where(pickedSet.Contains).ToList(),
            Overrides = overrides?.Where(o => pickedSet.Contains(o.WinnerKey)).ToList(),
        });

        try
        {
            _shellService.SetClipboardText(code);
            Activity.Record(ActivityKind.Export, "生成并复制联机短分享码", $"{pickedWorkshopIds.Count} 项工坊 MOD");
            ShowToast($"已复制短分享码（含 {pickedWorkshopIds.Count} 项工坊 MOD，长 {code.Length} 字符），可直接粘贴发给好友！", "success");
        }
        catch (Exception ex)
        {
            ShowToast($"复制短分享码失败：{ex.Message}", "error");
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

    [RelayCommand]
    private async Task CommitLoadedPackAsync()
    {
        if (string.IsNullOrWhiteSpace(LoadedPackPath) || IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation(
            "安装联机包并写入配置",
            scopedArtifactInstallRoot: _targetGuard.LoadedPackInstallRoot,
            scopedArtifactLabel: "已载入的联机包方案",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许安装联机包。", "warning");
            return;
        }

        var installation = guard.Installation;
        var path = LoadedPackPath;
        var expectedSha = _verifiedLoadedPackSha256;
        var loadedManifest = _loadedManifest;
        var asLocalProxy = ImportWorkshopAsLocalProxy;
        var lease = BeginBusy("commit-pack", "正在安全解包并写入配置（含快照回滚）…");

        try
        {
            var result = await Task.Run(() =>
                new ModPackInstaller(AddonListApplier.DefaultWorkDirectory, _diskSpaceProbe)
                    .Install(
                        path,
                        installation,
                        commit: true,
                        requireGameStopped: true,
                        expectedPackSha256: expectedSha,
                        installWorkshopAsLocalProxy: asLocalProxy));

            if (result.DiskSpaceEstimate is not null)
            {
                DiagnosticLogs.Add($"[import] {result.DiskSpaceEstimate.Summary}");
            }

            var commitFeedback = SharePackFeedbackCoordinator.BuildCommitImportFeedback(result);
            if (result.Success)
            {
                // 若清单为 Schema v2（含加载顺序或结构化混搭规则），自动在好友端还原顺序并重建 _00_l4d2mods_override.vpk
                var v2Notes = new List<string>();
                if (loadedManifest is not null)
                {
                    var v2Result = await Task.Run(() => ApplyImportedV2OrderAndOverrides(installation, loadedManifest, asLocalProxy));
                    v2Notes.AddRange(v2Result);
                }

                _targetGuard.RecordLastJournal(installation);
                LastJournalPath = result.JournalPath;
                OnPropertyChanged(nameof(CanUndoLastApply));
                Activity.Record(ActivityKind.Import, $"导入联机包：{Path.GetFileName(path)}", commitFeedback.Message);
                var finalMsg = v2Notes.Count > 0
                    ? $"{commitFeedback.Message}（{string.Join("；", v2Notes)}）"
                    : commitFeedback.Message;
                ShowToast(finalMsg, commitFeedback.Severity);
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                if (File.Exists(path))
                {
                    await LoadPackForImportAsync(path);
                }
                return;
            }

            ShowToast(commitFeedback.Message, commitFeedback.Severity);
        }
        catch (Exception ex)
        {
            ShowToast($"导入联机包异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    private List<string> ApplyImportedV2OrderAndOverrides(
        L4D2Mods.Core.Environment.GameInstallation installation,
        ModPackManifest manifest,
        bool installedAsLocalProxy)
    {
        var notes = new List<string>();
        try
        {
            // 1) 同步加载顺序
            if (manifest.LoadOrder is { Count: > 1 })
            {
                var doc = new AddonListReader().Read(installation.AddonListPath);
                if (doc.Exists && doc.Problem is null)
                {
                    var orderedAddonKeys = new List<string>
                    {
                        ConflictOverrideService.PatchFileName,
                        L4D2Mods.Infrastructure.Optimization.SafehousePluginService.VmtFixPatchFileName,
                    };
                    var itemByKey = manifest.Items.ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);
                    foreach (var k in manifest.LoadOrder)
                    {
                        if (!itemByKey.TryGetValue(k, out var item) || item.Members.Count == 0) continue;
                        var primary = item.Members.FirstOrDefault(m => m.Role == "directory") ?? item.Members[0];
                        var isWorkshop = string.Equals(item.Source, "workshop", StringComparison.OrdinalIgnoreCase);
                        var addonKey = isWorkshop
                            ? (installedAsLocalProxy
                                ? $"{L4D2Mods.Infrastructure.Prefetch.WorkshopPrefetcher.SharedLocalPrefix}{primary.Name}"
                                : $"workshop\\{primary.Name}")
                            : primary.Name;
                        orderedAddonKeys.Add(addonKey);
                    }

                    var reorder = new AddonListEditor().ComputeReorder(doc, orderedAddonKeys);
                    if (reorder.Changed)
                    {
                        var apply = new AddonListApplier(AddonListApplier.DefaultWorkDirectory).Apply(installation, reorder, requireGameStopped: true);
                        if (apply.Success) notes.Add("已同步加载顺序");
                    }
                }
            }

            // 2) 自动重建结构化冲突混搭补丁
            if (manifest.OverrideRules is { Count: > 0 })
            {
                var itemByKey = manifest.Items.ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);
                var previews = new List<OverridePreview>();
                foreach (var rule in manifest.OverrideRules)
                {
                    if (rule.ConflictPaths.Count == 0 || !itemByKey.TryGetValue(rule.WinnerKey, out var winItem) || winItem.Members.Count == 0)
                    {
                        continue;
                    }

                    var primary = winItem.Members.FirstOrDefault(m => m.Role == "directory") ?? winItem.Members[0];
                    var isWorkshop = string.Equals(winItem.Source, "workshop", StringComparison.OrdinalIgnoreCase);
                    string? winnerVpk = null;
                    if (isWorkshop)
                    {
                        var wsPath = Path.Combine(installation.WorkshopAddonsRoot, primary.Name);
                        var sharePath = Path.Combine(installation.AddonsRoot, $"{L4D2Mods.Infrastructure.Prefetch.WorkshopPrefetcher.SharedLocalPrefix}{primary.Name}");
                        var stagedPath = Path.Combine(installation.AddonsRoot, $"{L4D2Mods.Infrastructure.Optimization.LocalStagingService.StagedFilePrefix}{primary.Name}");
                        winnerVpk = File.Exists(wsPath) ? wsPath : (File.Exists(sharePath) ? sharePath : (File.Exists(stagedPath) ? stagedPath : null));
                    }
                    else
                    {
                        var localPath = Path.Combine(installation.AddonsRoot, primary.Name);
                        winnerVpk = File.Exists(localPath) ? localPath : null;
                    }

                    if (winnerVpk is null) continue;
                    var preview = _overrideService.BuildGroupPreview(
                        rule.ConflictPaths,
                        rule.WinnerKey,
                        winnerVpk,
                        rule.WinnerTitle ?? winItem.Title,
                        Array.Empty<string>());
                    if (preview.Allowed) previews.Add(preview);
                }

                if (previews.Count > 0)
                {
                    var batch = _overrideService.ApplyOverridesBatch(installation, previews, requireGameStopped: true);
                    if (batch.Success)
                    {
                        notes.Add($"已自动重建 {previews.Count} 条混搭冲突规则");
                    }
                }
            }
        }
        catch
        {
            // v2 附加还原失败不影响主安装结果
        }

        return notes;
    }
}
