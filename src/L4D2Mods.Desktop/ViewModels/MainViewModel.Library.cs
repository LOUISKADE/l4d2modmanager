using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Collections;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== MOD LIBRARY & FILTERS ====================
    public BatchObservableCollection<ModItemViewModel> FilteredMods { get; } = new();

    [ObservableProperty] private ModItemViewModel? _selectedMod;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _sourceFilter = "All"; // All | Workshop | Local
    [ObservableProperty] private string _statusFilter = "All"; // All | Enabled | Disabled | Broken
    [ObservableProperty] private string _scopeFilter = "All";  // All | all | host | personal | review
    [ObservableProperty] private bool _onlyConflicts;
    [ObservableProperty] private bool _onlyHasUpdate;
    [ObservableProperty] private bool _onlyModified;
    [ObservableProperty] private bool _onlyUnlisted;
    [ObservableProperty] private bool _isLibraryDrawerOpen = true;

    public string LibraryEmptyTitle => !HasInstallation
        ? Loc.Pick("还没有定位游戏目录", "Choose the game folder first")
        : TotalModCount == 0 ? FirstLoadoutTitle : Loc.Get("Str.Lib.EmptyTitle");
    public string LibraryEmptyHint => !HasInstallation
        ? Loc.Get("Str.Home.ChooseHelp")
        : TotalModCount == 0 ? FirstLoadoutHint : Loc.Get("Str.Lib.EmptyDesc");
    public string LibraryEmptyActionText => !HasInstallation
        ? Loc.Get("Str.Home.ChooseFolder")
        : TotalModCount == 0 ? Loc.Pick("重新扫描", "Rescan") : Loc.Get("Str.Lib.ClearFilters");
    public System.Windows.Input.ICommand LibraryEmptyAction => !HasInstallation
        ? ChooseGameFolderCommand : TotalModCount == 0 ? RefreshAllCommand : ClearFiltersCommand;
    private void NotifyLibraryZeroState()
    {
        OnPropertyChanged(nameof(LibraryCountText));
        OnPropertyChanged(nameof(LibrarySizeText));
        OnPropertyChanged(nameof(LibraryEmptyTitle));
        OnPropertyChanged(nameof(LibraryEmptyHint));
        OnPropertyChanged(nameof(LibraryEmptyActionText));
        OnPropertyChanged(nameof(LibraryEmptyAction));
    }

    public bool HasSelectedMod => SelectedMod is not null;
    public bool HasFilteredMods => FilteredMods.Count > 0;
    public bool ShowLibraryInspector => IsLibraryDrawerOpen && HasSelectedMod;
    public bool CanChangeVisibleMods => HasFilteredMods && CanEditAccountDraft;
    private long _filteredBytes;
    public string LibrarySizeText => FilteredModCount == TotalModCount ? TotalSizeText :
        Loc.Pick($"当前 {ModItemViewModel.FormatBytes(_filteredBytes)} · 全库 {TotalSizeText}",
            $"{ModItemViewModel.FormatBytes(_filteredBytes)} shown · {TotalSizeText} total");
    public int FilteredModCount => FilteredMods.Count;
    public string LibraryCountText => FilteredModCount == TotalModCount
        ? TotalModCount.ToString(System.Globalization.CultureInfo.CurrentCulture)
        : $"{FilteredModCount} / {TotalModCount}";
    // EqToBool compares case-insensitively, so "All" (no filter) needs its own UI key.
    public string LibraryScopeChoice
    {
        get => ScopeFilter == "All" ? "Any" : ScopeFilter;
        set => ScopeFilter = value == "Any" ? "All" : value;
    }

    public int ExtraFilterCount =>
        (string.Equals(SourceFilter, "All", StringComparison.OrdinalIgnoreCase) ? 0 : 1) +
        (ScopeFilter == "All" ? 0 : 1) + (OnlyConflicts ? 1 : 0) + (OnlyHasUpdate ? 1 : 0) +
        (OnlyModified ? 1 : 0) + (OnlyUnlisted ? 1 : 0);
    public bool HasActiveExtraFilters => ExtraFilterCount != 0;
    public string ExtraFilterSummary
    {
        get
        {
            var labels = new List<string>();
            if (SourceFilter == "Workshop") labels.Add(Loc.Pick("工坊", "Workshop"));
            if (SourceFilter == "Local") labels.Add(Loc.Pick("本地", "Local"));
            if (ScopeFilter != "All") labels.Add(ScopeFilter switch
            {
                "all" => Loc.Pick("全员必需", "Needed by all"),
                "host" => Loc.Pick("仅房主", "Host only"),
                "personal" => Loc.Pick("仅个人", "Personal"),
                _ => Loc.Pick("待确认", "Review"),
            });
            if (OnlyModified) labels.Add(Loc.Pick("已修改", "Modified"));
            if (OnlyUnlisted) labels.Add(Loc.Pick("未列入清单", "Unlisted"));
            if (OnlyConflicts) labels.Add(Loc.Pick("有冲突", "Conflicts"));
            if (OnlyHasUpdate) labels.Add(Loc.Pick("有更新", "Updates"));
            return labels.Count == 0 ? Loc.Pick("更多筛选条件", "More filters") :
                Loc.Pick("已筛选 · ", "Filtered by · ") + string.Join(" · ", labels);
        }
    }

    partial void OnSelectedModChanged(ModItemViewModel? value)
    {
        OnPropertyChanged(nameof(ShowLegacyPatchNotice));
        OnPropertyChanged(nameof(HasSelectedMod));
        OnPropertyChanged(nameof(ShowLibraryInspector));
        OnPropertyChanged(nameof(ShowLibraryControls));
    }

    [RelayCommand]
    private async Task MoveSelectedModUpAsync() => await ReorderSelectedModAsync(-1);

    [RelayCommand]
    private async Task MoveSelectedModDownAsync() => await ReorderSelectedModAsync(+1);

    [RelayCommand]
    private async Task MoveSelectedModToTopAsync() => await ReorderSelectedModAsync(int.MinValue);

    private async Task ReorderSelectedModAsync(int delta)
    {
        if (IsBusy || SelectedMod is null || string.IsNullOrWhiteSpace(SelectedMod.AddonListKey)) return;

        var guard = _targetGuard.ValidateGameMutation("调整 MOD 加载优先级顺序");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许调整加载顺序。", "Check write access to the current game folder before reordering mods.", "warning");
            return;
        }

        var installation = guard.Installation;
        var targetKey = SelectedMod.AddonListKey!;
        var targetName = SelectedMod.DisplayName;
        var reviewed = _baselineDocument?.Sha256;
        string? journal = null;
        string? appliedDigest = null;
        var lease = BeginBusy("reorder-addonlist", Loc.Pick($"正在调整「{targetName}」在 addonlist.txt 中的加载顺序…", $"Updating the load order for “{targetName}”…"));

        try
        {
            var outcome = await Task.Run(() =>
            {
                var reader = new L4D2Mods.Infrastructure.Configuration.AddonListReader();
                var doc = reader.Read(installation.AddonListPath);
                if (doc.Sha256 != reviewed)
                    return (Ok: false, Changed: false, Message: new UiMessage("清单已在其他地方改变，请刷新核对后再调整顺序。",
                        "The list changed elsewhere. Refresh and review before reordering."));
                if (!doc.Exists || doc.Problem is not null)
                {
                    return (Ok: false, Changed: false, Message: new UiMessage(doc.Problem ?? "缺少 addonlist.txt", "Cannot read addonlist.txt. Check the diagnostic log."));
                }

                var keys = doc.Entries.Select(e => e.Key).ToList();
                var normTarget = L4D2Mods.Infrastructure.Configuration.AddonListDocument.Normalize(targetKey);
                var currentIdx = keys.FindIndex(k =>
                    string.Equals(L4D2Mods.Infrastructure.Configuration.AddonListDocument.Normalize(k), normTarget, StringComparison.OrdinalIgnoreCase));

                if (currentIdx < 0)
                {
                    return (Ok: false, Changed: false, Message: new UiMessage("该 MOD 尚未登记在 addonlist.txt 中，请先启用并应用更改。", "Enable the mod and apply changes before reordering it."));
                }

                var newIdx = delta == int.MinValue
                    ? 0
                    : Math.Clamp(currentIdx + delta, 0, keys.Count - 1);

                if (newIdx == currentIdx)
                {
                    return (Ok: true, Changed: false, Message: new UiMessage(newIdx == 0 ? "该 MOD 已在加载顺序最顶部。" : "该 MOD 已在加载顺序最底部。", newIdx == 0 ? "This mod is already first." : "This mod is already last."));
                }

                var item = keys[currentIdx];
                keys.RemoveAt(currentIdx);
                keys.Insert(newIdx, item);

                var edit = new L4D2Mods.Infrastructure.Configuration.AddonListEditor().ComputeReorder(doc, keys);
                if (!edit.Changed)
                {
                    return (Ok: true, Changed: false, Message: new UiMessage("加载顺序未发生变化。", "Load order unchanged."));
                }

                var apply = new L4D2Mods.Infrastructure.Operations.AddonListApplier(
                    _workDirectory).Apply(installation, edit, requireGameStopped: true);
                if (apply.Success)
                {
                    journal = apply.JournalPath;
                    appliedDigest = apply.AfterSha256;
                }
                return apply.Success
                    ? (Ok: true, Changed: true, Message: new UiMessage($"已将「{targetName}」移至清单第 {newIdx + 1} 位。游戏挂载工坊后可能重排。", $"Moved “{targetName}” to position {newIdx + 1} in the list. The game may reorder Workshop items."))
                    : (Ok: false, Changed: false, Message: new UiMessage(apply.Error ?? "写入 addonlist.txt 失败。", "Could not update addonlist.txt. Check the diagnostic log."));
            });

            EndBusy(ref lease);
            if (outcome.Ok && outcome.Changed)
            {
                if (journal is not null)
                {
                    _targetGuard.RecordLastJournal(installation);
                    LastJournalPath = journal;
                    ShowApplyReceipt(reordered: true);
                }
                Activity.Record(Services.ActivityKind.Apply, Loc.Pick($"调整加载顺序：{targetName}", $"Reordered “{targetName}”"), outcome.Message.Text);
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: false,
                    acknowledgedListDigest: _listReview.SwitchedOnCount == 0 ? appliedDigest : null);
                ShowLocalizedToast(outcome.Message.Chinese, outcome.Message.English, "success");
            }
            else
            {
                if (!outcome.Ok) DiagnosticLogs.Add($"[order] {outcome.Message.Chinese}");
                ShowLocalizedToast(outcome.Message.Chinese, outcome.Message.English, outcome.Ok ? "info" : "warning");
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"调整加载顺序失败：{ex.Message}", $"Could not reorder mods: {ex.Message}"), "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private void ToggleLibraryDrawer() => IsLibraryDrawerOpen = !IsLibraryDrawerOpen;

    private long _whitelistRefreshGeneration;
    private readonly object _whitelistRefreshGate = new();
    private CancellationTokenSource? _whitelistRefreshCts;

    private void CancelActiveWhitelistRefresh()
    {
        CancellationTokenSource? toCancel;
        lock (_whitelistRefreshGate)
        {
            Interlocked.Increment(ref _whitelistRefreshGeneration);
            toCancel = _whitelistRefreshCts;
            _whitelistRefreshCts = null;
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
            toCancel.Dispose();
        }
    }

    /// <summary>v3.4：将非标准 VPK 工坊分发包（如 L4N 等 ZIP/7z/分卷包）加入或移出白名单（支持清理过期白名单键）。</summary>
    [RelayCommand]
    private async Task ToggleNonVpkWhitelistAsync(ModItemViewModel? mod)
    {
        if (!CanChangeWorkspace()) return;
        var target = mod ?? SelectedMod;
        if (target is null) return;

        var currentlyPersisted = _whitelistedNonVpkKeys.Contains(target.StableKey);
        if (!currentlyPersisted && !target.IsNonVpkArchive)
        {
            ShowToast(Loc.Pick("仅非标准 VPK 候选分发包允许加入此白名单。", "Only candidate Non-VPK archives can be added to this whitelist."), "warning");
            return;
        }

        var adding = !currentlyPersisted;
        if (adding)
        {
            _whitelistedNonVpkKeys.Add(target.StableKey);
        }
        else
        {
            _whitelistedNonVpkKeys.Remove(target.StableKey);
        }

        target.IsPersistedInNonVpkWhitelist = adding;
        _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
        PersistWorkspaceState(explicitUserAction: true);
        UpdateStats();
        ApplyFilter();

        if (_installation is not null && HasTrustedSnapshot)
        {
            // R-03：受请求代际、版本快照与取消令牌保护的白名单冲突刷新
            await RefreshConflictReportWithCurrentWhitelistAsync();
        }

        var msg = adding
            ? Loc.Pick(
                $"已将「{target.DisplayName}」加入非 VPK 白名单（不再报损坏或未检查警告，且防止误退订）。",
                $"Added \"{target.DisplayName}\" to Non-VPK Whitelist (suppressed corrupt/unchecked warnings & locked unsubscribe).")
            : Loc.Pick(
                $"已将「{target.DisplayName}」移出非 VPK 白名单。",
                $"Removed \"{target.DisplayName}\" from Non-VPK Whitelist.");
        ShowToast(msg, "info");
    }

    private async Task RefreshConflictReportWithCurrentWhitelistAsync()
    {
        if (_installation is null) return;
        if (_previewCoordinator.IsDraftPreviewActive)
        {
            await PreviewDraftConflictsAsync();
            return;
        }

        var installation = _installation;
        var expectedInstallRoot = installation.InstallRoot;
        var expectedVersion = _previewCoordinator.CurrentVersion;
        var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
        var wlSnapshot = new HashSet<string>(_whitelistedNonVpkKeys, StringComparer.Ordinal);
        var patchEnabled = _allMods.FirstOrDefault(m =>
            string.Equals(m.AddonListKey, L4D2Mods.Infrastructure.Conflicts.ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase))?.DiskEnabled == true;

        long myGeneration;
        CancellationTokenSource myCts;
        CancellationTokenSource? prevCts;
        lock (_whitelistRefreshGate)
        {
            myGeneration = Interlocked.Increment(ref _whitelistRefreshGeneration);
            prevCts = _whitelistRefreshCts;
            myCts = new CancellationTokenSource();
            _whitelistRefreshCts = myCts;
        }

        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
        }

        var ct = myCts.Token;
        try
        {
            L4D2Mods.Infrastructure.Conflicts.ConflictReport report;
            if (_usesDefaultConflictAnalyzer)
            {
                report = await Task.Run(() => new L4D2Mods.Infrastructure.Conflicts.ConflictAnalyzer().Analyze(
                    installation,
                    enabledOverrides: null,
                    titleByKey: titles,
                    preDiscovered: null,
                    preReadAddonList: null,
                    cancellationToken: ct,
                    whitelistedNonVpkKeys: wlSnapshot.Count > 0 ? wlSnapshot : null), ct);
            }
            else
            {
                report = await _conflictAnalyzer.AnalyzeAsync(
                    installation,
                    enabledOverrides: null,
                    titleByKey: titles,
                    cancellationToken: ct);
            }

            // R-03 代际、目录、库/草稿版本与白名单集合五重提交前校验：任何新操作发生后立刻丢弃过期结果，绝不覆盖新报告
            if (ct.IsCancellationRequested
                || Volatile.Read(ref _shutdownExecuted) != 0
                || myGeneration != Volatile.Read(ref _whitelistRefreshGeneration)
                || _installation is null
                || !OperationTargetGuard.PathsEqual(_installation.InstallRoot, expectedInstallRoot)
                || _previewCoordinator.IsDraftPreviewActive
                || _previewCoordinator.CurrentVersion != expectedVersion
                || !_whitelistedNonVpkKeys.SetEquals(wlSnapshot))
            {
                return;
            }

            var paths = report.BuildResourcePathsByMod();
            _previewCoordinator.CommitDiskReport(installation, report, paths, patchEnabled);
            await RebuildConflictsFromActiveReportAsync();
        }
        catch (OperationCanceledException)
        {
            // 被更新的刷新/切目录/草稿预检取代，静默退出
        }
        catch
        {
            // 刷新冲突失败不影响白名单落盘
        }
        finally
        {
            lock (_whitelistRefreshGate)
            {
                if (ReferenceEquals(_whitelistRefreshCts, myCts))
                {
                    _whitelistRefreshCts = null;
                }
            }

            myCts.Dispose();
        }
    }

    [RelayCommand]
    private void NavigateToConflictsForSelectedMod()
    {
        var mod = SelectedMod;
        ActiveSection = "Conflicts";
        if (mod is null) return;

        // 自动定位到该 MOD 相关的冲突对象与筛选结果，避免用户跳转后在长列表中手动查找
        ConflictSearchText = mod.DisplayName;
        _conflictSearchDebouncer.FlushNow();

        var matchingSubject = FilteredConflictSubjects.FirstOrDefault(s =>
            s.Columns.Any(c => string.Equals(c.StableKey, mod.StableKey, StringComparison.OrdinalIgnoreCase)))
            ?? ConflictSubjects.FirstOrDefault(s =>
                s.Columns.Any(c => string.Equals(c.StableKey, mod.StableKey, StringComparison.OrdinalIgnoreCase)));

        if (matchingSubject is not null)
        {
            if (!FilteredConflictSubjects.Contains(matchingSubject))
            {
                ConflictSubjectFilter = matchingSubject.Rows.All(r => r.IsIgnored)
                    ? "Ignored"
                    : (matchingSubject.IsAllResolved ? "Resolved" : "Open");
                _conflictSearchDebouncer.FlushNow();
            }

            SelectedConflictSubject = matchingSubject;
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.Schedule();
    }

    partial void OnSourceFilterChanged(string value) => RefreshExtraFilters();

    partial void OnStatusFilterChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnOnlyModifiedChanged(bool value) => RefreshExtraFilters();
    partial void OnOnlyUnlistedChanged(bool value) => RefreshExtraFilters();

    private void RefreshExtraFilters()
    {
        OnPropertyChanged(nameof(ExtraFilterCount));
        OnPropertyChanged(nameof(ExtraFilterSummary));
        OnPropertyChanged(nameof(HasActiveExtraFilters));
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnScopeFilterChanged(string value)
    {
        OnPropertyChanged(nameof(LibraryScopeChoice));
        RefreshExtraFilters();
    }

    partial void OnOnlyConflictsChanged(bool value) => RefreshExtraFilters();

    partial void OnOnlyHasUpdateChanged(bool value) => RefreshExtraFilters();

    [RelayCommand]
    private void StageUnlistedModOff(ModItemViewModel? item)
    {
        if (item is null || !CanChangeWorkspace() || !item.NeedsListChoice || !_allMods.Contains(item)
            || !_targetGuard.ValidateReadOnlyView("添加到停用草稿").Allowed) return;
        item.SetDraftSilent(false, registerUnlisted: true);
        if (!TryRecalculatePending()) return;
        ShowLocalizedToast("已加入停用草稿。应用后会在清单中明确登记为停用。",
            "Staged as disabled. Apply changes to record this choice in the list.", "info");
    }

    [RelayCommand]
    private void StageUnreadableModOff(ModItemViewModel? item)
    {
        if (item is null || !CanChangeWorkspace() || !item.ShowDangerProblemBanner || !_allMods.Contains(item) || !item.DraftEnabled)
            return;
        if (!_targetGuard.ValidateReadOnlyView("添加到停用草稿").Allowed) return;
        item.SetDraftSilent(false);
        if (!TryRecalculatePending()) return;
        ShowToast(Loc.Pick("已加入停用草稿。尚未写入游戏，原文件保留。",
            "Marked for disabling. The original file and game settings are unchanged."), "info");
    }

    [RelayCommand] private void SetSourceFilter(string value) => SourceFilter = value;
    [RelayCommand] private void SetStatusFilter(string value) => StatusFilter = value;
    [RelayCommand] private void SetScopeFilter(string value) => ScopeFilter = value;

    [RelayCommand]
    private void ClearFilters() => ResetFiltersFor(null);

    private static ModFilterProjection ProjectMod(ModItemViewModel mod) => new(
        mod.StableKey, mod.DisplayName, mod.EffectSubtitle, mod.WorkshopId, mod.AddonListKey,
        mod.Source, mod.DraftEnabled, mod.HasEffectiveProblem, mod.ScopeCode, mod.HasConflicts, mod.HasRemoteUpdate,
        mod.IsUnlisted && !mod.IsModified);

    // An explicit reset clears everything. A palette jump keeps every compatible criterion.
    private void ResetFiltersFor(ModItemViewModel? target)
    {
        var projection = target is null ? default : ProjectMod(target);
        bool Excludes(ModFilterCriteria criterion) => target is null || !ModLibraryDraftEngine.MatchesFilter(projection, criterion);
        _suppressFilterRefresh = true;
        try
        {
            _modSearchDebouncer.CancelPending();
            if (Excludes(new() { SearchText = SearchText })) SearchText = string.Empty;
            if (Excludes(new() { SourceFilter = SourceFilter })) SourceFilter = "All";
            if (Excludes(new() { StatusFilter = StatusFilter })) StatusFilter = "All";
            if (Excludes(new() { ScopeFilter = ScopeFilter })) ScopeFilter = "All";
            if (target?.HasConflicts != true) OnlyConflicts = false;
            if (target?.HasRemoteUpdate != true) OnlyHasUpdate = false;
            if (target?.IsModified != true) OnlyModified = false;
            if (target is null || target.Mod.Enabled.HasValue) OnlyUnlisted = false;
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var criteria = new ModFilterCriteria
        {
            SearchText = SearchText,
            SourceFilter = SourceFilter,
            StatusFilter = StatusFilter,
            ScopeFilter = ScopeFilter,
            OnlyConflicts = OnlyConflicts,
            OnlyHasUpdate = OnlyHasUpdate,
        };
        var matches = new List<ModItemViewModel>();

        foreach (var mod in _allMods)
        {
            if (OnlyModified && !mod.IsModified || OnlyUnlisted && mod.Mod.Enabled.HasValue) continue;
            if (ModLibraryDraftEngine.MatchesFilter(ProjectMod(mod), criteria))
            {
                matches.Add(mod);
            }
        }

        // 原地增量同步：保留仍在结果中的同一个对象实例，WPF 的选中项/详情面板不会因每次按键被清空。
        var prior = SelectedMod;
        FilteredMods.SyncWith(matches);
        SelectedMod = prior is not null && matches.Contains(prior) ? prior : matches.FirstOrDefault();
        _filteredBytes = matches.Sum(m => m.Mod.TotalBytes);
        OnPropertyChanged(nameof(LibrarySizeText));
        OnPropertyChanged(nameof(CanChangeVisibleMods));
        OnPropertyChanged(nameof(HasFilteredMods));
        OnPropertyChanged(nameof(FilteredModCount));
        OnPropertyChanged(nameof(LibraryCountText));
    }

    // ==================== BATCH DRAFT ACTIONS ====================
    [RelayCommand]
    private void EnableAllFiltered() => SetFilteredDraft(true);

    [RelayCommand]
    private void DisableAllFiltered() => SetFilteredDraft(false);

    private void SetFilteredDraft(bool enabled)
    {
        if (!CanChangeWorkspace()) return;
        // C3：批量操作前强制同步冲刷搜索防抖，确保始终以最新查询结果为准，绝不误操作过期列表。
        _modSearchDebouncer.FlushNow();

        // 刷新筛选后，刚修改的项目可能不再可见；先基于快照批量应用并仅统计实际改变的项。
        var targets = FilteredMods.ToList();
        var skippedText = enabled ? targets.RemoveAll(m => m.IsTextOnly && !m.DraftEnabled) : 0;
        var batch = ModLibraryDraftEngine.ApplyBatchDraft(
            targets,
            enabled,
            m => m.NeedsListChoice ? null : m.DraftEnabled,
            (m, value) => m.SetDraftSilent(value, registerUnlisted: true),
            m => m.StableKey);

        if (batch.ChangedCount > 0 && !TryRecalculatePending()) return;

        var action = enabled ? "启用" : "停用";
        var change = $"已将 {batch.ChangedCount} 项设为{action}";
        var english = $"{(enabled ? "Enabled" : "Disabled")} {batch.ChangedCount} in the draft";
        if (skippedText > 0)
        {
            change += $"，跳过 {skippedText} 个无法加载的纯文本文件";
            english += $". Skipped {skippedText} text-only files";
        }
        if (batch.ChangedCount == 0)
        {
            if (skippedText > 0)
            {
                ShowLocalizedToast(change, english, "warning");
                return;
            }
            ShowToast(Loc.Pick($"当前筛选中没有需要{action}的项。", "All matching mods already have this setting."), "info");
            return;
        }

        if (_targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            ShowWorkspaceOutcome(change, english);
            return;
        }

        ShowLocalizedToast(change + "（草稿待保存）。", english + " (not saved yet).");
    }

    [RelayCommand]
    private void StageDiagnosticDisable(string? stableKey)
    {
        if (IsBusy || _installation is null || string.IsNullOrWhiteSpace(stableKey)) return;
        var report = LatestCrashReport;
        var suspect = report?.SuspectMods?.FirstOrDefault(s => s.StableKey == stableKey);
        var current = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (current is null || suspect?.StatFingerprint is not { Length: > 0 } fingerprint ||
            current.Mod.StatFingerprint != fingerprint ||
            !string.Equals(report?.InstallationRoot, L4D2Mods.Core.Environment.GameInstallation.NormalizeInstallRoot(_installation.InstallRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            ShowLocalizedToast("这份报告与当前目录或文件不匹配。请刷新并重新诊断，草稿未改变。",
                "This report does not match the current installation or file. Refresh and diagnose again. Draft unchanged.", "warning");
            return;
        }
        StageDisableMod(stableKey);
    }

    [RelayCommand]
    private void StageDisableMod(string? stableKey)
    {
        if (!CanChangeWorkspace() || string.IsNullOrWhiteSpace(stableKey)) return;
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null) return;
        if (!mod.DraftEnabled && !mod.NeedsListChoice)
        {
            ShowLocalizedToast("这项 MOD 已停用或已在停用草稿中。", "Already disabled or staged for disabling.", "info");
            return;
        }
        mod.SetDraftSilent(false, registerUnlisted: true);
        if (!TryRecalculatePending()) return;
        if (!mod.IsModified)
        {
            ShowLocalizedToast("已撤销待启用选择，磁盘中仍为停用。", "Pending enable cancelled. It remains disabled on disk.", "info");
            return;
        }
        ShowWorkspaceOutcome($"已将「{mod.DisplayName}」标为待停用", $"Staged “{mod.DisplayName}” for disabling",
            "warning", "点底部「应用更改」写入配置", "Choose Apply Changes to update the game.");
    }
}
