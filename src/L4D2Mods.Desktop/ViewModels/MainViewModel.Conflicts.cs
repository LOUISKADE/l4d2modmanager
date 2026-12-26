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

    [ObservableProperty] private string _conflictEmptyStateText = "当前没有待处理的资源冲突，或请在左侧选择一条冲突";
    [ObservableProperty] private string _conflictEmptyStateGlyph = "OK";
    [ObservableProperty] private Tone _conflictEmptyStateTone = Tone.Ok;

    [ObservableProperty] private string _conflictSearchText = string.Empty;
    [ObservableProperty] private bool _isOverrideConfirmOpen;
    [ObservableProperty] private OverridePreview? _pendingOverridePreview;
    [ObservableProperty] private int _activeOverrideRuleCount;
    [ObservableProperty] private bool _hasOrphanOverridePatchFile;

    public bool HasSelectedConflict => SelectedConflict is not null;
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

        ConflictEmptyStateText = presentation.EmptyStateText;
        ConflictEmptyStateGlyph = presentation.EmptyStateGlyph;
        ConflictEmptyStateTone = presentation.IsStaleDraftPreview || _previewCoordinator.UncheckedModCount > 0
            ? Tone.Pending
            : Tone.Ok;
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

            RefreshConflictBannerPresentation();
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

    /// <summary>
    /// 按 <see cref="ConflictSubjectKey"/>（G3 + 正则兜底）将过滤后的非无害冲突聚合为对象中心「混搭矩阵」行组。
    /// 保留 <see cref="BenignConflictCount"/> 底部折叠计数，不把 <c>sound.cache</c> 等无害项塞进矩阵。
    /// </summary>
    internal void RebuildConflictSubjects(bool allowReorder)
    {
        lock (_conflictUiSyncGate)
        {
            RebuildConflictSubjectsCore(allowReorder);
        }
    }

    /// <summary>R-07 线程安全辅助：在 <c>_conflictUiSyncGate</c> 锁内原子判定非空并重建矩阵，防止与后台重载竞态。</summary>
    internal void RebuildConflictSubjectsIfNonEmpty(bool allowReorder)
    {
        lock (_conflictUiSyncGate)
        {
            if (_allConflicts.Count > 0)
            {
                RebuildConflictSubjectsCore(allowReorder);
            }
        }
    }

    private void RebuildConflictSubjectsCore(bool allowReorder)
    {
        var prevSubjectKey = SelectedConflictSubject?.Key;
        var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);
        var missingSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var missingRules = RefreshMissingOverrideSourceStatus();
        foreach (var missingRule in missingRules)
        {
            if (string.IsNullOrWhiteSpace(missingRule.ConflictPath))
            {
                continue;
            }

            foreach (var p in missingRule.ConflictPath.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                missingSourcePaths.Add(ConflictGrouping.NormalizeEntryPath(p));
            }
        }

        var benignCount = 0;
        var subjectBuckets = new Dictionary<string, (ConflictSubjectKey Key, List<ConflictItemViewModel> Items)>(StringComparer.Ordinal);

        foreach (var item in FilteredConflicts)
        {
            // 当用户显式勾选「含同地图分 P 重叠」时允许把同地图分 P 冲突展开审阅；否则按无害折叠
            var foldAsBenign = item.IsBenign && !(ShowCampaignPartOverlaps && item.IsCampaignPartOverlap);
            if (foldAsBenign)
            {
                benignCount++;
                continue;
            }

            var subjectKey = ConflictSubjectKey.Resolve(item);
            if (!subjectBuckets.TryGetValue(subjectKey.Key, out var bucket))
            {
                bucket = (subjectKey, new List<ConflictItemViewModel>());
                subjectBuckets[subjectKey.Key] = bucket;
            }

            bucket.Items.Add(item);
        }

        BenignConflictCount = benignCount;

        var builtSubjects = new List<ConflictSubjectViewModel>(subjectBuckets.Count);
        foreach (var (_, (subjectKey, items)) in subjectBuckets)
        {
            // 汇总该对象下所有竞争提供者（保持稳定顺序：按参与类别数降序，再按名称排序）
            var providerMap = new Dictionary<string, (ConflictProviderViewModel Sample, int RowCount)>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                foreach (var provider in item.Providers)
                {
                    if (providerMap.TryGetValue(provider.StableKey, out var existing))
                    {
                        providerMap[provider.StableKey] = (existing.Sample, existing.RowCount + 1);
                    }
                    else
                    {
                        providerMap[provider.StableKey] = (provider, 1);
                    }
                }
            }

            var orderedProviders = providerMap.Values
                .OrderByDescending(v => v.RowCount)
                .ThenBy(v => v.Sample.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.Sample.StableKey, StringComparer.Ordinal)
                .Select(v => v.Sample)
                .ToList();

            var rows = new List<ConflictCategoryRowViewModel>(items.Count);
            ConflictSubjectViewModel? subjectRef = null;

            var columns = orderedProviders.Select(p =>
            {
                modsByKey.TryGetValue(p.StableKey, out var modVm);
                var key = p.StableKey;
                return new ConflictProviderColumnViewModel
                {
                    StableKey = key,
                    DisplayName = modVm?.DisplayName ?? p.DisplayName,
                    PreviewPath = modVm?.PreviewPath ?? p.PreviewPath,
                    EffectSubtitle = modVm?.EffectSubtitle ?? p.EffectSubtitle,
                    ScopeText = modVm?.ScopeText ?? p.ScopeText,
                    ModTotalSizeText = modVm?.SizeText ?? p.ModTotalSizeText,
                    IsDraftEnabled = modVm?.DraftEnabled ?? p.IsCurrentlyEnabled,
                    ToggleDraftCommand = new RelayCommand(() => ToggleConflictProviderDraft(key)),
                    KeepOnlyCommand = new RelayCommand(() =>
                    {
                        if (subjectRef is not null)
                        {
                            KeepOnlyForSubject(subjectRef, key);
                        }
                    }),
                };
            }).ToList();

            var orderedItems = items
                .OrderBy(i => CategorySortWeight(i.TopLevel))
                .ThenBy(i => i.EntryPath, StringComparer.Ordinal)
                .ToList();

            foreach (var item in orderedItems)
            {
                var capturedItem = item;
                var providerByKey = item.Providers.ToDictionary(p => p.StableKey, StringComparer.Ordinal);
                var hasMissingSource = item.IsOverridden
                    && item.EntryPaths.Any(p => missingSourcePaths.Contains(ConflictGrouping.NormalizeEntryPath(p)));
                var hasDisabledWinner = item.IsOverridden
                    && !string.IsNullOrWhiteSpace(item.OverrideWinnerStableKey)
                    && modsByKey.TryGetValue(item.OverrideWinnerStableKey, out var winMod)
                    && !winMod.DraftEnabled;

                var cells = new List<MixCellViewModel>(columns.Count);
                foreach (var col in columns)
                {
                    var hasProvider = providerByKey.TryGetValue(col.StableKey, out var pVm);
                    if (!hasProvider)
                    {
                        cells.Add(new MixCellViewModel
                        {
                            ProviderStableKey = col.StableKey,
                            ProviderDisplayName = col.DisplayName,
                            CategoryTopLevel = item.TopLevel,
                            CategoryLabel = item.CategoryLabel,
                            IsPlaceholder = true,
                            IsGameRunning = IsGameRunning,
                        });
                        continue;
                    }

                    var isWinner = item.IsOverridden
                        && !string.IsNullOrWhiteSpace(item.OverrideWinnerStableKey)
                        && string.Equals(col.StableKey, item.OverrideWinnerStableKey, StringComparison.OrdinalIgnoreCase);
                    var isProviderDisabled = !col.IsDraftEnabled;
                    var capturedKey = col.StableKey;

                    cells.Add(new MixCellViewModel
                    {
                        ProviderStableKey = capturedKey,
                        ProviderDisplayName = col.DisplayName,
                        CategoryTopLevel = item.TopLevel,
                        CategoryLabel = item.CategoryLabel,
                        IsPlaceholder = false,
                        IsWinner = isWinner,
                        IsBlockedLogic = item.IsBlockedLogic,
                        IsSourceDisabledDraft = isWinner && isProviderDisabled,
                        IsMissingSourceVpk = isWinner && hasMissingSource,
                        IsProviderDisabledDraft = isProviderDisabled,
                        IsGameRunning = IsGameRunning,
                        SelectCommand = new AsyncRelayCommand(
                            () => RequestOverridePatchForAsync(capturedItem, capturedKey),
                            () => !item.IsBlockedLogic && !IsGameRunning && !isProviderDisabled),
                    });
                }

                rows.Add(new ConflictCategoryRowViewModel
                {
                    Conflict = capturedItem,
                    Cells = cells,
                    IsGameRunning = IsGameRunning,
                    BlockReasonText = capturedItem.IsBlockedLogic ? "脚本或地图逻辑冲突，只能保留一项。" : null,
                    HasDisabledWinnerWarning = hasDisabledWinner,
                    HasMissingSourceWarning = hasMissingSource,
                    UndoRuleCommand = capturedItem.IsOverridden
                        ? new AsyncRelayCommand(() => RemoveOverrideRuleAsync(capturedItem), () => !IsGameRunning && !IsBusy)
                        : null,
                    ToggleIgnoreCommand = new AsyncRelayCommand(() => ToggleIgnoreConflictItemAsync(capturedItem)),
                });
            }

            subjectRef = new ConflictSubjectViewModel
            {
                SubjectKey = subjectKey,
                Columns = columns,
                Rows = rows,
            };
            builtSubjects.Add(subjectRef);
        }

        // 排序策略（§6.7）：允许重排时按待处理优先级排序并记入粘性顺序；停留在冲突页期间维持原相对顺序不跳动
        if (allowReorder || _stickySubjectOrder.Count == 0)
        {
            builtSubjects.Sort((a, b) =>
            {
                var byResolved = a.IsAllResolved.CompareTo(b.IsAllResolved);
                if (byResolved != 0) return byResolved;
                var byOther = a.SubjectKey.IsFallbackOther.CompareTo(b.SubjectKey.IsFallbackOther);
                if (byOther != 0) return byOther;
                var byActionable = b.ActionableRowCount.CompareTo(a.ActionableRowCount);
                if (byActionable != 0) return byActionable;
                return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });
            _stickySubjectOrder.Clear();
            _stickySubjectOrder.AddRange(builtSubjects.Select(s => s.Key));
        }
        else
        {
            var orderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < _stickySubjectOrder.Count; i++)
            {
                orderIndex[_stickySubjectOrder[i]] = i;
            }

            builtSubjects.Sort((a, b) =>
            {
                var ia = orderIndex.TryGetValue(a.Key, out var idxA) ? idxA : int.MaxValue;
                var ib = orderIndex.TryGetValue(b.Key, out var idxB) ? idxB : int.MaxValue;
                if (ia != ib) return ia.CompareTo(ib);
                return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            foreach (var s in builtSubjects)
            {
                if (!orderIndex.ContainsKey(s.Key))
                {
                    _stickySubjectOrder.Add(s.Key);
                }
            }
        }

        ConflictSubjects.SyncWith(builtSubjects);
        RefreshFilteredConflictSubjects(refreshSnapshot: allowReorder || _stickyFilteredSubjectKeys.Count == 0, preferredSubjectKey: prevSubjectKey);
    }

    private static string ClassifySubjectBucket(ConflictSubjectViewModel subject)
    {
        if (subject.Rows.Count > 0 && subject.Rows.All(r => r.IsIgnored))
        {
            return "Ignored";
        }

        return subject.IsAllResolved ? "Resolved" : "Open";
    }

    private void RefreshFilteredConflictSubjects(bool refreshSnapshot, string? preferredSubjectKey = null)
    {
        lock (_conflictUiSyncGate)
        {
            RefreshFilteredConflictSubjectsCore(refreshSnapshot, preferredSubjectKey);
        }
    }

    private void RefreshFilteredConflictSubjectsCore(bool refreshSnapshot, string? preferredSubjectKey = null)
    {
        var openCount = 0;
        var resolvedCount = 0;
        var ignoredCount = 0;

        foreach (var s in ConflictSubjects)
        {
            switch (ClassifySubjectBucket(s))
            {
                case "Ignored":
                    ignoredCount++;
                    break;
                case "Resolved":
                    resolvedCount++;
                    break;
                default:
                    openCount++;
                    break;
            }
        }

        OpenConflictSubjectCount = openCount;
        ResolvedConflictSubjectCount = resolvedCount;
        IgnoredConflictSubjectCount = ignoredCount;

        // 初次切入且待处理为 0 但存在已定/已忽略对象时，不强行卡在空列表（除非用户显式选了该分栏）
        var activeBucket = ConflictSubjectFilter;
        if (refreshSnapshot)
        {
            _stickyFilteredSubjectKeys.Clear();
            foreach (var s in ConflictSubjects)
            {
                if (string.Equals(ClassifySubjectBucket(s), activeBucket, StringComparison.OrdinalIgnoreCase))
                {
                    _stickyFilteredSubjectKeys.Add(s.Key);
                }
            }
        }

        var visible = new List<ConflictSubjectViewModel>();
        foreach (var s in ConflictSubjects)
        {
            var matchesNow = string.Equals(ClassifySubjectBucket(s), activeBucket, StringComparison.OrdinalIgnoreCase);
            if (matchesNow || (!refreshSnapshot && _stickyFilteredSubjectKeys.Contains(s.Key)))
            {
                visible.Add(s);
            }
        }

        FilteredConflictSubjects.SyncWith(visible);
        OnPropertyChanged(nameof(HasFilteredConflictSubjects));

        var keyToKeep = preferredSubjectKey ?? SelectedConflictSubject?.Key;
        SelectedConflictSubject = (keyToKeep is not null ? FilteredConflictSubjects.FirstOrDefault(s => s.Key == keyToKeep) : null)
                                  ?? FilteredConflictSubjects.FirstOrDefault()
                                  ?? (keyToKeep is not null ? ConflictSubjects.FirstOrDefault(s => s.Key == keyToKeep) : null);
        OnPropertyChanged(nameof(IsSelectedSubjectAllIgnored));
        OnPropertyChanged(nameof(SelectedSubjectIgnoreButtonText));
    }

    [RelayCommand]
    private async Task ToggleIgnoreSelectedSubjectAsync()
    {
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

        var (msg, sev) = markIgnored
            ? _workspaceAutoSave.FormatActionOutcome($"已忽略对象「{subject.Title}」的全部冲突", "info", "可切换至「已忽略」随时恢复")
            : _workspaceAutoSave.FormatActionOutcome($"已恢复对象「{subject.Title}」的冲突提醒", "info");
        ShowToast(msg, sev);
    }

    /// <summary>v3.4：将当前冲突对象的参与 MOD 手动标记为「同地图分 P 配套包」，自动折叠它们之间的内部资源重叠。</summary>
    [RelayCommand]
    private async Task MarkSelectedSubjectAsCampaignFamilyAsync()
    {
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

        var (msg, sev) = added
            ? _workspaceAutoSave.FormatActionOutcome(
                Loc.Pick(
                    $"已将这 {subject.Columns.Count} 个 MOD 标记为「同地图分 P 配套包」，内部重叠已自动折叠",
                    $"Marked these {subject.Columns.Count} mods as companion campaign parts (overlaps folded)"),
                "success")
            : stillAutoGrouped
                ? _workspaceAutoSave.FormatActionOutcome(
                    Loc.Pick(
                        "已移除手动分P标记（这些分包仍命中同战役自动归组规则，纯资源共享继续保持折叠）",
                        "Removed manual tag (auto campaign-part detection still folds shared assets)"),
                    "info")
                : _workspaceAutoSave.FormatActionOutcome(
                    Loc.Pick(
                        $"已取消这 {subject.Columns.Count} 个 MOD 的「同地图分 P」标记",
                        $"Removed companion campaign-part tag from these {subject.Columns.Count} mods"),
                    "info");
        ShowToast(msg, sev);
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
        if (string.IsNullOrWhiteSpace(stableKey)) return;
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null) return;

        mod.DraftEnabled = !mod.DraftEnabled;
        var (msg, sev) = mod.DraftEnabled
            ? _workspaceAutoSave.FormatActionOutcome($"已恢复「{mod.DisplayName}」为启用状态", "success")
            : _workspaceAutoSave.FormatActionOutcome($"已将「{mod.DisplayName}」标为待停用", "warning", "可继续给其余 MOD 选择无损优先补丁");
        ShowToast(msg, sev);
    }

    [RelayCommand]
    private async Task ToggleIgnoreSelectedConflictAsync()
    {
        if (SelectedConflict is null) return;
        await ToggleIgnoreConflictItemAsync(SelectedConflict);
    }

    private async Task ToggleIgnoreConflictItemAsync(ConflictItemViewModel conflict)
    {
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

        var (msg, sev) = nowIgnored
            ? _workspaceAutoSave.FormatActionOutcome("已忽略此冲突", "info", "不再计入冲突红标，随时可点「取消忽略」恢复")
            : _workspaceAutoSave.FormatActionOutcome("已取消忽略此冲突，重新纳入冲突提醒", "info");
        ShowToast(msg, sev);
    }

    /// <summary>冲突聚焦对比一键决策：保留用户选中的这一个 MOD，并把同一冲突中的其他 MOD 全部加入待停用草稿。</summary>
    [RelayCommand]
    private void KeepOnlyConflictProvider(string? keepStableKey)
    {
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
        var (msg, sev) = _workspaceAutoSave.FormatActionOutcome(
            $"已保留「{keptName}」并将另外 {disabledCount} 个冲突项标为待停用",
            "success",
            "点底部「应用更改」生效");
        ShowToast(msg, sev);
    }

    /// <summary>v3.0 混搭矩阵显式对象版「只留这个」：对该对象下全部类别的其余提供者做草稿停用（§6.7）。</summary>
    public void KeepOnlyForSubject(ConflictSubjectViewModel? subject, string? keepStableKey)
    {
        if (subject is null || string.IsNullOrWhiteSpace(keepStableKey)) return;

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
        var (msg, sev) = _workspaceAutoSave.FormatActionOutcome(
            $"已为「{subject.Title}」保留「{keptName}」并将另外 {disabledCount} 个 MOD 标为待停用",
            hasPatchedFromDisabled ? "warning" : "success",
            suffix);
        ShowToast(msg, sev);
    }

    /// <summary>
    /// 弹出强注意力确认窗（旧 v2 入口，仍保持签名与行为完全兼容）。
    /// </summary>
    [RelayCommand]
    private void RequestOverridePatch(string? winnerStableKey)
    {
        if (SelectedConflict is null || string.IsNullOrWhiteSpace(winnerStableKey)) return;

        var guard = _targetGuard.ValidateGameMutation("生成覆盖补丁预览");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许生成覆盖补丁预览。", "warning");
            return;
        }

        var winnerMod = _allMods.FirstOrDefault(m => m.StableKey == winnerStableKey);
        if (winnerMod is null || string.IsNullOrWhiteSpace(winnerMod.PrimaryPath))
        {
            ShowToast("无法定位胜出 MOD 的 VPK 文件。", "error");
            return;
        }

        var pathCheck = OperationTargetGuard.ValidateModPathForInstallation(guard.Installation, winnerMod.PrimaryPath, winnerMod.DisplayName);
        if (!pathCheck.Allowed)
        {
            ShowToast(pathCheck.Reason ?? "胜出 MOD 路径不属于当前游戏目录。", "error");
            return;
        }

        var losers = SelectedConflict.Providers
            .Where(p => !string.Equals(p.StableKey, winnerStableKey, StringComparison.Ordinal))
            .Select(p => p.DisplayName)
            .ToList();

        PendingOverridePreview = _overrideService.BuildGroupPreview(
            SelectedConflict.EntryPaths,
            winnerMod.StableKey,
            winnerMod.PrimaryPath,
            winnerMod.DisplayName,
            losers);
        _targetGuard.RecordPendingOverride(guard.Installation);
        IsOverrideConfirmOpen = true;
    }

    /// <summary>
    /// v3.0 混搭矩阵显式目标补丁入口（§6.7）：
    /// - <see cref="OverrideTier.SafeCosmetic"/>：免弹窗立即串行写入并展示 <see cref="LatestPatchReceipt"/>；
    /// - <see cref="OverrideTier.ModelCaution"/>：走应用内精简确认框（默认焦点=确认），确认后写入；
    /// - <see cref="OverrideTier.BlockedLogic"/>：直接拦截并给出原因。
    /// </summary>
    public async Task RequestOverridePatchForAsync(ConflictItemViewModel? conflict, string? winnerStableKey)
    {
        if (conflict is null || string.IsNullOrWhiteSpace(winnerStableKey)) return;

        if (IsGameRunning)
        {
            ShowToast("L4D2 正在运行，补丁写入已锁定；请退出游戏后再调整混搭。", "warning");
            return;
        }

        var guard = _targetGuard.ValidateGameMutation("生成覆盖补丁");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许生成覆盖补丁。", "warning");
            return;
        }

        var winnerMod = _allMods.FirstOrDefault(m => m.StableKey == winnerStableKey);
        if (winnerMod is null || string.IsNullOrWhiteSpace(winnerMod.PrimaryPath))
        {
            ShowToast("无法定位胜出 MOD 的 VPK 文件。", "error");
            return;
        }

        // §6.7：已标为待停用的 MOD 不允许选为新的补丁胜出方
        if (!winnerMod.DraftEnabled)
        {
            ShowToast($"「{winnerMod.DisplayName}」当前处于待停用状态，请先恢复启用再选为胜出方。", "warning");
            return;
        }

        var pathCheck = OperationTargetGuard.ValidateModPathForInstallation(guard.Installation, winnerMod.PrimaryPath, winnerMod.DisplayName);
        if (!pathCheck.Allowed)
        {
            ShowToast(pathCheck.Reason ?? "胜出 MOD 路径不属于当前游戏目录。", "error");
            return;
        }

        var losers = conflict.Providers
            .Where(p => !string.Equals(p.StableKey, winnerStableKey, StringComparison.Ordinal))
            .Select(p => p.DisplayName)
            .ToList();

        var preview = _overrideService.BuildGroupPreview(
            conflict.EntryPaths,
            winnerMod.StableKey,
            winnerMod.PrimaryPath,
            winnerMod.DisplayName,
            losers);

        if (!preview.Allowed || preview.Tier == OverrideTier.BlockedLogic)
        {
            ShowToast(preview.BlockReason ?? "逻辑/地图文件禁止强行混盖，请改用「只留这个」。", "warning");
            return;
        }

        if (preview.Tier == OverrideTier.ModelCaution)
        {
            var confirm = await _dialogService.ConfirmAsync(new ConfirmRequest
            {
                Title = $"确认优先「{preview.WinnerDisplayName}」的 {conflict.CategoryLabel}",
                Message = preview.FinalEffectHeadline,
                DetailText = $"{preview.RiskWarning}\n将打包 {preview.FilesToBundle.Count} 个关联模型文件至 {ConflictOverrideService.PatchFileName}（不修改任何原 MOD）。",
                PrimaryButtonText = "生成覆盖补丁",
                CancelButtonText = "取消",
                Tone = Tone.Pending,
                IsDestructive = false,
                DefaultFocus = ConfirmDefaultFocus.Primary,
            });
            if (confirm != ConfirmResult.Primary)
            {
                return;
            }
        }

        var subjectTitle = ConflictSubjectKey.Resolve(conflict).DisplayName;
        await ApplyOverridePreviewInternalAsync(
            guard.Installation,
            preview,
            subjectTitle,
            conflict.CategoryLabel,
            requireGameStopped: true);
    }

    [RelayCommand]
    private void CancelOverridePatch()
    {
        IsOverrideConfirmOpen = false;
        PendingOverridePreview = null;
        _targetGuard.ClearPendingOverride();
    }

    [RelayCommand]
    private async Task ConfirmOverridePatchAsync()
    {
        if (PendingOverridePreview is null || !PendingOverridePreview.Allowed)
        {
            ShowToast("当前没有可生成的覆盖补丁预览，请重新点击卡片上的优先按钮。", "warning");
            return;
        }

        var guard = _targetGuard.ValidateGameMutation(
            "生成覆盖补丁",
            scopedArtifactInstallRoot: _targetGuard.PendingOverrideInstallRoot,
            scopedArtifactLabel: "覆盖补丁预览",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            IsOverrideConfirmOpen = false;
            PendingOverridePreview = null;
            _targetGuard.ClearPendingOverride();
            ShowToast(guard.Reason ?? "当前目录状态不允许生成覆盖补丁。", "warning");
            return;
        }

        var pathCheck = OperationTargetGuard.ValidateModPathForInstallation(
            guard.Installation,
            PendingOverridePreview.WinnerVpkPath,
            PendingOverridePreview.WinnerDisplayName);
        if (!pathCheck.Allowed)
        {
            IsOverrideConfirmOpen = false;
            PendingOverridePreview = null;
            _targetGuard.ClearPendingOverride();
            ShowToast(pathCheck.Reason ?? "补丁源文件路径不属于当前游戏目录。", "error");
            return;
        }

        var preview = PendingOverridePreview;
        var installation = guard.Installation;
        var subjectTitle = SelectedConflict is not null
            ? ConflictSubjectKey.Resolve(SelectedConflict).DisplayName
            : "冲突资源";
        var categoryLabel = SelectedConflict?.CategoryLabel ?? "资源";

        IsOverrideConfirmOpen = false;
        PendingOverridePreview = null;
        _targetGuard.ClearPendingOverride();

        await ApplyOverridePreviewInternalAsync(
            installation,
            preview,
            subjectTitle,
            categoryLabel,
            requireGameStopped: true);
    }

    private async Task ApplyOverridePreviewInternalAsync(
        GameInstallation installation,
        OverridePreview preview,
        string subjectTitle,
        string categoryLabel,
        bool requireGameStopped)
    {
        if (IsBusy)
        {
            ShowToast("当前正在执行扫描或同步，请稍候片刻再点击生成覆盖补丁。", "warning");
            return;
        }

        await _overrideApplyGate.WaitAsync();
        IsPatchApplyInProgress = true;
        var targetEntryPath = preview.ConflictPaths.FirstOrDefault() ?? preview.ConflictPath;
        var lease = BeginBusy("override-patch", "正在提取冲突文件并生成无损覆盖补丁 VPK…");

        try
        {
            var res = await Task.Run(() => _overrideService.ApplyOverride(installation, preview, requireGameStopped: requireGameStopped));

            // 若游戏目录中残留了缺少规则清单的旧补丁，提供一键安全覆盖重建，避免界面卡死
            if (!res.Success && (res.Error?.Contains("已有同名补丁但缺少规则清单", StringComparison.Ordinal) == true))
            {
                var rebuild = await _dialogService.ConfirmAsync(new ConfirmRequest
                {
                    Title = "发现残留覆盖补丁 · 确认重建",
                    Message = $"检测到游戏目录存在旧版残留补丁 addons\\{ConflictOverrideService.PatchFileName}，但本地缺少对应的规则清单。\n\n是否清除该残留补丁并按当前选择重新生成？（不会影响任何原 MOD 文件）",
                    PrimaryButtonText = "清除并重建",
                    CancelButtonText = "取消",
                    Tone = Tone.Pending,
                    IsDestructive = false,
                    DefaultFocus = ConfirmDefaultFocus.Primary,
                });
                if (rebuild == ConfirmResult.Primary)
                {
                    UpdateBusy(lease, "正在清理残留补丁并重新生成无损覆盖补丁…");
                    var clearRes = await Task.Run(() => _overrideService.ClearAllOverrides(installation, requireGameStopped: requireGameStopped));
                    if (clearRes.Success)
                    {
                        res = await Task.Run(() => _overrideService.ApplyOverride(installation, preview, requireGameStopped: requireGameStopped));
                    }
                    else
                    {
                        res = new OverrideApplyResult { Success = false, Error = $"清理残留补丁失败：{clearRes.Error}" };
                    }
                }
            }

            if (res.Success)
            {
                ActiveOverrideRuleCount = res.ActiveRuleCount;
                HasOrphanOverridePatchFile = false;
                var rulePaths = preview.ConflictPaths.Count > 0
                    ? preview.ConflictPaths
                    : new[] { preview.ConflictPath };

                LatestPatchReceipt = new PatchReceiptViewModel
                {
                    SubjectTitle = subjectTitle,
                    CategoryLabel = categoryLabel,
                    WinnerDisplayName = preview.WinnerDisplayName,
                    BundledFileCount = res.TotalBundledFiles,
                    ActiveRuleCount = res.ActiveRuleCount,
                    RuleConflictPaths = rulePaths,
                    Warnings = res.Warnings,
                    UndoRuleCommand = new AsyncRelayCommand(() => RemoveOverridePathsAsync(rulePaths, $"{subjectTitle} · {categoryLabel}"), () => !IsGameRunning && !IsBusy),
                    ClearAllPatchesCommand = ClearAllOverridePatchesCommand,
                };

                Activity.Record(ActivityKind.Patch, $"混搭补丁：{subjectTitle} · {categoryLabel}", $"采用 {preview.WinnerDisplayName}");
                EndBusy(ref lease);

                await LoadAndIndexAsync(installation.InstallRoot);

                // 尽量重新聚焦到刚刚打完补丁的冲突项，方便一眼看到「已补丁兼容」状态
                var matched = FilteredConflicts.FirstOrDefault(c =>
                    c.EntryPaths.Any(p => string.Equals(p.Replace('\\', '/').TrimStart('/'), targetEntryPath.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase)));
                if (matched is not null)
                {
                    SelectedConflict = matched;
                }

                // 在重扫之后弹出最终提示（若命中 G5 历史缺失源 VPK 复用提醒，诚实以 warning 展示并记入诊断日志）
                foreach (var warning in res.Warnings)
                {
                    DiagnosticLogs.Add($"[override] 提醒：{warning}");
                }

                var (applyToast, applySeverity) = StartupRecoveryCoordinator.FormatOverrideApplyToast(res, preview.WinnerDisplayName);
                ShowToast(applyToast, applySeverity);
                return;
            }

            ShowToast($"生成覆盖补丁失败：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"生成覆盖补丁发生异常：{ex.Message}", "error");
        }
        finally
        {
            PendingOverridePreview = null;
            _targetGuard.ClearPendingOverride();
            EndBusy(ref lease);
            IsPatchApplyInProgress = false;
            _overrideApplyGate.Release();
        }
    }

    /// <summary>
    /// v3.0 实接 G1 <see cref="ConflictOverrideService.RemoveRules"/>：安全撤销单条/单类覆盖规则（其余规则原样保留）。
    /// </summary>
    [RelayCommand]
    public async Task RemoveOverrideRuleAsync(ConflictItemViewModel? conflict)
    {
        if (conflict is null || conflict.EntryPaths.Count == 0) return;
        var label = $"{ConflictSubjectKey.Resolve(conflict).DisplayName} · {conflict.CategoryLabel}";
        await RemoveOverridePathsAsync(conflict.EntryPaths, label);
    }

    public async Task RemoveOverridePathsAsync(IReadOnlyList<string> conflictPaths, string label, bool requireGameStopped = true)
    {
        if (conflictPaths is null || conflictPaths.Count == 0) return;

        var guard = _targetGuard.ValidateGameMutation("撤销单条覆盖补丁规则");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许撤销补丁规则。", "warning");
            return;
        }

        if (IsBusy)
        {
            ShowToast("当前正在执行扫描或同步，请稍候片刻再撤销补丁规则。", "warning");
            return;
        }

        await _overrideApplyGate.WaitAsync();
        IsPatchApplyInProgress = true;
        var installation = guard.Installation;
        var lease = BeginBusy("override-remove", $"正在撤销「{label}」覆盖规则并重建补丁…");

        try
        {
            var res = await Task.Run(() => _overrideService.RemoveRules(installation, conflictPaths, requireGameStopped: requireGameStopped));
            if (res.Success)
            {
                ActiveOverrideRuleCount = res.ActiveRuleCount;
                LatestPatchReceipt = null;
                Activity.Record(ActivityKind.PatchClear, $"撤销覆盖规则：{label}", $"剩余 {res.ActiveRuleCount} 条规则");
                EndBusy(ref lease);

                await LoadAndIndexAsync(installation.InstallRoot);

                foreach (var warning in res.Warnings)
                {
                    DiagnosticLogs.Add($"[override] 提醒：{warning}");
                }

                var msg = res.ActiveRuleCount == 0
                    ? $"已撤销「{label}」覆盖规则，全部补丁已自动清空并还原配置。"
                    : $"已撤销「{label}」覆盖规则，剩余 {res.ActiveRuleCount} 条规则保持生效。";
                ShowToast(msg, res.Warnings.Count > 0 ? "warning" : "success");
                return;
            }

            ShowToast($"撤销覆盖规则失败：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"撤销覆盖规则异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
            IsPatchApplyInProgress = false;
            _overrideApplyGate.Release();
        }
    }

    [RelayCommand]
    private async Task AutoResolveSafeConflictsAsync(string? strategy)
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("一键智能解决全部安全冲突");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许生成覆盖补丁。", "warning");
            return;
        }

        var installation = guard.Installation;
        var useFocused = string.Equals(strategy, "Focused", StringComparison.OrdinalIgnoreCase);

        // 收集所有尚未解决、未忽略、非无害、非逻辑阻断的可安全混盖冲突组
        var candidates = _allConflicts
            .Where(c => !c.IsOverridden && !c.IsIgnored && !c.IsBenign && !c.IsBlockedLogic && c.Providers.Count >= 2)
            .ToList();

        if (candidates.Count == 0)
        {
            ShowToast("当前没有待处理的安全资源冲突（贴图/材质/音效/模型）。", "info");
            return;
        }

        // 建立加载顺序排名（addonlist.txt 越靠前优先级越高）与 MOD 查表
        var rankByAddonKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (_baselineDocument is { Exists: true })
        {
            for (var i = 0; i < _baselineDocument.Entries.Count; i++)
            {
                rankByAddonKey.TryAdd(_baselineDocument.Entries[i].NormalizedKey, i);
            }
        }

        var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);
        var previews = new List<OverridePreview>();

        foreach (var group in candidates)
        {
            var validProviders = group.Providers
                .Select(p => (Provider: p, Mod: modsByKey.TryGetValue(p.StableKey, out var m) ? m : null))
                .Where(x => x.Mod is not null
                            && !string.IsNullOrWhiteSpace(x.Mod.PrimaryPath)
                            && File.Exists(x.Mod.PrimaryPath))
                .ToList();

            if (validProviders.Count < 2) continue;

            // 仅自动解决纯外观/音效类（SafeCosmetic），避免静默强混高风险 3D 骨骼模型
            var tier = group.EntryPaths.Select(ConflictOverrideService.ClassifyTier).DefaultIfEmpty(OverrideTier.BlockedLogic).Max();
            if (tier != OverrideTier.SafeCosmetic) continue;

            (ConflictProviderViewModel Provider, ModItemViewModel? Mod) winner;
            if (useFocused)
            {
                // 专项小包优先策略：条目数越少越专一（例如单把武器皮肤胜过全武器合集）
                winner = validProviders
                    .OrderBy(x => x.Mod!.Mod.EntryCount > 0 ? x.Mod!.Mod.EntryCount : int.MaxValue)
                    .ThenBy(x => GetRank(x.Mod!.AddonListKey))
                    .First();
            }
            else
            {
                // 加载顺序高位优先策略：按 addonlist.txt 靠前条目胜出
                winner = validProviders
                    .OrderBy(x => GetRank(x.Mod!.AddonListKey))
                    .First();
            }

            var losers = validProviders
                .Where(x => !string.Equals(x.Provider.StableKey, winner.Provider.StableKey, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Provider.DisplayName)
                .ToList();

            var preview = _overrideService.BuildGroupPreview(
                group.EntryPaths,
                winner.Provider.StableKey,
                winner.Mod!.PrimaryPath!,
                winner.Provider.DisplayName,
                losers);

            if (preview.Allowed)
            {
                previews.Add(preview);
            }
        }

        if (previews.Count == 0)
        {
            ShowToast("未找到可一键无损解决的纯贴图/音效安全冲突（3D 模型冲突请在矩阵中手动确认）。", "info");
            return;
        }

        await _overrideApplyGate.WaitAsync();
        IsPatchApplyInProgress = true;
        var lease = BeginBusy("override-auto-resolve", $"正在一次性批量打包 {previews.Count} 组安全冲突的覆盖补丁…");

        try
        {
            var res = await Task.Run(() => _overrideService.ApplyOverridesBatch(installation, previews, requireGameStopped: true));
            if (res.Success)
            {
                ActiveOverrideRuleCount = res.ActiveRuleCount;
                HasOrphanOverridePatchFile = false;
                var strategyName = useFocused ? "专项小包优先" : "加载顺序高位优先";
                Activity.Record(ActivityKind.Patch, $"一键解决安全冲突（生效 {res.ActiveRuleCount} 条规则）", $"策略：{strategyName}");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                foreach (var w in res.Warnings)
                {
                    DiagnosticLogs.Add($"[auto-resolve] {w}");
                }

                if (res.Warnings.Count > 0)
                {
                    ShowToast(
                        $"已按「{strategyName}」处理部分安全冲突（打包 {res.TotalBundledFiles} 个文件），但跳过 {res.Warnings.Count} 项共享依赖冲突：{string.Join("；", res.Warnings)}",
                        "warning");
                }
                else
                {
                    ShowToast($"一键解决完成！按「{strategyName}」批量处理了 {previews.Count} 组安全冲突（共打包 {res.TotalBundledFiles} 个文件）。", "success");
                }

                return;
            }

            foreach (var w in res.Warnings)
            {
                DiagnosticLogs.Add($"[auto-resolve] {w}");
            }

            ShowToast($"一键解决失败：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"一键解决异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
            IsPatchApplyInProgress = false;
            _overrideApplyGate.Release();
        }

        int GetRank(string? addonKey)
        {
            if (string.IsNullOrWhiteSpace(addonKey)) return int.MaxValue;
            return rankByAddonKey.TryGetValue(L4D2Mods.Infrastructure.Configuration.AddonListDocument.Normalize(addonKey), out var r)
                ? r
                : int.MaxValue;
        }
    }

    [RelayCommand]
    private async Task PromoteManagedPatchesToTopAsync()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateGameMutation("置顶补丁加载优先级");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许修改配置。", "warning");
            return;
        }

        var installation = guard.Installation;
        var lease = BeginBusy("promote-patches", "正在将覆盖补丁与 VMT 修复包置顶至 addonlist.txt 首部…");
        try
        {
            var (ok, err) = await Task.Run(() =>
            {
                var success = _overrideService.PromoteManagedPatchesToTop(installation, out var error, requireGameStopped: true);
                return (success, error);
            });

            if (ok)
            {
                Activity.Record(ActivityKind.Patch, "置顶安全屋补丁优先级");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                ShowToast("已将覆盖补丁与着色器修复包置顶至 addonlist.txt 首部，确保最高加载优先级。", "success");
                return;
            }

            ShowToast($"置顶失败：{err}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task ClearAllOverridePatchesAsync()
    {
        var guard = _targetGuard.ValidateGameMutation("清除覆盖补丁");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许清除补丁。", "warning");
            return;
        }

        if (IsBusy)
        {
            ShowToast("当前正在执行扫描或同步，请稍候片刻再清除补丁。", "warning");
            return;
        }

        var confirm = await _dialogService.ConfirmAsync(new ConfirmRequest
        {
            Title = "清除覆盖补丁确认",
            Message = "确定要清除管理器生成的无损覆盖补丁（_00_l4d2mods_override.vpk）吗？\n清除后不会影响任何原 MOD 文件，冲突项将恢复默认加载状态。",
            PrimaryButtonText = "清除全部补丁",
            CancelButtonText = "取消",
            Tone = Tone.Danger,
            IsDestructive = true,
            DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (confirm != ConfirmResult.Primary) return;

        var installation = guard.Installation;
        var lease = BeginBusy("override-clear", "正在清除覆盖补丁并更新配置…");

        try
        {
            var res = await Task.Run(() => _overrideService.ClearAllOverrides(installation, requireGameStopped: true));
            if (res.Success)
            {
                ActiveOverrideRuleCount = 0;
                LatestPatchReceipt = null;
                Activity.Record(ActivityKind.PatchClear, "清除全部冲突覆盖补丁");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                ShowToast("已清除全部无损覆盖补丁，原 MOD 均保持完好。", "success");
                return;
            }

            ShowToast($"清除补丁失败：{res.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"清除补丁发生异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }
}
