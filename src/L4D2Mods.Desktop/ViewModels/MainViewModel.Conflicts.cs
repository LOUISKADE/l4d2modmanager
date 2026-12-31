using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Collections;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly List<string> _stickySubjectOrder = new();
    private readonly object _conflictUiSyncGate = new();
    private readonly HashSet<string> _stickyFilteredSubjectKeys = new(StringComparer.Ordinal);

    // ==================== CONFLICTS (FOCUS COMPARISON, MIX MATRIX & OVERRIDE PATCH) ====================
    public BatchObservableCollection<ConflictItemViewModel> FilteredConflicts { get; } = new();
    public BatchObservableCollection<ConflictSubjectViewModel> ConflictSubjects { get; } = new();
    public BatchObservableCollection<ConflictSubjectViewModel> FilteredConflictSubjects { get; } = new();

    [ObservableProperty] private ConflictItemViewModel? _selectedConflict;
    [ObservableProperty] private ConflictSubjectViewModel? _selectedConflictSubject;
    [ObservableProperty] private string _conflictSubjectFilter = "Open"; // Open | Resolved | Ignored
    [ObservableProperty] private int _openConflictSubjectCount;
    [ObservableProperty] private int _resolvedConflictSubjectCount;
    [ObservableProperty] private int _ignoredConflictSubjectCount;
    [ObservableProperty] private PatchReceiptViewModel? _latestPatchReceipt;
    [ObservableProperty] private int _benignConflictCount;
    [ObservableProperty] private int _campaignPartOverlapCount;
    [ObservableProperty] private bool _showCampaignPartOverlaps;
    [ObservableProperty] private bool _isPatchApplyInProgress;
    [ObservableProperty] private bool _hasMissingOverrideSourceWarning;
    [ObservableProperty] private string _missingOverrideSourceSummary = string.Empty;

    [ObservableProperty] private bool _showSameContentConflicts;
    [ObservableProperty] private bool _isDraftConflictPreview;
    [ObservableProperty] private bool _isDraftConflictPreviewStale;
    [ObservableProperty] private int _uncheckedConflictModCount;
    [ObservableProperty] private bool _hasConflictReportBanner;
    [ObservableProperty] private string _conflictReportBannerText = string.Empty;
    [ObservableProperty] private Tone _conflictReportBannerTone = Tone.Neutral;

    [ObservableProperty] private string _conflictEmptyStateText = Loc.Pick("请先检查冲突。", "Check for conflicts first.");
    [ObservableProperty] private string _conflictEmptyStateGlyph = "INFO";
    [ObservableProperty] private Tone _conflictEmptyStateTone = Tone.Neutral;

    [ObservableProperty] private string _conflictSearchText = string.Empty;
    [ObservableProperty] private bool _isOverrideConfirmOpen;
    [ObservableProperty] private OverridePreview? _pendingOverridePreview;
    [ObservableProperty] private int _activeOverrideRuleCount;
    [ObservableProperty] private bool _hasOrphanOverridePatchFile;

    public bool HasSelectedConflict => SelectedConflict is not null;
    // At narrow widths each resource becomes a row of named choices. Avoid losing the
    // category to horizontal scrolling. Keep the matrix when all providers fit.
    public bool UseStackedMixChoices
    {
        get
        {
            if (SelectedConflictSubject is not { } subject) return false;
            var usable = ViewportWidth - NavRailWidth.Value - (IsCompactWindow ? 0 : ConflictRailWidth.Value + 14) - 55;
            return IsUltraCompactWindow ||
                usable < ConflictMatrixCategoryWidth.Value + ConflictMatrixColumnWidth * subject.ColumnCount;
        }
    }

    public bool HasSelectedConflictSubject => SelectedConflictSubject is not null;
    public bool HasFilteredConflictSubjects => FilteredConflictSubjects.Count > 0;
    public bool IsSelectedSubjectAllIgnored =>
        SelectedConflictSubject is { Rows.Count: > 0 } subject && subject.Rows.All(r => r.IsIgnored);
    public string SelectedSubjectIgnoreButtonText => IsSelectedSubjectAllIgnored
        ? Loc.Pick("取消忽略此对象", "Unignore Target")
        : Loc.Pick("忽略此对象", "Ignore Target");
    public bool IsSelectedSubjectManualCampaignFamily
    {
        get
        {
            var subject = SelectedConflictSubject;
            if (subject is null || subject.Columns.Count < 2) return false;
            var key = CampaignPartFamilyDetector.NormalizeManualGroupKey(subject.Columns.Select(c => c.StableKey));
            return !string.IsNullOrEmpty(key) && _manualCampaignFamilyGroups.Contains(key);
        }
    }
    public string SelectedSubjectCampaignFamilyButtonText => IsSelectedSubjectManualCampaignFamily
        ? Loc.Pick("取消同地图分P", "Unmark Parts")
        : Loc.Pick("同地图分P", "Campaign Parts");
    public bool HasLatestPatchReceipt => LatestPatchReceipt is not null;
    public bool HasBenignConflicts => BenignConflictCount > 0 || CampaignPartOverlapCount > 0;
    public string BenignCollapseText => CampaignPartOverlapCount > 0
        ? Loc.Pick(
            $"已自动折叠 {BenignConflictCount} 项无害重叠（含 {CampaignPartOverlapCount} 项同地图分 P 共用资源）",
            $"Folded {BenignConflictCount} benign overlap(s) (incl. {CampaignPartOverlapCount} campaign-part shares)")
        : Loc.Pick(
            $"另有 {BenignConflictCount} 项无害重叠已折叠",
            $"{BenignConflictCount} benign overlap(s) folded");
    public bool HasActiveOverrideRules => ActiveOverrideRuleCount > 0;
    public bool HasClearableOverridePatch => ActiveOverrideRuleCount > 0 || HasOrphanOverridePatchFile;
    public string ClearOverridePatchButtonLabel => ActiveOverrideRuleCount > 0
        ? Loc.Pick($"清除 {ActiveOverrideRuleCount} 条覆盖补丁", $"Clear {ActiveOverrideRuleCount} Patch Rule(s)")
        : Loc.Pick("清除残留覆盖补丁", "Clear Orphan Patch");

    /// <summary>v3.0 补丁风险档位语义色调。</summary>
    public Tone OverrideRiskTone => PendingOverridePreview?.Tier switch
    {
        OverrideTier.SafeCosmetic => Tone.Ok,
        OverrideTier.ModelCaution => Tone.Pending,
        _ => Tone.Danger,
    };

    partial void OnSelectedConflictChanged(ConflictItemViewModel? value) => OnPropertyChanged(nameof(HasSelectedConflict));
    partial void OnSelectedConflictSubjectChanged(ConflictSubjectViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedConflictSubject));
        OnPropertyChanged(nameof(UseStackedMixChoices));
        OnPropertyChanged(nameof(IsSelectedSubjectAllIgnored));
        OnPropertyChanged(nameof(SelectedSubjectIgnoreButtonText));
        OnPropertyChanged(nameof(IsSelectedSubjectManualCampaignFamily));
        OnPropertyChanged(nameof(SelectedSubjectCampaignFamilyButtonText));
        if (value is not null && value.Rows.Count > 0)
        {
            SelectedConflict = value.Rows[0].Conflict;
        }
    }

    partial void OnConflictSubjectFilterChanged(string value)
    {
        RefreshFilteredConflictSubjects(refreshSnapshot: true);
    }

    [RelayCommand]
    private void SetConflictSubjectFilter(string filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
        {
            ConflictSubjectFilter = filter;
        }
    }
    partial void OnLatestPatchReceiptChanged(PatchReceiptViewModel? value) => OnPropertyChanged(nameof(HasLatestPatchReceipt));
    partial void OnBenignConflictCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasBenignConflicts));
        OnPropertyChanged(nameof(BenignCollapseText));
    }

    partial void OnCampaignPartOverlapCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasBenignConflicts));
        OnPropertyChanged(nameof(BenignCollapseText));
    }

    partial void OnShowCampaignPartOverlapsChanged(bool value)
    {
        if (_suppressFilterRefresh) return;
        _conflictSearchDebouncer.CancelPending();
        ApplyConflictFilter();
    }

    partial void OnShowSameContentConflictsChanged(bool value)
    {
        if (_suppressFilterRefresh) return;
        _conflictSearchDebouncer.CancelPending();
        ApplyConflictFilter();
    }

    partial void OnConflictSearchTextChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _conflictSearchDebouncer.Schedule();
    }

    partial void OnActiveOverrideRuleCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasActiveOverrideRules));
        OnPropertyChanged(nameof(HasClearableOverridePatch));
        OnPropertyChanged(nameof(ClearOverridePatchButtonLabel));
    }

    partial void OnHasOrphanOverridePatchFileChanged(bool value)
    {
        OnPropertyChanged(nameof(HasClearableOverridePatch));
        OnPropertyChanged(nameof(ClearOverridePatchButtonLabel));
    }

    partial void OnPendingOverridePreviewChanged(OverridePreview? value)
    {
        OnPropertyChanged(nameof(OverrideRiskTone));
        OnPropertyChanged(nameof(LocalizedOverridePreview));
    }

    // Keep the original review object for validation. Only the view consumes this copy.
    public OverridePreview? LocalizedOverridePreview =>
        PendingOverridePreview is { } preview ? DescribeOverride(preview) : null;

    internal static OverridePreview DescribeOverride(OverridePreview preview)
    {
        if (!preview.Allowed)
        {
            if (!Loc.IsEnglish) return preview;
            var blocked = preview.Tier == OverrideTier.BlockedLogic;
            return preview with
            {
                RiskBadgeText = blocked ? "Protected resource" : "Preview unavailable",
                FinalEffectHeadline = blocked ? "Choose one provider for this resource."
                    : $"Could not read all files in {preview.WinnerDisplayName}.",
                CoveredDetail = preview.ConflictPath,
                RiskWarning = blocked
                    ? "Replacing map logic or scripts can break events and multiplayer sessions. Keep one mod and disable the others."
                    : "Check for unfinished downloads or damaged files, then refresh the library and preview again.",
            };
        }
        var model = preview.Tier == OverrideTier.ModelCaution;
        var name = preview.WinnerDisplayName;
        var others = string.Join(Loc.Pick("、", ", "), preview.LoserDisplayNames);
        var count = preview.FilesToBundle.Count;
        return preview with
        {
            RiskBadgeText = model ? Loc.Pick("中风险 · 模型替换", "Model · moderate risk")
                : Loc.Pick("低风险 · 外观或音效", "Cosmetic · low risk"),
            FinalEffectHeadline = Loc.Pick($"优先使用「{name}」的资源，保留其他 MOD。",
                $"Use files from {name} and keep the other mods enabled."),
            CoveredDetail = Loc.Pick($"补丁包含 {count} 个文件。", count == 1 ? "The patch includes one file." : $"The patch includes {count} files.") +
                (others.Length == 0 ? "" : Loc.Pick($"以下 MOD 的同名资源会被覆盖，其余内容保留。\n{others}",
                    $" Only matching resources from these mods will be replaced.\n{others}")),
            RiskWarning = (model
                ? Loc.Pick("不同骨骼可能导致动作错位或贴图缺失。启用一致性检查的服务器可能拒绝连接。",
                    "Different skeletons may cause broken animations or missing textures. Servers enforcing consistency may reject the model.")
                : Loc.Pick("新贴图可能遮住地图中的提示文字。",
                    "New textures can hide clues or instructions in maps.")) +
                Loc.Pick("原 MOD 文件不变，可清除覆盖补丁还原。",
                    " Remove the patch to restore the original resources. The source files stay intact."),
        };
    }

    partial void OnIsOverrideConfirmOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));

    [RelayCommand]
    private void DismissPatchReceipt() => LatestPatchReceipt = null;

    private void RefreshConflictBannerPresentation()
    {
        var presentation = _previewCoordinator.BuildBannerPresentation();
        IsDraftConflictPreview = _previewCoordinator.IsDraftPreviewActive;
        IsDraftConflictPreviewStale = presentation.IsStaleDraftPreview;
        OnPropertyChanged(nameof(ConflictCountCaption));
        UncheckedConflictModCount = _previewCoordinator.UncheckedModCount;
        HasConflictReportBanner = presentation.IsVisible;
        ConflictReportBannerText = presentation.Text;
        ConflictReportBannerTone = presentation.IsStaleDraftPreview || _previewCoordinator.UncheckedModCount > 0
            ? Tone.Pending
            : (_previewCoordinator.IsDraftPreviewActive ? Tone.Patched : Tone.Neutral);

        var active = _previewCoordinator.ActiveReport;
        var skipped = _previewCoordinator.UncheckedModCount;
        if (Loc.IsEnglish)
        {
            ConflictReportBannerText = active switch
            {
                null => "",
                { IsStale: true } => "Draft changed. Check conflicts again before relying on this preview." +
                    (skipped == 0 ? "" : $" Previously unchecked mods — {skipped}."),
                _ when skipped > 0 => $"{(IsDraftConflictPreview ? "Draft" : "Saved settings")} · Checked {active.Report.AnalyzedMods} of {active.Report.EnabledMods} mods. Skipped {skipped}.",
                _ when IsDraftConflictPreview => $"Draft preview · Checked {active.Report.AnalyzedMods} mods. No settings changed.",
                _ => $"Saved settings · Checked {active.Report.AnalyzedMods} mods.",
            };
        }

        // The search and bucket affect the matrix only. Never infer a clean report from an empty list.
        (ConflictEmptyStateText, ConflictEmptyStateTone) = active switch
        {
            null => (Loc.Pick("请先检查冲突。", "Check for conflicts first."), Tone.Neutral),
            _ when presentation.IsStaleDraftPreview => (Loc.Pick(presentation.EmptyStateText,
                "The preview is out of date. Check the current draft again."), Tone.Pending),
            _ when skipped > 0 => (Loc.Pick(presentation.EmptyStateText,
                $"Cannot rule out conflicts. Check the {skipped} unreadable mods for missing files or parts."), Tone.Pending),
            _ when HasFilteredConflictSubjects => (Loc.Pick("请选择一项冲突查看来源。",
                "Select a conflict to review its sources."), Tone.Neutral),
            _ when !string.IsNullOrWhiteSpace(ConflictSearchText) => (Loc.Pick(
                $"当前分栏没有匹配的冲突。清除搜索可查看全部结果。报告中有 {ConflictPathCount} 条待处理路径。",
                $"No matching conflicts in this tab. Clear the search to review results. Open paths in the full report — {ConflictPathCount}."), Tone.Neutral),
            _ when HasOpenConflicts || ConflictSubjectFilter != "Open" => (Loc.Pick(
                $"当前分栏没有条目。报告中有 {ConflictPathCount} 条待处理路径。",
                $"No targets in this tab. Open paths in the full report — {ConflictPathCount}."), Tone.Neutral),
            _ when IsDraftConflictPreview => (Loc.Pick(presentation.EmptyStateText,
                "No unresolved conflicts found in this draft."), Tone.Ok),
            _ => (Loc.Pick("当前磁盘配置没有待处理的冲突。", "No pending conflicts in the saved settings."), Tone.Ok),
        };
        ConflictEmptyStateGlyph = ConflictEmptyStateTone switch { Tone.Ok => "OK", Tone.Pending => "WARN", _ => "INFO" };
    }

    private IReadOnlyList<OverrideRuleRecord> RefreshMissingOverrideSourceStatus()
    {
        try
        {
            var missing = _overrideService.FindRulesWithMissingSource();
            HasMissingOverrideSourceWarning = missing.Count > 0;
            MissingOverrideSourceSummary = missing.Count > 0
                ? $"有 {missing.Count} 条覆盖补丁规则的原胜出 MOD VPK 已缺失（现有补丁副本仍可继续生效，可随时撤销对应规则或清除全部补丁）。"
                : string.Empty;
            return missing;
        }
        catch
        {
            HasMissingOverrideSourceWarning = false;
            MissingOverrideSourceSummary = string.Empty;
            return Array.Empty<OverrideRuleRecord>();
        }
    }

    private async Task<double> RebuildConflictsFromActiveReportAsync(bool migrateMatchedLegacyKeys = false)
    {
        var active = _previewCoordinator.ActiveReport;
        _lastConflictReport = active?.Report;

        if (active is null)
        {
            _conflictRebuildCoordinator.CancelActive();
            _allConflicts.Clear();
            FilteredConflicts.Clear();
            ConflictSubjects.Clear();
            FilteredConflictSubjects.Clear();
            _stickySubjectOrder.Clear();
            _stickyFilteredSubjectKeys.Clear();
            SelectedConflict = null;
            SelectedConflictSubject = null;
            OpenConflictSubjectCount = 0;
            ResolvedConflictSubjectCount = 0;
            IgnoredConflictSubjectCount = 0;
            OnPropertyChanged(nameof(HasFilteredConflictSubjects));
            BenignConflictCount = 0;
            ConflictPathCount = 0;
            ConflictModCount = 0;
            HasMissingOverrideSourceWarning = false;
            MissingOverrideSourceSummary = string.Empty;
            RefreshConflictBannerPresentation();
            return 0;
        }

        // C3：在 UI 线程捕获不可变输入快照，规则读取、冲突分组、同战役分 P 折叠、文案摘要、补丁判定与排序全部在后台线程执行。
        // 严格分离磁盘报告与草稿报告的覆盖补丁判定（active.PatchModEnabledInReport）。
        var displayNameByKey = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
        var ignoredSnapshot = new HashSet<string>(_ignoredConflictKeys, StringComparer.Ordinal);
        // R-01：使用单一共享生产映射入口 CampaignPartDescriptor.FromMod，彻底消除魔法字符串漂移
        var campaignDescriptors = _allMods
            .Select(m => CampaignPartDescriptor.FromMod(m.StableKey, m.DisplayName, m.Mod.HasMissions, m.EffectAnalysis))
            .ToList();
        var manualFamiliesSnapshot = _manualCampaignFamilyGroups.ToList();
        var campaignFamilies = CampaignPartFamilyDetector.Build(campaignDescriptors, manualFamiliesSnapshot);

        var result = await _conflictRebuildCoordinator.RebuildAsync(new ConflictRebuildRequest
        {
            ActiveReport = active,
            LoadOverrideRules = () => _overrideService.LoadRules(),
            IgnoredConflictKeys = ignoredSnapshot,
            DisplayNameByKey = displayNameByKey,
            CampaignFamilies = campaignFamilies,
        });

        if (result.Outcome != ConflictRebuildOutcome.Applied
            || !ReferenceEquals(_previewCoordinator.ActiveReport, active))
        {
            return result.GroupElapsedMs;
        }

        var prevKey = SelectedConflict?.ConflictKey;
        var prevPath = SelectedConflict?.EntryPath;
        var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);

        if (migrateMatchedLegacyKeys)
        {
            // 仅将当前报告中已命中的旧 v1 忽略键在内存中无损升级为 v2，未命中旧键原样保留，绝不丢弃
            ConflictGrouping.MigrateMatchedLegacyIgnoreKeys(result.Groups, _ignoredConflictKeys);
        }

        lock (_conflictUiSyncGate)
        {
            var isIgnorePersisted = _workspaceAutoSave.IsPersistedConfirmed;
            _allConflicts.Clear();
            foreach (var group in result.Groups)
            {
                var vm = new ConflictItemViewModel(group, modsByKey, isIgnorePersisted);
                if (vm.Providers.Count >= 2)
                {
                    _allConflicts.Add(vm);
                }
            }

            ConflictPathCount = result.ActionableConflictCount;
            CampaignPartOverlapCount = result.CampaignPartOverlapCount;
            ConflictModCount = result.ConflictModCount;

            // 同步更新各 MOD 列表徽标为「实质异源冲突」路径（剔除同内容、sound.cache 与同地图分 P 共用资源噪音）
            foreach (var mod in _allMods)
            {
                var paths = result.ActionablePathsByMod.TryGetValue(mod.StableKey, out var list)
                    ? (IReadOnlyList<string>)list
                    : Array.Empty<string>();
                mod.UpdateConflicts(paths);
            }

            _conflictSearchDebouncer.CancelPending();
            ApplyConflictFilter();

            SelectedConflict = (prevKey is not null ? FilteredConflicts.FirstOrDefault(c => c.ConflictKey == prevKey) : null)
                               ?? (prevPath is not null ? FilteredConflicts.FirstOrDefault(c => c.EntryPath == prevPath) : null)
                               ?? FilteredConflicts.FirstOrDefault();
        }
        return result.GroupElapsedMs;
    }

    private void ApplyConflictFilter()
    {
        lock (_conflictUiSyncGate)
        {
            var q = ConflictSearchText.Trim();
            var matches = new List<ConflictItemViewModel>();

            foreach (var c in _allConflicts)
            {
                if (!ShowSameContentConflicts && c.SameContent) continue;
                if (!ShowCampaignPartOverlaps && c.IsCampaignPartOverlap) continue;

                if (!string.IsNullOrEmpty(q))
                {
                    var hit = c.EntryPath.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || c.PlainSummary.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || c.Providers.Any(p => p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));
                    if (!hit) continue;
                }

                matches.Add(c);
            }

            FilteredConflicts.SyncWith(matches);

            // 同步更新 v3.0 对象中心混搭矩阵（若当前停留在冲突页则维持既有行组顺序不重排，§6.7）
            var allowReorder = !string.Equals(ActiveSection, "Conflicts", StringComparison.OrdinalIgnoreCase)
                               || _stickySubjectOrder.Count == 0;
            RebuildConflictSubjects(allowReorder);
        }
    }

    [RelayCommand]
    private async Task ToggleIgnoreSelectedSubjectAsync()
    {
        if (!CanChangeWorkspace()) return;
        var subject = SelectedConflictSubject;
        if (subject is null || subject.Rows.Count == 0)
        {
            return;
        }

        var markIgnored = !subject.Rows.All(r => r.IsIgnored);
        foreach (var row in subject.Rows)
        {
            var providerKeys = row.Conflict.Providers.Select(p => p.StableKey).ToList();
            if (markIgnored)
            {
                ConflictGrouping.AddIgnore(_ignoredConflictKeys, providerKeys, row.Conflict.TopLevel, row.Conflict.EntryPaths);
            }
            else
            {
                ConflictGrouping.RemoveIgnore(_ignoredConflictKeys, providerKeys, row.Conflict.TopLevel, row.Conflict.EntryPaths);
            }
        }

        _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
        PersistWorkspaceState(explicitUserAction: true);

        if (_previewCoordinator.ActiveReport is not null)
        {
            await RebuildConflictsFromActiveReportAsync();
        }

        if (markIgnored)
            ShowWorkspaceOutcome($"已忽略对象「{subject.Title}」的全部冲突", "Ignored all conflicts for this item",
                "info", "可切换至「已忽略」随时恢复", "Restore them from Ignored.");
        else
            ShowWorkspaceOutcome($"已恢复对象「{subject.Title}」的冲突提醒", "Restored conflict alerts for this item");
    }

    /// <summary>v3.4：将当前冲突对象的参与 MOD 手动标记为「同地图分 P 配套包」，自动折叠它们之间的内部资源重叠。</summary>
    [RelayCommand]
    private async Task MarkSelectedSubjectAsCampaignFamilyAsync()
    {
        if (!CanChangeWorkspace()) return;
        var subject = SelectedConflictSubject;
        if (subject is null || subject.Columns.Count < 2)
        {
            return;
        }

        var groupKey = CampaignPartFamilyDetector.NormalizeManualGroupKey(subject.Columns.Select(c => c.StableKey));
        if (string.IsNullOrEmpty(groupKey))
        {
            return;
        }

        var added = _manualCampaignFamilyGroups.Add(groupKey);
        if (!added)
        {
            _manualCampaignFamilyGroups.Remove(groupKey);
        }

        OnPropertyChanged(nameof(IsSelectedSubjectManualCampaignFamily));
        OnPropertyChanged(nameof(SelectedSubjectCampaignFamilyButtonText));

        _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
        PersistWorkspaceState(explicitUserAction: true);

        var stillAutoGrouped = false;
        if (!added)
        {
            var descriptors = _allMods
                .Select(m => CampaignPartDescriptor.FromMod(m.StableKey, m.DisplayName, m.Mod.HasMissions, m.EffectAnalysis))
                .ToList();
            var familyAfter = CampaignPartFamilyDetector.Build(descriptors, _manualCampaignFamilyGroups);
            stillAutoGrouped = familyAfter.AreAllAutoGrouped(subject.Columns.Select(c => c.StableKey));
        }

        if (_previewCoordinator.ActiveReport is not null)
        {
            await RebuildConflictsFromActiveReportAsync();
        }

        if (added)
            ShowWorkspaceOutcome($"已将这 {subject.Columns.Count} 个 MOD 标记为「同地图分 P 配套包」，内部重叠已自动折叠",
                $"Grouped {subject.Columns.Count} mods as parts of one campaign", "success");
        else if (stillAutoGrouped)
            ShowWorkspaceOutcome("已移除手动分P标记（这些分包仍命中同战役自动归组规则，纯资源共享继续保持折叠）",
                "Removed the manual tag. Automatic grouping still folds shared campaign assets");
        else
            ShowWorkspaceOutcome($"已取消这 {subject.Columns.Count} 个 MOD 的「同地图分 P」标记",
                $"Removed the campaign tag from {subject.Columns.Count} mods");
    }

    private static int CategorySortWeight(string topLevel) => topLevel.ToLowerInvariant() switch
    {
        "models" => 0,
        "materials" => 1,
        "sound" => 2,
        "particles" => 3,
        "resource" => 4,
        "scripts" => 5,
        "maps" => 6,
        "missions" => 7,
        _ => 9,
    };

    [RelayCommand]
    private void ToggleConflictProviderDraft(string? stableKey)
    {
        if (!CanChangeWorkspace()) return;
        if (string.IsNullOrWhiteSpace(stableKey)) return;
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null) return;

        mod.DraftEnabled = !mod.DraftEnabled;
        if (mod.DraftEnabled)
            ShowWorkspaceOutcome($"已恢复「{mod.DisplayName}」为启用状态", $"Enabled “{mod.DisplayName}” in the draft", "success");
        else
            ShowWorkspaceOutcome($"已将「{mod.DisplayName}」标为待停用", $"Staged “{mod.DisplayName}” for disabling",
                "warning", "可继续给其余 MOD 选择无损优先补丁", "You can still select overrides for other mods.");
    }

    [RelayCommand]
    private async Task ToggleIgnoreSelectedConflictAsync()
    {
        if (SelectedConflict is null) return;
        await ToggleIgnoreConflictItemAsync(SelectedConflict);
    }

    private async Task ToggleIgnoreConflictItemAsync(ConflictItemViewModel conflict)
    {
        if (!CanChangeWorkspace()) return;
        var providerKeys = conflict.Providers.Select(p => p.StableKey).ToList();
        var nowIgnored = !conflict.IsIgnored;

        if (nowIgnored)
        {
            ConflictGrouping.AddIgnore(_ignoredConflictKeys, providerKeys, conflict.TopLevel, conflict.EntryPaths);
        }
        else
        {
            ConflictGrouping.RemoveIgnore(_ignoredConflictKeys, providerKeys, conflict.TopLevel, conflict.EntryPaths);
        }

        _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
        PersistWorkspaceState(explicitUserAction: true);

        // 忽略 / 取消忽略后严格保持当前报告来源（Disk 或 DraftPreview）、补丁状态及过期标志不变
        if (_previewCoordinator.ActiveReport is not null)
        {
            await RebuildConflictsFromActiveReportAsync();
        }

        if (nowIgnored)
            ShowWorkspaceOutcome("已忽略此冲突", "Ignored this conflict", "info",
                "不再计入冲突红标，随时可点「取消忽略」恢复", "Undo from Ignored to restore the alert.");
        else
            ShowWorkspaceOutcome("已取消忽略此冲突，重新纳入冲突提醒", "Restored this conflict alert");
    }

    /// <summary>冲突聚焦对比一键决策：保留用户选中的这一个 MOD，并把同一冲突中的其他 MOD 全部加入待停用草稿。</summary>
    [RelayCommand]
    private void KeepOnlyConflictProvider(string? keepStableKey)
    {
        if (!CanChangeWorkspace()) return;
        if (SelectedConflict is null || string.IsNullOrWhiteSpace(keepStableKey)) return;

        var keptName = keepStableKey;
        var disabledCount = 0;

        foreach (var p in SelectedConflict.Providers)
        {
            var mod = _allMods.FirstOrDefault(m => m.StableKey == p.StableKey);
            if (mod is null) continue;

            if (string.Equals(p.StableKey, keepStableKey, StringComparison.Ordinal))
            {
                mod.SetDraftSilent(true);
                keptName = mod.DisplayName;
            }
            else
            {
                mod.SetDraftSilent(false);
                disabledCount++;
            }
        }

        RecalculatePending();
        ShowWorkspaceOutcome($"已保留「{keptName}」并将另外 {disabledCount} 个冲突项标为待停用",
            $"Kept “{keptName}” and staged {disabledCount} other mods for disabling",
            "success", "点底部「应用更改」生效", "Choose Apply Changes to update the game.");
    }

    /// <summary>v3.0 混搭矩阵显式对象版「只留这个」：对该对象下全部类别的其余提供者做草稿停用（§6.7）。</summary>
    public void KeepOnlyForSubject(ConflictSubjectViewModel? subject, string? keepStableKey)
    {
        if (!CanChangeWorkspace() || subject is null || string.IsNullOrWhiteSpace(keepStableKey)) return;

        var keptName = keepStableKey;
        var disabledCount = 0;
        var disabledKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var col in subject.Columns)
        {
            var mod = _allMods.FirstOrDefault(m => m.StableKey == col.StableKey);
            if (mod is null) continue;

            if (string.Equals(col.StableKey, keepStableKey, StringComparison.Ordinal))
            {
                mod.SetDraftSilent(true);
                keptName = mod.DisplayName;
            }
            else
            {
                mod.SetDraftSilent(false);
                disabledKeys.Add(col.StableKey);
                disabledCount++;
            }
        }

        RecalculatePending();
        RebuildConflictSubjects(allowReorder: false);

        var hasPatchedFromDisabled = subject.Rows.Any(r =>
            r.IsOverridden
            && !string.IsNullOrWhiteSpace(r.Conflict.OverrideWinnerStableKey)
            && disabledKeys.Contains(r.Conflict.OverrideWinnerStableKey));

        var suffix = hasPatchedFromDisabled
            ? "点底部「应用更改」生效（注意：已有覆盖补丁副本仍将继续生效，可随时撤销或换边）"
            : "点底部「应用更改」生效";
        ShowWorkspaceOutcome($"已为「{subject.Title}」保留「{keptName}」并将另外 {disabledCount} 个 MOD 标为待停用",
            $"Kept “{keptName}” and staged {disabledCount} other mods for disabling",
            hasPatchedFromDisabled ? "warning" : "success", suffix,
            hasPatchedFromDisabled
                ? "Choose Apply Changes. Existing patch copies remain active until removed or replaced."
                : "Choose Apply Changes to update the game.");
    }
}
