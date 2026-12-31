using System.Collections.ObjectModel;
using System.IO;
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
    // The last submission is separate from a fresh preview of the same file.
    [ObservableProperty] private ImportReceipt? _lastImportReceipt;
    public bool HasImportReceipt => LastImportReceipt is not null;
    partial void OnLastImportReceiptChanged(ImportReceipt? value) => OnPropertyChanged(nameof(HasImportReceipt));

    [RelayCommand]
    private void DismissImportReceipt() => LastImportReceipt = null;

    private string? _verifiedLoadedPackSha256;
    private ImportPlan? _verifiedImportPlan;
    private DiskSpaceEstimate? _previewSpace;
    private UiMessage? _inspectionFailure;
    private bool _confirmedCurrentPlan;
    private ModPackManifest? LoadedManifest => _verifiedImportPlan?.Manifest;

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

    public string LoadedPackFileName => Path.GetFileName(LoadedPackPath) ?? string.Empty;
    partial void OnLoadedPackPathChanged(string? value)
    {
        if (value is null) AllowLatestWorkshopVersion = false;
        OnPropertyChanged(nameof(LoadedPackFileName));
    }
    public string DownloadMissingLabel => Loc.Pick($"云端下载缺失的 {MissingWorkshopCountInLoadedPack} 个工坊 MOD",
        $"Download {MissingWorkshopCountInLoadedPack} missing mods");
    public bool ShowImportActions => CanCommitImport || HasMissingWorkshopInLoadedPack ||
        (!_confirmedCurrentPlan && HasWorkshopTargets());

    private bool HasWorkshopTargets() => LoadedManifest?.Items.Any(item =>
        item.Source == "workshop" && item.Members.Count > 0) == true;

    partial void OnImportWorkshopAsLocalProxyChanged(bool value)
    {
        // A proxy maps to another configuration key. Do not reuse the old confirmation.
        if (!IsBusy && HasWorkshopTargets() && LoadedPackPath is { Length: > 0 } path)
            _ = LoadPackForImportAsync(path);
    }
    partial void OnCanCommitImportChanged(bool value) => OnPropertyChanged(nameof(ShowImportActions));
    public bool HasMissingWorkshopInLoadedPack => MissingWorkshopCountInLoadedPack > 0;
    public bool HasLoadedPackSpaceSummary => !string.IsNullOrWhiteSpace(LoadedPackSpaceSummary);
    public bool HasImportUnverifiedDigest => ImportUnverifiedDigestCount > 0;
    public string ImportUnverifiedBadgeText => Loc.Pick($"版本未验证 ({ImportUnverifiedDigestCount})", $"Unverified ({ImportUnverifiedDigestCount})");
    public Tone LoadedPackSpaceTone => HasLoadedPackSpaceWarning ? Tone.Pending : Tone.Neutral;
    public Tone LoadedPackHeaderTone => LoadedPackInspectionFailed
        ? Tone.Danger
        : (HasImportUnverifiedDigest || ImportBlockedOrDiffCount > 0 || ImportNeedDownloadCount > 0 ? Tone.Pending : Tone.Ok);
    partial void OnImportNeedDownloadCountChanged(int value) => OnPropertyChanged(nameof(LoadedPackHeaderTone));

    partial void OnMissingWorkshopCountInLoadedPackChanged(int value)
    {
        OnPropertyChanged(nameof(HasMissingWorkshopInLoadedPack));
        OnPropertyChanged(nameof(ShowImportActions));
        OnPropertyChanged(nameof(DownloadMissingLabel));
    }
    partial void OnLoadedPackSpaceSummaryChanged(string? value) => OnPropertyChanged(nameof(HasLoadedPackSpaceSummary));
    partial void OnImportUnverifiedDigestCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasImportUnverifiedDigest));
        OnPropertyChanged(nameof(ImportUnverifiedBadgeText));
        OnPropertyChanged(nameof(LoadedPackHeaderTone));
    }

    partial void OnImportBlockedOrDiffCountChanged(int value) => OnPropertyChanged(nameof(LoadedPackHeaderTone));
    partial void OnLoadedPackInspectionFailedChanged(bool value)
    {
        if (!value) _inspectionFailure = null;
        OnPropertyChanged(nameof(LoadedPackHeaderTone));
    }

    partial void OnHasLoadedPackSpaceWarningChanged(bool value)
    {
        OnPropertyChanged(nameof(LoadedPackSpaceTone));
    }

    public ObservableCollection<ImportItemViewModel> ImportItems { get; } = new();
    [ObservableProperty] private string _importSearch = string.Empty;
    [ObservableProperty] private bool _onlyImportIssues;
    public IReadOnlyList<ImportItemViewModel> VisibleImportItems { get; private set; } = [];
    public bool HasImportItems => ImportItems.Count > 0;
    public bool HasMatchingImportItems => VisibleImportItems.Count > 0;
    public bool HasImportFilter => OnlyImportIssues || !string.IsNullOrWhiteSpace(ImportSearch);
    public string ImportFilterSummary => Loc.Pick(
        $"显示 {VisibleImportItems.Count}/{ImportItems.Count} 项。筛选仅用于核对，提交范围仍是整份清单。",
        $"Showing {VisibleImportItems.Count} of {ImportItems.Count}. Filtering only changes this view. Actions still use the full pack.");

    partial void OnImportSearchChanged(string value) => UpdateImportFilter();
    partial void OnOnlyImportIssuesChanged(bool value) => UpdateImportFilter();

    private void UpdateImportFilter()
    {
        var query = ImportSearch.Trim();
        VisibleImportItems = ImportItems.Where(item =>
            (!OnlyImportIssues || item.Action is ImportAction.NeedDownload or ImportAction.VersionDiffers or ImportAction.Blocked)
            && (query.Length == 0 || item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.WorkshopId?.Contains(query, StringComparison.Ordinal) == true)).ToArray();
        OnPropertyChanged(nameof(VisibleImportItems));
        OnPropertyChanged(nameof(HasImportItems));
        OnPropertyChanged(nameof(HasMatchingImportItems));
        OnPropertyChanged(nameof(HasImportFilter));
        OnPropertyChanged(nameof(ImportFilterSummary));
    }

    [RelayCommand]
    private void ResetImportFilter()
    {
        ImportSearch = string.Empty;
        OnlyImportIssues = false;
        UpdateImportFilter();
    }

    [RelayCommand]
    private void ClearLoadedPack()
    {
        if (IsBusy) return;
        LastImportReceipt = null;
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
        _verifiedImportPlan = null;
        _previewSpace = null;
        _confirmedCurrentPlan = false;
        _targetGuard.ClearLoadedPack();
        ImportItems.Clear();
        ResetImportFilter();
        ClearSubscriptionState();
    }

    // ==================== EXPORT & IMPORT COMMANDS ====================

    [RelayCommand]
    private async Task PickPackToImportAsync()
    {
        var packPath = _fileDialogService.PickOpenFile(
            title: Loc.Pick("选择朋友发来的联机包或清单", "Choose a shared pack or manifest"),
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
            ShowLocalizedToast(guard.Reason ?? "请先定位并刷新 Left 4 Dead 2 安装目录后再导入。",
                "Select the game folder and refresh the library before importing.", "warning");
            return;
        }

        if (IsBusy)
        {
            ShowLocalizedToast("当前有扫描、下载或写入操作正在进行，请稍候再导入联机包。",
                "Wait for the current scan, download or write to finish before importing.", "warning");
            return;
        }

        var installation = guard.Installation;
        var accountGeneration = WorkshopAccountGeneration;
        // A file can be replaced at the same path. Every new preview starts in strict mode.
        AllowLatestWorkshopVersion = false;
        CanCommitImport = false;
        LastImportReceipt = null;
        _verifiedLoadedPackSha256 = null;
        _verifiedImportPlan = null;
        _previewSpace = null;
        _confirmedCurrentPlan = false;
        _targetGuard.ClearLoadedPack();
        var lease = BeginBusy("load-pack", Loc.Pick("正在校验联机包并比对本机 MOD…", "Checking pack and matching local mods…"));

        try
        {
            // 先执行安全与大小校验；校验未通过立即停止，绝不再调用 BuildPlan 重复读取不受信任文件！
            var inspection = await Task.Run(() => new ModPackInspector().Inspect(packPath));
            if (!IsWorkshopCurrent(accountGeneration)) return;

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
            _verifiedImportPlan = null;
            _targetGuard.ClearLoadedPack();
            ImportItems.Clear();
            ResetImportFilter();
            ClearSubscriptionState();

            if (!inspection.Ok || inspection.Manifest is null)
            {
                CanCommitImport = false;
                LoadedPackInspectionFailed = true;
                var errs = string.Join("；", inspection.Issues.Where(i => i.Severity == "error").Select(i => i.Message));
                _inspectionFailure = new UiMessage($"安全校验未通过：{errs}",
                    "Pack validation failed. Check the file and review the diagnostic log before retrying.");
                LoadedPackSummary = _inspectionFailure.Value.Text;
                ShowOperationError("联机包校验失败", "Pack validation failed.", errs);
                return;
            }

            // 复用已校验的 Manifest 生成计划并执行多卷磁盘空间预估（目标卷 / 暂存卷 / 备份卷）
            var proxy = ImportWorkshopAsLocalProxy;
            var (plan, spaceEstimate) = await Task.Run(() =>
            {
                var builtPlan = new ModPackImporter().BuildPlan(packPath, installation, inspection.Manifest,
                    installWorkshopAsLocalProxy: proxy);
                var estimate = SharePackFeedbackCoordinator.EstimateImportPlanSpace(
                    builtPlan,
                    installation,
                    _workDirectory,
                    _diskSpaceProbe);
                return (builtPlan, estimate);
            });
            if (!IsWorkshopCurrent(accountGeneration)) return;
            _verifiedLoadedPackSha256 = inspection.PackFileSha256;
            _verifiedImportPlan = plan;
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

                UpdateImportFilter();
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

                _previewSpace = spaceEstimate;
                _confirmedCurrentPlan = false;
                DiagnosticLogs.Add($"[import-preview] {spaceEstimate.Summary}");
                RefreshImportPreviewText(announce: true);
            }
        }
        catch (Exception ex)
        {
            if (!IsWorkshopCurrent(accountGeneration)) return;
            ShowOperationError("读取联机包失败", "Could not read the pack.", ex.Message);
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    private void RefreshImportPreviewText(bool announce = false)
    {
        OnPropertyChanged(nameof(ImportFilterSummary));
        OnPropertyChanged(nameof(DownloadMissingLabel));
        OnPropertyChanged(nameof(ImportUnverifiedBadgeText));
        foreach (var item in ImportItems) item.RefreshLabels();
        NotifySubscriptionState();
        if (LoadedPackInspectionFailed && _inspectionFailure is { } failure)
        {
            LoadedPackSummary = failure.Text;
            return;
        }
        if (_verifiedImportPlan is not { Manifest: { } manifest } plan || _previewSpace is null) return;
        var rules = manifest.OverrideRules?.Count ?? 0;
        var order = manifest.LoadOrder is { Count: > 1 };
        var extras = rules > 0 || order;
        var report = SharePackFeedbackCoordinator.BuildImportPreviewFeedback(plan, MissingWorkshopCountInLoadedPack, _previewSpace, Loc.IsEnglish);
        LoadedPackSpaceSummary = _confirmedCurrentPlan ? null : report.SpaceSummaryText;
        HasLoadedPackSpaceWarning = report.HasInsufficientSpace;
        LoadedPackSummary = report.SummaryText;

        var extraLabel = order && rules > 0 ? Loc.Pick($"v2 顺序和 {rules} 条规则", $"v2 order and {rules} rules")
            : order ? Loc.Pick("v2 加载顺序", "v2 load order") : Loc.Pick($"{rules} 条 v2 规则", $"{rules} v2 rules");
        if (extras && !_confirmedCurrentPlan) LoadedPackSummary += $" · {extraLabel}";
        if (_confirmedCurrentPlan)
            LoadedPackSummary = Loc.Pick("本轮导入完成。重新选择文件可再次预检。", "Import complete. Choose the file again to review it.");

        CanCommitImport = !_confirmedCurrentPlan && !report.HasInsufficientSpace && (plan.HasEffectiveChanges || extras);
        OnPropertyChanged(nameof(ShowImportActions));
        CommitImportButtonLabel = plan.ImportCount > 0
            ? Loc.Pick($"安装 {plan.ImportCount} 项并应用设置", $"Install {plan.ImportCount} and apply settings")
            : plan.PlannedConfigChanges > 0
                ? Loc.Pick($"应用 {plan.PlannedConfigChanges} 项启停设置", $"Apply {plan.PlannedConfigChanges} settings")
                : Loc.Pick($"应用{extraLabel}", $"Apply {extraLabel}");
        if (!announce) return;
        if (!plan.HasEffectiveChanges && extras && report.ToastSeverity == "info")
            ShowToast(Loc.Pick($"文件与启停无变化。可单独应用{extraLabel}。", $"Files and settings match. You can apply {extraLabel}."), "info");
        else ShowToast(report.ToastMessage, report.ToastSeverity);
    }

    [RelayCommand]
    private async Task CommitLoadedPackAsync()
    {
        if (string.IsNullOrWhiteSpace(LoadedPackPath) || IsBusy || !CanCommitImport ||
            LoadedPackInspectionFailed || _verifiedImportPlan?.Manifest is null || string.IsNullOrWhiteSpace(_verifiedLoadedPackSha256)) return;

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
        var accountGeneration = WorkshopAccountGeneration;
        var path = LoadedPackPath;
        var expectedSha = _verifiedLoadedPackSha256;
        var preview = _verifiedImportPlan;
        var loadedManifest = preview.Manifest;
        var asLocalProxy = ImportWorkshopAsLocalProxy;
        if (HasImportFilter && VisibleImportItems.Count < ImportItems.Count)
        {
            var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("核对整份清单", "Review the full pack"),
                Message = Loc.Pick($"当前只显示 {VisibleImportItems.Count}/{ImportItems.Count} 项。继续处理整份清单？",
                    $"Only {VisibleImportItems.Count} of {ImportItems.Count} items are shown. Apply the full pack?"),
                DetailText = Loc.Pick("隐藏的条目也会按预检结果处理。取消后可清除筛选，查看全部条目。",
                    "Hidden items are included. Cancel and clear the filters to review all items."),
                PrimaryButtonText = Loc.Pick("处理整份清单", "Apply full pack"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                Tone = Tone.Pending, DefaultFocus = ConfirmDefaultFocus.Cancel,
            });
            if (choice != ConfirmResult.Primary || IsBusy || accountGeneration != WorkshopAccountGeneration
                || !ReferenceEquals(preview, _verifiedImportPlan)
                || !ReferenceEquals(installation, _installation) || asLocalProxy != ImportWorkshopAsLocalProxy) return;
        }
        LastImportReceipt = null;
        var lease = BeginBusy("commit-pack", Loc.Pick("正在解包并保存配置快照…", "Installing files and saving a configuration backup…"));

        try
        {
            var result = await Task.Run(() =>
                new ModPackInstaller(_workDirectory, _diskSpaceProbe)
                    .Install(
                        path,
                        installation,
                        commit: true,
                        requireGameStopped: true,
                        expectedPackSha256: expectedSha,
                        installWorkshopAsLocalProxy: asLocalProxy,
                        expectedPlan: preview));
            if (!EnsureWorkshopCurrent(accountGeneration)) return;

            if (result.DiskSpaceEstimate is not null)
            {
                DiagnosticLogs.Add($"[import] {result.DiskSpaceEstimate.Summary}");
            }

            var commitFeedback = SharePackFeedbackCoordinator.BuildCommitImportFeedback(result);
            if (result.Success)
            {
                // R-06：若清单为 Schema v2（含加载顺序或结构化混搭规则），自动在好友端还原并显式报告所有告警与失败（绝不静默吞错）
                ShareV2ApplyOutcome? v2Outcome = null;
                if (loadedManifest is { LoadOrder.Count: > 1 } or { OverrideRules.Count: > 0 })
                {
                    v2Outcome = await Task.Run(() => ApplyImportedV2OrderAndOverrides(
                        installation,
                        loadedManifest,
                        asLocalProxy,
                        requireGameStopped: true,
                        appliedKeys: result.AppliedAddonKeys,
                        accountGeneration: accountGeneration));
                    if (!EnsureWorkshopCurrent(accountGeneration)) return;
                    if (v2Outcome.AppliedOverrideRuleCount > 0)
                        LatestPatchReceipt = null;
                }

                var effectiveJournalPath = v2Outcome?.OrderJournalPath ?? result.JournalPath;
                if (!string.IsNullOrWhiteSpace(effectiveJournalPath))
                {
                    _targetGuard.RecordLastJournal(installation);
                    LastJournalPath = effectiveJournalPath;
                    OnPropertyChanged(nameof(CanUndoLastApply));
                }

                var messageParts = new List<string> { commitFeedback.Message };
                var finalSeverity = commitFeedback.Severity;
                if (!string.IsNullOrWhiteSpace(result.CleanupWarning))
                {
                    finalSeverity = "warning";
                    messageParts.Add(result.CleanupWarning);
                }

                if (v2Outcome is not null)
                {
                    if (v2Outcome.Notes.Count > 0)
                    {
                        messageParts.Add(string.Join("；", v2Outcome.Notes));
                    }

                    if (v2Outcome.Warnings.Count > 0)
                    {
                        messageParts.Add("v2 提醒：" + string.Join("；", v2Outcome.Warnings));
                        if (finalSeverity == "success") finalSeverity = "warning";
                    }

                    if (v2Outcome.Errors.Count > 0)
                    {
                        messageParts.Add("v2 附加还原失败：" + string.Join("；", v2Outcome.Errors));
                        finalSeverity = (result.FilesCopied == 0
                                         && result.ConfigChanges == 0
                                         && !v2Outcome.OrderApplied
                                         && v2Outcome.AppliedOverrideRuleCount == 0)
                            ? "error"
                            : "warning";
                    }
                }

                var finalMsg = string.Join(" ｜ ", messageParts);
                Activity.Record(ActivityKind.Import, $"导入联机包：{Path.GetFileName(path)}", finalMsg);
                EndBusy(ref lease);
                var listChanged = result.ConfigChanges > 0 || v2Outcome?.OrderApplied == true ||
                    v2Outcome?.AppliedOverrideRuleCount > 0;
                if (!await ReloadAfterSwitchWriteAsync(installation, changed: listChanged) ||
                    !IsWorkshopCurrent(accountGeneration)) return;
                if (File.Exists(path))
                {
                    await LoadPackForImportAsync(path);
                    if (!IsWorkshopCurrent(accountGeneration)) return;
                }

                // 在重扫（会重置 DiagnosticLogs）与重览完成后追加 v2 日志与最终 Toast，防止被覆盖丢失！
                if (v2Outcome is not null)
                {
                    foreach (var n in v2Outcome.Notes) DiagnosticLogs.Add($"[import-v2] {n}");
                    foreach (var w in v2Outcome.Warnings) DiagnosticLogs.Add($"[import-v2-warn] {w}");
                    foreach (var e in v2Outcome.Errors) DiagnosticLogs.Add($"[import-v2-error] {e}");
                }

                if (_installation is not null && OperationTargetGuard.PathsEqual(_installation.InstallRoot, installation.InstallRoot)
                    && string.Equals(LoadedPackPath, path, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_verifiedLoadedPackSha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    LastImportReceipt = ImportReceipt.From(result, v2Outcome);
                    _confirmedCurrentPlan = !LastImportReceipt.RequiresAttention && _verifiedImportPlan is { HasEffectiveChanges: false };
                    RefreshImportPreviewText();
                }
                ShowToast(finalMsg, finalSeverity);
                return;
            }

            LastImportReceipt = ImportReceipt.From(result, null);
            ShowToast(commitFeedback.Message, commitFeedback.Severity);
        }
        catch (Exception ex)
        {
            if (!EnsureWorkshopCurrent(accountGeneration)) return;
            ShowToast($"导入联机包异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    internal sealed record ShareV2ApplyOutcome
    {
        public bool HasAnyV2Directive { get; init; }
        public bool OrderApplied { get; init; }
        public int AppliedOverrideRuleCount { get; init; }
        public int SkippedOverrideRuleCount { get; init; }
        public string? OrderJournalPath { get; init; }
        public string? OverrideJournalPath { get; init; }
        public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
        public bool HasProblems => SkippedOverrideRuleCount > 0 || Errors.Count > 0 || Warnings.Count > 0;
    }

    internal ShareV2ApplyOutcome ApplyImportedV2OrderAndOverrides(
        L4D2Mods.Core.Environment.GameInstallation installation,
        ModPackManifest manifest,
        bool installedAsLocalProxy,
        bool requireGameStopped = true,
        IReadOnlyDictionary<string, string>? appliedKeys = null,
        int? accountGeneration = null)
    {
        var notes = new List<string>();
        var warnings = new List<string>();
        var errors = new List<string>();
        var orderApplied = false;
        var appliedOverrideRuleCount = 0;
        var skippedOverrideRuleCount = 0;
        string? orderJournalPath = null;
        string? overrideJournalPath = null;

        var hasOrder = manifest.LoadOrder is { Count: > 1 };
        var hasOverrides = manifest.OverrideRules is { Count: > 0 };
        if (!hasOrder && !hasOverrides)
        {
            return new ShareV2ApplyOutcome { HasAnyV2Directive = false };
        }

        try
        {
            var generation = accountGeneration ?? WorkshopAccountGeneration;
            var itemByKey = manifest.Items.ToDictionary(i => i.Key, StringComparer.Ordinal);
            if (hasOrder && appliedKeys is not null && manifest.LoadOrder!.Any(key => !appliedKeys.ContainsKey(key)))
            {
                warnings.Add("加载顺序含未通过校验的条目，已保留原顺序。");
                hasOrder = false;
            }

            // 1) 同步加载顺序
            if (hasOrder)
            {
                var doc = new AddonListReader().Read(installation.AddonListPath);
                if (!doc.Exists || doc.Problem is not null)
                {
                    errors.Add($"加载顺序同步失败：{doc.Problem ?? "缺少 addonlist.txt"}");
                }
                else
                {
                    var orderedAddonKeys = new List<string>
                    {
                        ConflictOverrideService.PatchFileName,
                        L4D2Mods.Infrastructure.Optimization.SafehousePluginService.VmtFixPatchFileName,
                    };

                    foreach (var k in manifest.LoadOrder!)
                    {
                        if (!itemByKey.TryGetValue(k, out var item) || item.Members.Count == 0) continue;
                        var primary = item.Members.FirstOrDefault(m => m.Role == "directory") ?? item.Members[0];
                        if (appliedKeys is not null)
                        {
                            orderedAddonKeys.Add(appliedKeys[k]);
                            continue;
                        }
                        var isWorkshop = string.Equals(item.Source, "workshop", StringComparison.OrdinalIgnoreCase);
                        string addonKey;
                        if (isWorkshop)
                        {
                            var shareKey = $"{L4D2Mods.Infrastructure.Prefetch.WorkshopPrefetcher.SharedLocalPrefix}{primary.Name}";
                            var wsKey = $"workshop\\{primary.Name}";
                            var stagedKey = $"{L4D2Mods.Infrastructure.Optimization.LocalStagingService.StagedFilePrefix}{primary.Name}";
                            if (installedAsLocalProxy)
                            {
                                addonKey = doc.Find(shareKey) is not null
                                    ? shareKey
                                    : (doc.Find(stagedKey) is not null ? stagedKey : wsKey);
                            }
                            else
                            {
                                addonKey = doc.Find(wsKey) is not null
                                    ? wsKey
                                    : (doc.Find(stagedKey) is not null ? stagedKey : (doc.Find(shareKey) is not null ? shareKey : wsKey));
                            }
                        }
                        else
                        {
                            addonKey = primary.Name;
                        }

                        orderedAddonKeys.Add(addonKey);
                    }

                    var reorder = new AddonListEditor().ComputeReorder(doc, orderedAddonKeys);
                    if (reorder.Warnings.Count > 0)
                    {
                        warnings.Add("加载顺序无法完全应用：" + string.Join("；", reorder.Warnings));
                    }
                    else if (reorder.Changed)
                    {
                        if (generation != WorkshopAccountGeneration) throw new IOException("Steam 账号已变化，请重新核对联机包。");
                        var apply = new AddonListApplier(_workDirectory).Apply(installation, reorder, requireGameStopped);
                        if (apply.Success)
                        {
                            orderApplied = true;
                            orderJournalPath = apply.JournalPath;
                            notes.Add("已同步加载顺序");
                        }
                        else
                        {
                            errors.Add($"加载顺序同步失败：{apply.Error ?? "写入 addonlist.txt 失败"}");
                        }
                    }
                }
            }

            // 2) 自动重建结构化冲突混搭补丁
            if (hasOverrides)
            {
                var previews = new List<OverridePreview>();
                foreach (var rule in manifest.OverrideRules!)
                {
                    if (rule.ConflictPaths.Count == 0 || !itemByKey.TryGetValue(rule.WinnerKey, out var winItem) || winItem.Members.Count == 0)
                    {
                        skippedOverrideRuleCount++;
                        warnings.Add($"跳过无效混搭规则（{rule.WinnerKey}）：清单缺少对应条目或路径。");
                        continue;
                    }

                    var primary = winItem.Members.FirstOrDefault(m => m.Role == "directory") ?? winItem.Members[0];
                    var isWorkshop = string.Equals(winItem.Source, "workshop", StringComparison.OrdinalIgnoreCase);
                    if (appliedKeys is not null && !appliedKeys.ContainsKey(rule.WinnerKey))
                    {
                        skippedOverrideRuleCount++;
                        warnings.Add("已跳过未完成安装或版本不同的规则来源。");
                        continue;
                    }
                    var (winnerVpk, vpkWarning) = ResolveOverrideWinnerVpk(installation, primary, isWorkshop, installedAsLocalProxy,
                        appliedKeys?[rule.WinnerKey]);
                    if (!string.IsNullOrWhiteSpace(vpkWarning))
                    {
                        warnings.Add($"混搭规则「{rule.WinnerTitle ?? winItem.Title}」：{vpkWarning}");
                    }

                    if (winnerVpk is null)
                    {
                        skippedOverrideRuleCount++;
                        warnings.Add($"混搭规则「{rule.WinnerTitle ?? winItem.Title}」缺少本地源 VPK，未应用。");
                        continue;
                    }

                    var preview = _overrideService.BuildGroupPreview(
                        rule.ConflictPaths,
                        rule.WinnerKey,
                        winnerVpk,
                        rule.WinnerTitle ?? winItem.Title,
                        Array.Empty<string>());
                    if (preview.Allowed)
                    {
                        previews.Add(preview);
                    }
                    else
                    {
                        skippedOverrideRuleCount++;
                        warnings.Add($"混搭规则「{rule.WinnerTitle ?? winItem.Title}」被安全策略拦截：{preview.BlockReason}");
                    }
                }

                if (previews.Count > 0)
                {
                    if (!IsWorkshopCurrent(generation)) throw new IOException("Steam 账号已变化，请重新核对混搭规则。");
                    var batch = _overrideService.ApplyOverridesBatch(installation, previews, requireGameStopped);
                    if (batch.Warnings.Count > 0)
                    {
                        warnings.AddRange(batch.Warnings);
                    }

                    if (batch.Success)
                    {
                        appliedOverrideRuleCount = batch.AppliedPreviewCount;
                        skippedOverrideRuleCount += previews.Count - batch.AppliedPreviewCount;
                        overrideJournalPath = batch.JournalPath;
                        notes.Add($"本次应用 {batch.AppliedPreviewCount} 条混搭规则，现有 {batch.ActiveRuleCount} 条规则。");
                    }
                    else
                    {
                        skippedOverrideRuleCount += previews.Count;
                        errors.Add($"混搭冲突规则重建失败：{batch.Error ?? "未知错误"}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"v2 顺序/混搭规则还原异常：{ex.GetType().Name}: {ex.Message}");
        }

        return new ShareV2ApplyOutcome
        {
            HasAnyV2Directive = true,
            OrderApplied = orderApplied,
            AppliedOverrideRuleCount = appliedOverrideRuleCount,
            SkippedOverrideRuleCount = skippedOverrideRuleCount,
            OrderJournalPath = orderJournalPath,
            OverrideJournalPath = overrideJournalPath,
            Notes = notes,
            Warnings = warnings,
            Errors = errors,
        };
    }

    private static (string? VpkPath, string? Warning) ResolveOverrideWinnerVpk(
        L4D2Mods.Core.Environment.GameInstallation installation,
        ModPackMember primary,
        bool isWorkshop,
        bool installedAsLocalProxy, string? installedKey = null)
    {
        var candidates = new List<string>();
        if (installedKey is not null)
        {
            var actual = Path.GetFullPath(Path.Combine(installation.AddonsRoot, installedKey));
            if (File.Exists(actual) && OperationTargetGuard.IsPathInsideRoot(installation.AddonsRoot, actual)) candidates.Add(actual);
        }
        else if (isWorkshop)
        {
            var sharePath = Path.Combine(installation.AddonsRoot, $"{L4D2Mods.Infrastructure.Prefetch.WorkshopPrefetcher.SharedLocalPrefix}{primary.Name}");
            var wsPath = Path.Combine(installation.WorkshopAddonsRoot, primary.Name);
            var stagedPath = Path.Combine(installation.AddonsRoot, $"{L4D2Mods.Infrastructure.Optimization.LocalStagingService.StagedFilePrefix}{primary.Name}");

            // R-06：以本地代理模式导入时优先选用刚安装的 _share_ 代理，避免命中收件人旧版 workshop\ 订阅文件
            if (installedAsLocalProxy)
            {
                if (File.Exists(sharePath)) candidates.Add(sharePath);
                if (File.Exists(stagedPath)) candidates.Add(stagedPath);
                if (File.Exists(wsPath)) candidates.Add(wsPath);
            }
            else
            {
                if (File.Exists(wsPath)) candidates.Add(wsPath);
                if (File.Exists(stagedPath)) candidates.Add(stagedPath);
                if (File.Exists(sharePath)) candidates.Add(sharePath);
            }
        }
        else
        {
            var localPath = Path.Combine(installation.AddonsRoot, primary.Name);
            if (File.Exists(localPath)) candidates.Add(localPath);
        }

        if (candidates.Count == 0)
        {
            return (null, null);
        }

        if (!string.IsNullOrWhiteSpace(primary.Sha256))
        {
            foreach (var candidate in candidates)
            {
                if (FileMatchesSha256(candidate, primary.Sha256))
                {
                    return (candidate, null);
                }
            }

            return (null, $"本机文件 {Path.GetFileName(candidates[0])} 与清单版本不符，未生成覆盖补丁。");
        }

        return (candidates[0], null);
    }

    private static bool FileMatchesSha256(string path, string expectedSha256)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
            return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
