using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>草稿成功写入 addonlist.txt 后触发（供 Profiles partial 提交 ActiveProfileId，§6.10）。</summary>
    public event Action? DraftApplied;

    /// <summary>草稿被用户放弃时触发（供 Profiles partial 清空 PendingProfile，§6.10）。</summary>
    public event Action? DraftDiscarded;

    // ==================== DRAFT & APPLY / UNDO ====================
    [ObservableProperty] private int _pendingChangeCount;
    [ObservableProperty] private int _pendingEnableCount;
    [ObservableProperty] private int _pendingDisableCount;
    [ObservableProperty] private string? _lastJournalPath;
    [ObservableProperty] private string _workspacePersistenceStatusText = string.Empty;
    [ObservableProperty] private bool _hasWorkspaceConcurrencyConflict;
    [ObservableProperty] private bool _hasUnassignedLegacyWorkspace;
    [ObservableProperty] private string _unassignedLegacySummaryText = string.Empty;

    public bool HasPendingChanges => PendingChangeCount > 0;
    public bool CanUndoLastApply =>
        !string.IsNullOrWhiteSpace(LastJournalPath)
        && File.Exists(LastJournalPath)
        && _targetGuard.HasTrustedSnapshot
        && _installation is not null
        && OperationTargetGuard.PathsEqual(_targetGuard.LastJournalInstallRoot, _installation.InstallRoot);

    public string PendingSummaryText =>
        (HasPendingProfile ? $"{PendingProfileBannerText}  ·  " : string.Empty) +
        Loc.Pick(
            $"待应用更改：{PendingChangeCount} 项（启用 +{PendingEnableCount} / 停用 -{PendingDisableCount}）",
            $"Pending changes: {PendingChangeCount} (Enable +{PendingEnableCount} / Disable -{PendingDisableCount})") +
        (string.IsNullOrWhiteSpace(WorkspacePersistenceStatusText) ? string.Empty : $"  ·  {WorkspacePersistenceStatusText}") +
        (IsGameRunning ? Loc.Pick("  ·  游戏运行中，退出后可应用", "  ·  Game running, exit to apply") : string.Empty);

    partial void OnPendingChangeCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPendingChanges));
        OnPropertyChanged(nameof(PendingSummaryText));
    }

    partial void OnPendingEnableCountChanged(int value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnPendingDisableCountChanged(int value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnWorkspacePersistenceStatusTextChanged(string value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnLastJournalPathChanged(string? value) => OnPropertyChanged(nameof(CanUndoLastApply));

    private void RefreshWorkspacePersistenceProperties()
    {
        WorkspacePersistenceStatusText = _workspaceAutoSave.GetShortPersistenceLabel();
        HasWorkspaceConcurrencyConflict = _workspaceAutoSave.HasConcurrencyConflict;
        HasUnassignedLegacyWorkspace = _workspaceAutoSave.HasUnassignedLegacyState;
        if (_workspaceAutoSave.HasUnassignedLegacyState && _workspaceAutoSave.UnassignedLegacySnapshot is { } legacy)
        {
            UnassignedLegacySummaryText =
                $"发现旧版未归属工作区（{legacy.DraftOverrides.Count} 项草稿 / {legacy.IgnoredConflictKeys.Count} 项已忽略冲突）";
        }
        else
        {
            UnassignedLegacySummaryText = string.Empty;
        }
    }

    private void RecalculatePending()
    {
        var summary = ModLibraryDraftEngine.ComputePending(_allMods.Select(m => (m.DiskEnabled, m.DraftEnabled)));
        PendingEnableCount = summary.PendingEnableCount;
        PendingDisableCount = summary.PendingDisableCount;
        PendingChangeCount = summary.PendingChangeCount;
        EnabledModCount = summary.EnabledCount;
        OnPropertyChanged(nameof(HasBrokenOrPlaceholderMods));

        UpdatePendingProfileDivergence();
        PendingChanges.Refresh(_allMods, RevertSingleModDraft, HasPendingProfile ? PendingProfileBannerText : null);

        if (!_suppressWorkspaceAutoSave && (OnlyModified || ModLibraryDraftEngine.ShouldRefilterOnDraftChange(StatusFilter)))
        {
            _modSearchDebouncer.CancelPending();
            ApplyFilter();
        }

        // 同步更新冲突对比卡片与混搭矩阵上的启用/待停用状态
        var modState = _allMods.ToDictionary(m => m.StableKey, m => m.DraftEnabled, StringComparer.Ordinal);
        foreach (var conflict in _allConflicts)
        {
            foreach (var p in conflict.Providers)
            {
                if (modState.TryGetValue(p.StableKey, out var enabled))
                {
                    p.IsCurrentlyEnabled = enabled;
                }
            }
        }

        if (_allConflicts.Count > 0)
        {
            RebuildConflictSubjects(allowReorder: false);
        }

        var currentDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
        var draftChanged = !string.Equals(currentDigest, _lastObservedDraftDigest, StringComparison.Ordinal);
        if (draftChanged)
        {
            _lastObservedDraftDigest = currentDigest;
            if (!_suppressWorkspaceAutoSave)
            {
                var previewBecameStale = _previewCoordinator.NotifyEffectiveDraftChanged();
                if (previewBecameStale)
                {
                    RefreshConflictBannerPresentation();
                    if (_lastToastWasFreshDraftPreviewSuccess)
                    {
                        ShowToast("草稿已变化，请重新预检。", "warning");
                    }
                }
            }
        }

        if (!_suppressWorkspaceAutoSave && _allMods.Count > 0 && _targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            PersistWorkspaceState(explicitUserAction: true);
        }
    }

    private void RevertSingleModDraft(string stableKey)
    {
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null || !mod.IsModified)
        {
            return;
        }

        mod.DraftEnabled = mod.DiskEnabled;
    }

    private WorkspaceStateSnapshot BuildCurrentWorkspaceSnapshot()
    {
        var drafts = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var m in _allMods)
        {
            if (m.IsModified)
            {
                drafts[m.StableKey] = m.DraftEnabled;
            }
        }

        return new WorkspaceStateSnapshot
        {
            SchemaVersion = WorkspaceStateStore.CurrentSchemaVersion,
            InstallRoot = _installation is null ? null : GameInstallation.NormalizeInstallRoot(_installation.InstallRoot),
            DraftOverrides = drafts,
            IgnoredConflictKeys = _ignoredConflictKeys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            WhitelistedNonVpkKeys = _whitelistedNonVpkKeys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            ManualCampaignFamilyGroups = _manualCampaignFamilyGroups.OrderBy(k => k, StringComparer.Ordinal).ToList(),
        };
    }

    private WorkspaceSaveResult PersistWorkspaceState(bool explicitUserAction = false)
    {
        if (!_targetGuard.HasTrustedSnapshot || _installation is null)
        {
            _workspaceAutoSave.MarkDirtyPending();
            RefreshWorkspacePersistenceProperties();
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = "当前尚无已加载的游戏目录快照，草稿暂未落盘。",
            };
        }

        var snapshot = BuildCurrentWorkspaceSnapshot();
        var result = _workspaceAutoSave.SaveForInstallation(_installation.InstallRoot, snapshot, explicitUserAction);
        RefreshWorkspacePersistenceProperties();

        if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            var entry = $"[workspace] 保存未完成（{result.Status}）：{result.ErrorMessage}";
            if (DiagnosticLogs.Count == 0 || !string.Equals(DiagnosticLogs[^1], entry, StringComparison.Ordinal))
            {
                DiagnosticLogs.Add(entry);
            }
        }

        return result;
    }

    private void FlushWorkspaceBeforeTransition()
    {
        if (!_targetGuard.HasTrustedSnapshot || _installation is null)
        {
            return;
        }

        _workspaceAutoSave.FlushPendingBeforeTransition(BuildCurrentWorkspaceSnapshot, explicitUserAction: true);
        RefreshWorkspacePersistenceProperties();
    }

    /// <summary>仅在窗口真正退出（OnClosing 非取消路径）时调用，最小化到托盘绝不触发本方法。</summary>
    public void FlushWorkspaceBeforeExit()
    {
        FlushWorkspaceBeforeTransition();
    }

    [RelayCommand]
    private async Task ReloadWorkspaceFromDiskAsync()
    {
        if (_installation is null) return;
        await LoadAndIndexInternalAsync(_installation.InstallRoot, skipPreFlush: true);
    }

    [RelayCommand]
    private async Task ImportLegacyWorkspaceAsync()
    {
        if (!_targetGuard.HasTrustedSnapshot || _installation is null)
        {
            ShowToast("请先成功加载当前游戏目录后再导入旧版草稿。", "warning");
            return;
        }

        var result = _workspaceAutoSave.ImportLegacyToCurrent(overwriteExisting: false);
        if (result.Status == WorkspaceSaveStatus.ConcurrencyConflict)
        {
            var confirm = await _dialogService.ConfirmAsync(new ConfirmRequest
            {
                Title = "确认覆盖导入旧版草稿",
                Message = "当前游戏目录已经存在独立的工作区草稿。\n\n是否用旧版全局工作区草稿覆盖当前目录的工作区进度？（旧版文件已永久备份为 .v1.legacy.bak）",
                PrimaryButtonText = "覆盖导入",
                CancelButtonText = "取消",
                Tone = Tone.Pending,
                IsDestructive = false,
                DefaultFocus = ConfirmDefaultFocus.Primary,
            });
            if (confirm != ConfirmResult.Primary)
            {
                return;
            }

            result = _workspaceAutoSave.ImportLegacyToCurrent(overwriteExisting: true);
        }

        RefreshWorkspacePersistenceProperties();
        if (result.Succeeded && result.SavedSnapshot is { } imported)
        {
            var anyDraftChanged = false;
            _suppressWorkspaceAutoSave = true;
            try
            {
                _ignoredConflictKeys.Clear();
                foreach (var key in imported.IgnoredConflictKeys)
                {
                    _ignoredConflictKeys.Add(key);
                }

                foreach (var mod in _allMods)
                {
                    var desired = imported.DraftOverrides.TryGetValue(mod.StableKey, out var savedEnabled)
                        ? savedEnabled
                        : mod.DiskEnabled;
                    if (mod.DraftEnabled != desired)
                    {
                        anyDraftChanged = true;
                    }

                    mod.SetDraftSilent(desired);
                }

                RecalculatePending();
            }
            finally
            {
                _suppressWorkspaceAutoSave = false;
            }

            _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
            if (anyDraftChanged)
            {
                _previewCoordinator.NotifyEffectiveDraftChanged();
                RefreshConflictBannerPresentation();
            }

            if (_previewCoordinator.ActiveReport is not null)
            {
                await RebuildConflictsFromActiveReportAsync(migrateMatchedLegacyKeys: true);
            }

            _modSearchDebouncer.CancelPending();
            ApplyFilter();
            var staleSuffix = _previewCoordinator.IsDraftPreviewStale ? "；草稿已变化，请重新预检冲突" : string.Empty;
            ShowToast(
                $"已将旧版工作区进度导入当前目录（{imported.DraftOverrides.Count} 项草稿 / {imported.IgnoredConflictKeys.Count} 项已忽略冲突{staleSuffix}）。",
                _previewCoordinator.IsDraftPreviewStale ? "warning" : "success");
            return;
        }

        ShowToast($"导入旧版工作区失败：{result.ErrorMessage}", "error");
    }

    [RelayCommand]
    private void DismissLegacyWorkspace()
    {
        var result = _workspaceAutoSave.DismissLegacyState();
        RefreshWorkspacePersistenceProperties();
        ShowToast(
            result.Succeeded
                ? "已忽略旧版未归属工作区提示（原文件已保留为 .v1.legacy.bak 备份）。"
                : $"清理旧版提示失败：{result.ErrorMessage}",
            result.Succeeded ? "info" : "error");
    }

    [RelayCommand]
    private void DiscardDraft()
    {
        foreach (var m in _allMods) m.SetDraftSilent(m.DiskEnabled);
        DraftDiscarded?.Invoke();
        RecalculatePending();
        if (_targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            var (msg, sev) = _workspaceAutoSave.FormatActionOutcome("已放弃所有未应用的草稿更改", "info");
            ShowToast(msg, sev);
            return;
        }

        ShowToast("已放弃所有未应用的草稿更改。", "info");
    }

    [RelayCommand]
    private void CancelDraftConflictPreview()
    {
        if (!IsDraftPreviewRunning) return;
        _previewCoordinator.CancelActivePreview();
        ShowToast("已取消草稿冲突预检。", "info");
    }

    [RelayCommand]
    private async Task PreviewDraftConflictsAsync()
    {
        var guard = _targetGuard.ValidateReadOnlyView("按当前草稿预检冲突");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前尚无可信目录快照，无法执行草稿预检。", "warning");
            return;
        }

        // 允许新的草稿预检取消并取代在途旧预检及白名单磁盘刷新，但绝不与其他扫描/写入操作并行。
        if (_busyCoordinator.HasOtherActiveCategory(DraftConflictPreviewCoordinator.PreviewBusyCategory))
        {
            return;
        }

        CancelActiveWhitelistRefresh();

        var installation = guard.Installation;
        var overrides = _allMods.ToDictionary(m => m.StableKey, m => m.DraftEnabled, StringComparer.Ordinal);
        var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
        var patchModDraftEnabled = _allMods.FirstOrDefault(m =>
            string.Equals(m.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase))?.DraftEnabled == true;

        IConflictAnalyzer analyzerToUse = _usesDefaultConflictAnalyzer && _whitelistedNonVpkKeys.Count > 0
            ? new WhitelistedConflictAnalyzerAdapter(new HashSet<string>(_whitelistedNonVpkKeys, StringComparer.Ordinal))
            : _conflictAnalyzer;

        var runResult = await _previewCoordinator.RunPreviewAsync(
            installation,
            overrides,
            titles,
            patchModDraftEnabled,
            analyzerToUse,
            _busyCoordinator);

        if (runResult.Outcome == DraftPreviewOutcome.Applied && runResult.AppliedState is { } applied)
        {
            foreach (var m in _allMods)
            {
                m.UpdateConflicts(applied.PathsByMod.TryGetValue(m.StableKey, out var list) ? list : Array.Empty<string>());
            }

            if (OnlyConflicts)
            {
                _modSearchDebouncer.CancelPending();
                ApplyFilter();
            }

            await RebuildConflictsFromActiveReportAsync();
            ActiveSection = "Conflicts";

            if (!string.IsNullOrWhiteSpace(runResult.ToastMessage))
            {
                ShowToast(runResult.ToastMessage, runResult.ToastSeverity);
                _lastToastWasFreshDraftPreviewSuccess = string.Equals(runResult.ToastSeverity, "success", StringComparison.Ordinal);
            }
        }
        else if (runResult.Outcome == DraftPreviewOutcome.Failed && !string.IsNullOrWhiteSpace(runResult.ToastMessage))
        {
            ShowToast(runResult.ToastMessage, "error");
        }
    }

    [RelayCommand]
    private async Task ApplyDraftAsync()
    {
        if (!HasPendingChanges || IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation("应用更改", requireBaselineMatch: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录状态不允许写入配置。", "warning");
            return;
        }

        var installation = guard.Installation;
        var baseline = _baselineDocument;
        var lease = BeginBusy("apply-draft", "正在执行三方合并与原子写入（含快照备份）…");

        try
        {
            var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in _allMods.Where(m => m.IsModified))
            {
                var key = m.AddonListKey;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    desired[key] = m.DraftEnabled;
                }
            }

            if (desired.Count == 0)
            {
                ShowToast("没有可以写入的 MOD 条目，请刷新后重试。", "warning");
                return;
            }
            var (merge, result) = await Task.Run(() =>
            {
                var current = new AddonListReader().Read(installation.AddonListPath);
                var mergePlan = new AddonListMerger().Compute(baseline, current, desired);
                var edit = new AddonListEditor().Compute(current, mergePlan.Effective);
                var applier = new AddonListApplier(_workDirectory);
                var applyRes = applier.Apply(installation, edit, requireGameStopped: true);
                return (mergePlan, applyRes);
            });

            if (result.Success)
            {
                var written = !string.IsNullOrEmpty(result.JournalPath);
                if (written)
                {
                    _targetGuard.RecordLastJournal(installation);
                    LastJournalPath = result.JournalPath;
                    Activity.Record(ActivityKind.Apply, $"应用启停配置（{merge.ChangeCount} 项变更）");
                }

                // 只移除本次已落盘或本来就匹配的草稿。撤销时不能让旧草稿重新套回。
                var resolved = merge.Decisions
                    .Where(x => x.Outcome is MergeOutcome.ApplyTarget or MergeOutcome.AlreadyMatches)
                    .Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var workspace = BuildCurrentWorkspaceSnapshot();
                var remaining = workspace.DraftOverrides.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
                foreach (var mod in _allMods)
                {
                    if (mod.AddonListKey is { } key && resolved.Contains(key) &&
                        desired.TryGetValue(key, out var submitted) && mod.DraftEnabled == submitted)
                        remaining.Remove(mod.StableKey);
                }

                var saved = _workspaceAutoSave.SaveForInstallation(installation.InstallRoot,
                    workspace with { DraftOverrides = remaining }, explicitUserAction: true);
                if (remaining.Count == 0)
                {
                    if (written) DraftApplied?.Invoke();
                    else DraftDiscarded?.Invoke();
                }
                EndBusy(ref lease);
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
                if (!saved.Succeeded)
                    ShowToast($"已核对游戏配置，但更新工作区失败：{saved.ErrorMessage}", "warning");
                else if (remaining.Count > 0)
                    ShowToast($"本次写入 {merge.ChangeCount} 项，保留 {remaining.Count} 项未解决草稿，请检查外部变更。", "warning");
                else if (written)
                    ShowToast($"已应用 {merge.ChangeCount} 项更改，可撤销本次写入。", "success");
                else
                    ShowToast("磁盘已与草稿一致，无需写入。", "info");
                return;
            }

            ShowToast($"写入未执行：{result.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"写入异常：{ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private async Task RevertLastApplyAsync()
    {
        if (!CanUndoLastApply || IsBusy) return;

        var guard = _targetGuard.ValidateGameMutation(
            "撤销上次写入",
            scopedArtifactInstallRoot: _targetGuard.LastJournalInstallRoot,
            scopedArtifactLabel: "上次写入快照",
            requireScopedArtifactPresent: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowToast(guard.Reason ?? "当前目录与上次写入快照不匹配，已阻止回滚。", "warning");
            return;
        }

        var installation = guard.Installation;
        var journal = LastJournalPath!;
        var lease = BeginBusy("revert-apply", "正在按快照逐字节回滚 addonlist.txt…");

        try
        {
            var result = await Task.Run(() => new AddonListApplier(_workDirectory).Revert(journal, expectedTargetPath: installation.AddonListPath));

            if (result.Success)
            {
                _targetGuard.ClearLastJournal();
                LastJournalPath = null;
                IsApplyReceiptVisible = false;
                LastAppliedUtc = null;
                ActiveProfileId = null;
                OnPropertyChanged(nameof(CanUndoLastApply));
                Activity.Record(ActivityKind.Revert, "撤销上次配置写入");
                ShowToast("已逐字节回滚至上次写入前的 addonlist.txt 快照。", "success");
                EndBusy(ref lease);
                await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true);
                return;
            }

            ShowToast($"回滚失败：{result.Error}", "error");
        }
        catch (Exception ex)
        {
            ShowToast($"回滚异常：{ex.GetType().Name}: {ex.Message}", "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    private sealed class WhitelistedConflictAnalyzerAdapter : IConflictAnalyzer
    {
        private readonly IReadOnlySet<string> _whitelist;
        private readonly ConflictAnalyzer _inner = new();

        public WhitelistedConflictAnalyzerAdapter(IReadOnlySet<string> whitelist)
        {
            _whitelist = whitelist;
        }

        public ConflictReport Analyze(
            GameInstallation installation,
            IReadOnlyDictionary<string, bool>? enabledOverrides = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            CancellationToken cancellationToken = default) =>
            _inner.Analyze(
                installation,
                enabledOverrides,
                titleByKey,
                preDiscovered: null,
                preReadAddonList: null,
                cancellationToken: cancellationToken,
                whitelistedNonVpkKeys: _whitelist);
    }
}
