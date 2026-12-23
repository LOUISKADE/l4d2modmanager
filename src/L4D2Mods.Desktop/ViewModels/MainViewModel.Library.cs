using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Collections;
using L4D2Mods.Desktop.Coordinators;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== MOD LIBRARY & FILTERS ====================
    public BatchObservableCollection<ModItemViewModel> FilteredMods { get; } = new();

    [ObservableProperty] private ModItemViewModel? _selectedMod;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _sourceFilter = "All"; // All | Workshop | Local
    [ObservableProperty] private string _statusFilter = "All"; // All | Enabled | Disabled | Broken
    [ObservableProperty] private string _scopeFilter = "All";  // All | all | personal | review
    [ObservableProperty] private bool _onlyConflicts;
    [ObservableProperty] private bool _onlyHasUpdate;
    [ObservableProperty] private bool _isLibraryDrawerOpen = true;

    public bool HasSelectedMod => SelectedMod is not null;
    public bool HasFilteredMods => FilteredMods.Count > 0;
    public int FilteredModCount => FilteredMods.Count;
    public bool HasActiveExtraFilters =>
        !string.Equals(SourceFilter, "All", StringComparison.OrdinalIgnoreCase)
        || OnlyConflicts
        || OnlyHasUpdate;

    partial void OnSelectedModChanged(ModItemViewModel? value) => OnPropertyChanged(nameof(HasSelectedMod));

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
            ShowToast(guard.Reason ?? "当前目录状态不允许调整加载顺序。", "warning");
            return;
        }

        var installation = guard.Installation;
        var targetKey = SelectedMod.AddonListKey!;
        var targetName = SelectedMod.DisplayName;
        var lease = BeginBusy("reorder-addonlist", $"正在调整「{targetName}」在 addonlist.txt 中的加载顺序…");

        try
        {
            var outcome = await Task.Run(() =>
            {
                var reader = new L4D2Mods.Infrastructure.Configuration.AddonListReader();
                var doc = reader.Read(installation.AddonListPath);
                if (!doc.Exists || doc.Problem is not null)
                {
                    return (Ok: false, Changed: false, Message: doc.Problem ?? "缺少 addonlist.txt");
                }

                var keys = doc.Entries.Select(e => e.Key).ToList();
                var normTarget = L4D2Mods.Infrastructure.Configuration.AddonListDocument.Normalize(targetKey);
                var currentIdx = keys.FindIndex(k =>
                    string.Equals(L4D2Mods.Infrastructure.Configuration.AddonListDocument.Normalize(k), normTarget, StringComparison.OrdinalIgnoreCase));

                if (currentIdx < 0)
                {
                    return (Ok: false, Changed: false, Message: "该 MOD 尚未登记在 addonlist.txt 中，请先启用并应用更改。");
                }

                var newIdx = delta == int.MinValue
                    ? 0
                    : Math.Clamp(currentIdx + delta, 0, keys.Count - 1);

                if (newIdx == currentIdx)
                {
                    return (Ok: true, Changed: false, Message: newIdx == 0 ? "该 MOD 已在加载顺序最顶部。" : "该 MOD 已在加载顺序最底部。");
                }

                var item = keys[currentIdx];
                keys.RemoveAt(currentIdx);
                keys.Insert(newIdx, item);

                var edit = new L4D2Mods.Infrastructure.Configuration.AddonListEditor().ComputeReorder(doc, keys);
                if (!edit.Changed)
                {
                    return (Ok: true, Changed: false, Message: "加载顺序未发生变化。");
                }

                var apply = new L4D2Mods.Infrastructure.Operations.AddonListApplier(
                    L4D2Mods.Infrastructure.Operations.AddonListApplier.DefaultWorkDirectory).Apply(installation, edit, requireGameStopped: true);
                return apply.Success
                    ? (Ok: true, Changed: true, Message: $"已将「{targetName}」移至第 {newIdx + 1} 位（越靠前优先级越高）。")
                    : (Ok: false, Changed: false, Message: apply.Error ?? "写入 addonlist.txt 失败。");
            });

            EndBusy(ref lease);
            if (outcome.Ok && outcome.Changed)
            {
                Activity.Record(Services.ActivityKind.Apply, $"调整加载顺序：{targetName}", outcome.Message);
                await LoadAndIndexAsync(installation.InstallRoot);
                ShowToast(outcome.Message, "success");
            }
            else
            {
                ShowToast(outcome.Message, outcome.Ok ? "info" : "warning");
            }
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private void ToggleLibraryDrawer() => IsLibraryDrawerOpen = !IsLibraryDrawerOpen;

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

    partial void OnSourceFilterChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveExtraFilters));
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnStatusFilterChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnScopeFilterChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnOnlyConflictsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasActiveExtraFilters));
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    partial void OnOnlyHasUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(HasActiveExtraFilters));
        if (_suppressFilterRefresh) return;
        _modSearchDebouncer.CancelPending();
        ApplyFilter();
    }

    [RelayCommand] private void SetSourceFilter(string value) => SourceFilter = value;
    [RelayCommand] private void SetStatusFilter(string value) => StatusFilter = value;
    [RelayCommand] private void SetScopeFilter(string value) => ScopeFilter = value;

    [RelayCommand]
    private void ClearFilters()
    {
        // C3: 清除多个筛选条件时抑制中间回调，合并为一次完整刷新
        _suppressFilterRefresh = true;
        try
        {
            _modSearchDebouncer.CancelPending();
            SearchText = string.Empty;
            SourceFilter = "All";
            StatusFilter = "All";
            ScopeFilter = "All";
            OnlyConflicts = false;
            OnlyHasUpdate = false;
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
            var projection = new ModFilterProjection(
                mod.StableKey,
                mod.DisplayName,
                mod.EffectSubtitle,
                mod.WorkshopId,
                mod.AddonListKey,
                mod.Source,
                mod.DraftEnabled,
                mod.HasProblem,
                mod.ScopeCode,
                mod.HasConflicts,
                mod.HasRemoteUpdate);

            if (ModLibraryDraftEngine.MatchesFilter(projection, criteria))
            {
                matches.Add(mod);
            }
        }

        // 原地增量同步：保留仍在结果中的同一个对象实例，WPF 的选中项/详情面板不会因每次按键被清空。
        FilteredMods.SyncWith(matches);
        OnPropertyChanged(nameof(HasFilteredMods));
        OnPropertyChanged(nameof(FilteredModCount));
    }

    // ==================== BATCH DRAFT ACTIONS ====================
    [RelayCommand]
    private void EnableAllFiltered() => SetFilteredDraft(true);

    [RelayCommand]
    private void DisableAllFiltered() => SetFilteredDraft(false);

    private void SetFilteredDraft(bool enabled)
    {
        // C3：批量操作前强制同步冲刷搜索防抖，确保始终以最新查询结果为准，绝不误操作过期列表。
        _modSearchDebouncer.FlushNow();

        // 刷新筛选后，刚修改的项目可能不再可见；先基于快照批量应用并仅统计实际改变的项。
        var batch = ModLibraryDraftEngine.ApplyBatchDraft(
            FilteredMods.ToList(),
            enabled,
            m => m.DraftEnabled,
            (m, value) => m.SetDraftSilent(value),
            m => m.StableKey);

        if (batch.ChangedCount > 0)
        {
            RecalculatePending();
        }

        var action = enabled ? "启用" : "停用";
        if (batch.ChangedCount == 0)
        {
            ShowToast($"当前筛选中没有需要{action}的项。", "info");
            return;
        }

        if (_targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            var (msg, sev) = _workspaceAutoSave.FormatActionOutcome($"已将 {batch.ChangedCount} 项设为{action}", "info");
            ShowToast(msg, sev);
            return;
        }

        ShowToast($"已将 {batch.ChangedCount} 项设为{action}（草稿待保存）。", "info");
    }

    [RelayCommand]
    private void StageDisableMod(string? stableKey)
    {
        if (string.IsNullOrWhiteSpace(stableKey)) return;
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null) return;

        mod.DraftEnabled = false;
        var (msg, sev) = _workspaceAutoSave.FormatActionOutcome(
            $"已将「{mod.DisplayName}」标为待停用",
            "warning",
            "点底部「应用更改」写入配置");
        ShowToast(msg, sev);
    }
}
