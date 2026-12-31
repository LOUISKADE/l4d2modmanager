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
    private (string Journal, IReadOnlyDictionary<string, bool> Original)? _draftUndoSwitches;
    private ReorderedSwitchUndo? _reorderedUndo;
    [ObservableProperty] private string _workspacePersistenceStatusText = string.Empty;
    [ObservableProperty] private bool _hasWorkspaceConcurrencyConflict;
    [ObservableProperty] private bool _hasUnassignedLegacyWorkspace;
    [ObservableProperty] private string _unassignedLegacySummaryText = string.Empty;

    public bool ShowWorkspaceReload => _workspaceAutoSave.HasUnsavedChanges || _workspaceAutoSave.IsCorruptedDiskLock;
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
        NotifyWorkshopListReview();
        OnPropertyChanged(nameof(HasPendingChanges));
        OnPropertyChanged(nameof(PendingSummaryText));
    }

    partial void OnPendingEnableCountChanged(int value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnPendingDisableCountChanged(int value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnWorkspacePersistenceStatusTextChanged(string value) => OnPropertyChanged(nameof(PendingSummaryText));
    partial void OnLastJournalPathChanged(string? value)
    {
        _reorderedUndo = null;
        _draftUndoSwitches = null;
        OnPropertyChanged(nameof(CanUndoLastApply));
    }

    private void RefreshWorkspacePersistenceProperties()
    {
        WorkspacePersistenceStatusText = _workspaceAutoSave.GetShortPersistenceLabel(Loc.IsEnglish);
        HasWorkspaceConcurrencyConflict = _workspaceAutoSave.HasConcurrencyConflict;
        OnPropertyChanged(nameof(ShowWorkspaceReload));
        OnPropertyChanged(nameof(AccountNotice));
        HasUnassignedLegacyWorkspace = _workspaceAutoSave.HasUnassignedLegacyState;
        if (_workspaceAutoSave.HasUnassignedLegacyState && _workspaceAutoSave.UnassignedLegacySnapshot is { } legacy)
        {
            UnassignedLegacySummaryText =
                Loc.Pick($"发现旧版未归属工作区（{legacy.DraftOverrides.Count} 项草稿 / {legacy.IgnoredConflictKeys.Count} 项已忽略冲突）",
                    $"Legacy workspace · {legacy.DraftOverrides.Count} drafts · {legacy.IgnoredConflictKeys.Count} ignored conflicts");
        }
        else
        {
            UnassignedLegacySummaryText = string.Empty;
        }
    }

    private void ShowWorkspaceOutcome(string chinese, string english, string severity = "info",
        string? savedNote = null, string? englishNote = null)
    {
        var (zh, tone) = _workspaceAutoSave.FormatActionOutcome(chinese, severity, savedNote);
        var (en, _) = _workspaceAutoSave.FormatActionOutcome(english, severity, englishNote, english: true);
        ShowLocalizedToast(zh, en, tone);
    }

    private void RecalculatePending() => TryRecalculatePending();

    private bool TryRecalculatePending(WorkspaceStateSnapshot? persisted = null)
    {
        if (!_suppressWorkspaceAutoSave && !AcceptDraftEdit()) return false;
        var summary = ModLibraryDraftEngine.CountChanges(_allMods.Select(m => (m.IsModified, m.DraftEnabled)));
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

        var snapshot = persisted ?? BuildCurrentWorkspaceSnapshot();
        var currentDigest = WorkspaceStateStore.ComputeContentDigest(snapshot);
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
                        ShowLocalizedToast("草稿已变化，请重新预检。", "The draft changed. Check conflicts again.", "warning");
                    }
                }
            }
        }

        if (persisted is null && !_suppressWorkspaceAutoSave && _allMods.Count > 0 && _targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            PersistWorkspaceState(explicitUserAction: true, snapshot);
        }
        return !_accountStale && _indexFault is null;
    }

    private void RevertSingleModDraft(string stableKey)
    {
        var mod = _allMods.FirstOrDefault(m => m.StableKey == stableKey);
        if (mod is null || !mod.IsModified)
        {
            return;
        }

        mod.SetDraftSilent(mod.DiskEnabled);
        RecalculatePending();
    }

    // Loading and confirmed replacement must restore the same sets that the next autosave will capture.
    private void RestoreWorkspaceCollections(WorkspaceStateSnapshot snapshot)
    {
        _ignoredConflictKeys.Clear();
        _ignoredConflictKeys.UnionWith(snapshot.IgnoredConflictKeys);
        _manualCampaignFamilyGroups.Clear();
        _manualCampaignFamilyGroups.UnionWith(snapshot.ManualCampaignFamilyGroups);
        _whitelistedNonVpkKeys.Clear();
        _whitelistedNonVpkKeys.UnionWith(snapshot.WhitelistedNonVpkKeys);

        var pruned = 0;
        foreach (var mod in _allMods)
        {
            // Preserve unknown keys, but drop a stale exemption when the file is no longer an archive.
            if (!mod.IsNonVpkArchive && _whitelistedNonVpkKeys.Remove(mod.StableKey)) pruned++;
            mod.IsPersistedInNonVpkWhitelist = _whitelistedNonVpkKeys.Contains(mod.StableKey);
        }
        if (pruned > 0)
            DiagnosticLogs.Add($"[whitelist] 已自动清理 {pruned} 项不再为非 VPK 容器的过期白名单记录。");
    }

    private bool HasMatchingPersonalChoice(ModItemViewModel mod, bool? proposed = null) =>
        _pendingAccountChoices is { } choices && choices.TryGetValue(mod.StableKey, out var choice)
        && choice == (proposed ?? mod.DraftEnabled) && IsAccountSwitch(mod) && !IsSharedPatch(mod);

    private WorkspaceStateSnapshot BuildCurrentWorkspaceSnapshot() =>
        BuildCurrentWorkspaceSnapshot(keepMatchingChoices: true);

    private WorkspaceStateSnapshot BuildCurrentWorkspaceSnapshot(bool keepMatchingChoices,
        IReadOnlyDictionary<ModItemViewModel, bool>? proposed = null)
    {
        var drafts = new Dictionary<string, bool>(StringComparer.Ordinal);
        // A personal edit may already match another user's shared disk state.
        // Keep it for autosave and restart checks, never as an extra game write.
        foreach (var m in _allMods)
        {
            var enabled = m.DraftEnabled;
            var modified = m.IsModified;
            if (proposed is not null && proposed.TryGetValue(m, out var choice))
            {
                enabled = choice;
                // A profile explicitly registers even an off choice for an unlisted MOD.
                modified = choice != m.DiskEnabled || m.IsUnlisted;
            }
            if (modified || keepMatchingChoices && HasMatchingPersonalChoice(m, enabled))
                drafts[m.StableKey] = enabled;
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

    private WorkspaceSaveResult PersistWorkspaceState(bool explicitUserAction = false,
        WorkspaceStateSnapshot? snapshot = null, bool proposed = false)
    {
        snapshot ??= BuildCurrentWorkspaceSnapshot();
        if (_accountStore is not null && !IsAccountCurrent())
        {
            if (!proposed) _workspaceAutoSave.MarkDirtyPending(snapshot);
            RefreshWorkspacePersistenceProperties();
            MarkAccountStale();
            return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.Failed, ErrorMessage = AccountNotice };
        }
        if (!_targetGuard.HasTrustedSnapshot || _installation is null)
        {
            if (!proposed) _workspaceAutoSave.MarkDirtyPending();
            RefreshWorkspacePersistenceProperties();
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = "当前尚无已加载的游戏目录快照，草稿暂未落盘。",
            };
        }

        var result = _workspaceAutoSave.SaveForInstallation(_installation.InstallRoot, snapshot, explicitUserAction,
            retainOnFailure: !proposed);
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
        if (_accountStore is not null && (!_workspaceAutoSave.HasUnsavedChanges || !SessionStillMatches())) return;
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
        if (IsBusy || _installation is not { } game) return;
        var workspace = _workspaceAutoSave;
        var revision = workspace.DirtySequence;
        if (revision > workspace.LastSavedSequence || workspace.IsCorruptedDiskLock)
        {
            // This is deliberately available after sign-out. Only discard the reviewed
            // in-memory revision, never flush the previous account or authorize a write.
            var digest = _lastObservedDraftDigest;
            var choice = await ShowLocalizedConfirmationAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("重新加载工作区？", "Reload workspace?"),
                Message = Loc.Pick(
                    "将放弃本窗口未保存的草稿、忽略项和其他修改，并读取当前登录账号的工作区。不会覆盖之前的工作区或游戏清单。",
                    "Discard unsaved edits in this window and load the current account’s workspace? Saved workspaces and the game list are left intact."),
                PrimaryButtonText = Loc.Pick("放弃未保存的修改并重新加载", "Discard unsaved edits and reload"),
                CancelButtonText = Loc.Pick("保留修改", "Keep edits"),
                DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Danger, IsDestructive = true
            });
            if (choice != ConfirmResult.Primary || IsBusy || !ReferenceEquals(game, _installation) ||
                !ReferenceEquals(workspace, _workspaceAutoSave) || revision != workspace.DirtySequence ||
                digest != _lastObservedDraftDigest) return;
        }
        await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: true);
    }

    private void ShowOperationError(string chinese, string english, string? original, string severity = "error")
    {
        if (!string.IsNullOrWhiteSpace(original)) DiagnosticLogs.Add($"[operation] {original}");
        ShowLocalizedToast($"{chinese}：{original}", english + " Check the diagnostic log for details.", severity);
    }

    [RelayCommand]
    private async Task ImportLegacyWorkspaceAsync()
    {
        if (!_targetGuard.HasTrustedSnapshot || _installation is null)
        {
            ShowLocalizedToast("请先成功加载当前游戏目录后再导入旧版草稿。", "Load a game folder before importing a legacy draft.", "warning");
            return;
        }

        if (IsBusy) return;
        var result = _workspaceAutoSave.ImportLegacyToCurrent();
        if (result is { Status: WorkspaceSaveStatus.ConcurrencyConflict, MigrationReview: { } review, CurrentOnDisk: { } current })
        {
            var installation = _installation;
            var digest = _lastObservedDraftDigest;
            var confirm = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("确认覆盖导入旧版草稿", "Replace the current draft?"),
                Message = Loc.Pick("当前目录已有独立草稿。导入旧版全局草稿将替换本目录的工作区进度。\n旧版文件的备份后缀为 .v1.legacy.bak。",
                    "This folder already has a draft. Importing the legacy draft will replace the current workspace progress.\nThe legacy backup has the suffix .v1.legacy.bak."),
                DetailText = Loc.Pick(
                    $"将替换版本 {review.TargetRevision}，含 {current.DraftOverrides.Count} 项草稿、{current.IgnoredConflictKeys.Count} 项已忽略冲突、{current.WhitelistedNonVpkKeys.Count} 项白名单、{current.ManualCampaignFamilyGroups.Count} 组手动分组。",
                    $"Replacing revision {review.TargetRevision} with {current.DraftOverrides.Count} draft edits, {current.IgnoredConflictKeys.Count} ignored conflicts, {current.WhitelistedNonVpkKeys.Count} whitelist entries and {current.ManualCampaignFamilyGroups.Count} manual groups."),
                PrimaryButtonText = Loc.Pick("覆盖导入", "Replace and import"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                Tone = Tone.Pending,
                IsDestructive = true,
                DefaultFocus = ConfirmDefaultFocus.Cancel,
            });
            if (confirm != ConfirmResult.Primary)
            {
                return;
            }

            if (IsBusy || !_targetGuard.HasTrustedSnapshot || !ReferenceEquals(installation, _installation) || digest != _lastObservedDraftDigest)
            {
                ShowLocalizedToast("目录或草稿已变化，请重新确认导入。", "The folder or draft changed. Review it before importing again.", "warning");
                return;
            }
            result = _workspaceAutoSave.ImportLegacyToCurrent(review);
            if (result.Status == WorkspaceSaveStatus.ConcurrencyConflict)
            {
                RefreshWorkspacePersistenceProperties();
                ShowLocalizedToast("另一窗口更改了工作区或旧稿。未导入，请刷新并重新确认。",
                    "The workspace or legacy draft changed. Nothing was imported. Reload and review it again.", "warning");
                return;
            }
        }

        RefreshWorkspacePersistenceProperties();
        if (result.Succeeded && result.SavedSnapshot is { } imported)
        {
            var anyDraftChanged = false;
            var whitelistChanged = !_whitelistedNonVpkKeys.SetEquals(imported.WhitelistedNonVpkKeys);
            _suppressWorkspaceAutoSave = true;
            try
            {
                RestoreWorkspaceCollections(imported);

                foreach (var mod in _allMods)
                {
                    var hasOverride = imported.DraftOverrides.TryGetValue(mod.StableKey, out var savedEnabled);
                    var desired = hasOverride ? savedEnabled : mod.DiskEnabled;
                    if (mod.DraftEnabled != desired || mod.IsUnlisted && mod.IsModified != hasOverride)
                    {
                        anyDraftChanged = true;
                    }

                    mod.SetDraftSilent(desired, registerUnlisted: hasOverride);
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

            if (whitelistChanged)
            {
                UpdateStats();
                await RefreshConflictReportWithCurrentWhitelistAsync();
            }
            else if (_previewCoordinator.ActiveReport is not null)
            {
                await RebuildConflictsFromActiveReportAsync(migrateMatchedLegacyKeys: true);
            }

            _modSearchDebouncer.CancelPending();
            ApplyFilter();
            var staleSuffix = _previewCoordinator.IsDraftPreviewStale ? "；草稿已变化，请重新预检冲突" : string.Empty;
            ShowLocalizedToast(
                $"已将旧版工作区进度导入当前目录（{imported.DraftOverrides.Count} 项草稿 / {imported.IgnoredConflictKeys.Count} 项已忽略冲突{staleSuffix}）。",
                $"Imported {imported.DraftOverrides.Count} draft changes and {imported.IgnoredConflictKeys.Count} ignored conflicts." +
                    (_previewCoordinator.IsDraftPreviewStale ? " Check conflicts again." : ""),
                _previewCoordinator.IsDraftPreviewStale ? "warning" : "success");
            return;
        }

        ShowOperationError("导入旧版工作区失败", "Could not import the legacy workspace.", result.ErrorMessage, "error");
    }

    [RelayCommand]
    private void DismissLegacyWorkspace()
    {
        if (!CanChangeWorkspace()) return;
        var result = _workspaceAutoSave.DismissLegacyState();
        RefreshWorkspacePersistenceProperties();
        if (result.Succeeded)
            ShowLocalizedToast("已忽略旧版未归属工作区提示（原文件已保留为 .v1.legacy.bak 备份）。",
                "Dismissed the legacy draft notice. The .v1.legacy.bak backup was kept.");
        else
            ShowOperationError("清理旧版提示失败", "Could not dismiss the legacy draft notice.", result.ErrorMessage);
    }

    [RelayCommand]
    private void DiscardDraft()
    {
        if (!CanChangeWorkspace()) return;
        _pendingAccountChoices = null;
        foreach (var m in _allMods) m.SetDraftSilent(m.DiskEnabled);
        DraftDiscarded?.Invoke();
        RecalculatePending();
        if (_targetGuard.HasTrustedSnapshot && _installation is not null)
        {
            ShowWorkspaceOutcome("已放弃所有未应用的草稿更改", "Discarded all pending changes");
            return;
        }

        ShowLocalizedToast("已放弃所有未应用的草稿更改。", "Discarded all pending changes.", "info");
    }

    [RelayCommand]
    private void CancelDraftConflictPreview()
    {
        if (!IsDraftPreviewRunning) return;
        _previewCoordinator.CancelActivePreview();
        ShowLocalizedToast("已取消草稿冲突预检。", "Draft conflict check canceled.", "info");
    }

    [RelayCommand]
    private async Task PreviewDraftConflictsAsync()
    {
        var guard = _targetGuard.ValidateReadOnlyView("按当前草稿预检冲突");
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前尚无可信目录快照，无法执行草稿预检。", "Refresh the library before checking the draft.", "warning");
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
                var report = applied.Report;
                var summary = $"Draft preview · {report.AnalyzedMods} checked · {report.DifferingCount} conflicts.";
                if (report.SkippedMods > 0)
                    summary += $" {report.SkippedMods} skipped. Other conflicts may remain.";
                ShowLocalizedToast(runResult.ToastMessage, summary, runResult.ToastSeverity);
                _lastToastWasFreshDraftPreviewSuccess = string.Equals(runResult.ToastSeverity, "success", StringComparison.Ordinal);
            }
        }
        else if (runResult.Outcome == DraftPreviewOutcome.Failed && !string.IsNullOrWhiteSpace(runResult.ToastMessage))
        {
            DiagnosticLogs.Add($"[draft-preview] {runResult.ToastMessage}");
            ShowLocalizedToast(runResult.ToastMessage, "Could not check draft conflicts. Review the diagnostic log.", "error");
        }
    }

    [RelayCommand]
    private Task ApplyDraftAsync() => TryApplyDraftAsync();

    private async Task<bool> TryApplyDraftAsync(bool forLaunch = false)
    {
        if (!HasPendingChanges || IsBusy) return false;
        if (IsGameRunning || IsLaunchPending || HasAddonListProblem)
        {
            ShowToast(ApplyDraftToolTip, "warning");
            return false;
        }
        var notices = _allMods.Where(m => m.IsModified && m.IsTextOnly && m.DraftEnabled)
            .Select(m => m.AddonListKey).ToArray();
        if (notices.Length > 0)
        {
            var reviewedGame = _installation;
            var draft = _lastObservedDraftDigest;
            var args = forLaunch ? BuildGameLaunchArguments() : null;
            var decision = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("清单中包含纯文本文件", "Text files in the selection"),
                Message = Loc.Pick($"准备启用的 {notices.Length} 个文件只有说明文字。写成启用后，游戏仍无法将它们作为 VPK 加载。可取消并保留草稿，核对来源说明，或仅为保留清单设置而继续。",
                    $"{notices.Length} files contain only text. Marking them enabled will not make them loadable as VPKs. Cancel to keep the draft and check the source, or continue to record the switches."),
                DetailText = string.Join("\n", notices),
                PrimaryButtonText = Loc.Pick("仍按草稿登记", "Record the switches"),
                CancelButtonText = Loc.Pick("取消并保留草稿", "Cancel and keep draft"),
                DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
            });
            if (decision != ConfirmResult.Primary || IsBusy || IsGameRunning || IsLaunchPending ||
                !ReferenceEquals(reviewedGame, _installation) || draft != _lastObservedDraftDigest ||
                (forLaunch && args != BuildGameLaunchArguments())) return false;
        }

        var guard = _targetGuard.ValidateGameMutation("应用更改", requireBaselineMatch: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许写入配置。", "The current folder cannot be updated. Check its permissions and refresh.", "warning");
            return false;
        }

        var installation = guard.Installation;
        var baseline = _baselineDocument;
        var reviewedAccount = _accountStore?.DirectoryPath;
        var reviewedSettings = _accountState;
        var lease = BeginBusy("apply-draft", Loc.Pick("正在执行三方合并与原子写入（含快照备份）…", "Checking changes, backing up and saving the configuration…"));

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
                ShowLocalizedToast("没有可以写入的 MOD 条目，请刷新后重试。", "No mod entries to write. Refresh and retry.", "warning");
                return false;
            }
            // These choices were not shown as changes. Never submit them implicitly
            // or clear them on the strength of an unrelated edit after a disk change.
            var matchingChoices = _allMods.Where(m => !m.IsModified && HasMatchingPersonalChoice(m))
                .Select(m => (Key: m.AddonListKey!, Enabled: m.DraftEnabled)).ToArray();
            var (merge, result, expectedText) = await Task.Run(() =>
            {
                var current = new AddonListReader().Read(installation.AddonListPath);
                // A filename change can alter the interpretation of the exact same bytes.
                // Allow three-way merging only for genuine external edits outside launch.
                if (baseline is null || current.Problem is not null ||
                    (current.Sha256 == baseline.Sha256 ? !current.HasSameSemantics(baseline) : forLaunch))
                    throw new InvalidOperationException(Loc.Pick("清单已变化或无法读取，请刷新后重新核对。",
                        "The list changed or could not be read. Refresh and review it."));
                if (matchingChoices.Any(choice => current.Find(choice.Key)?.Enabled != choice.Enabled))
                    throw new InvalidOperationException(Loc.Pick("清单中的个人启停已在外部更改或移除。已保留草稿，请刷新后重新核对。",
                        "A personal switch was changed or removed externally. Your draft was kept. Refresh and review it."));
                var mergePlan = new AddonListMerger().Compute(baseline, current, desired);
                var edit = new AddonListEditor().Compute(current, mergePlan.Effective);
                var applier = new AddonListApplier(_workDirectory) { CanCommit = IsAccountCurrent };
                // Apply also has a no-write success path that skips the physical commit check.
                if (applier.CanCommit() == false)
                    throw new InvalidOperationException(Loc.Pick("Steam 账号已变化，请刷新并核对当前账号。",
                        "The Steam account changed. Refresh and review the current account."));
                var applyRes = applier.Apply(installation, edit, requireGameStopped: true);
                return (mergePlan, applyRes, edit.Text);
            });

            if (result.Success)
            {
                var written = !string.IsNullOrEmpty(result.JournalPath);
                if (written)
                {
                    _targetGuard.RecordLastJournal(installation);
                    LastJournalPath = result.JournalPath;
                    _draftUndoSwitches = (result.JournalPath!, merge.Decisions
                        .Where(d => d.Outcome == MergeOutcome.ApplyTarget && d.Current.HasValue)
                        .ToDictionary(d => d.Key, d => d.Current!.Value, StringComparer.OrdinalIgnoreCase));
                    Activity.Record(ActivityKind.Apply, Loc.Pick($"应用启停配置（{merge.ChangeCount} 项变更）", $"Applied {merge.ChangeCount} mod changes"));
                }

                // 只移除本次已落盘或本来就匹配的草稿。撤销时不能让旧草稿重新套回。
                var resolved = merge.Decisions
                    .Where(x => x.Outcome is MergeOutcome.ApplyTarget or MergeOutcome.AlreadyMatches)
                    .Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var workspace = BuildCurrentWorkspaceSnapshot(keepMatchingChoices: false);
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
                var refreshed = await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true,
                    acknowledgedListDigest: result.AfterSha256,
                    acknowledgedSwitches: desired.Where(d => resolved.Contains(d.Key))
                        .ToDictionary(d => d.Key, d => d.Value, StringComparer.OrdinalIgnoreCase));
                // A failed or switched refresh can clear the visible draft. Only a
                // refreshed copy of the reviewed result can authorize auto-launch.
                if (!refreshed || !HasTrustedSnapshot || _baselineDocument is not { Problem: null } ||
                    _baselineDocument.Text != expectedText ||
                    reviewedAccount != _accountStore?.DirectoryPath || !IsAccountCurrent() ||
                    !OperationTargetGuard.PathsEqual(_installation?.InstallRoot, installation.InstallRoot) ||
                    _baselineDocument.Sha256 != result.AfterSha256)
                {
                    if (reviewedSettings is not null && reviewedAccount == _accountStore?.DirectoryPath) MarkAccountStale();
                    ShowLocalizedToast("磁盘操作已完成，刷新后未能核对同一份清单。请重新扫描并核对，未自动启动游戏。",
                        "Disk operation completed, but the refreshed list could not be verified. Rescan and check it. No automatic launch.", "warning");
                    return false;
                }
                // Another writer may have completed every requested switch before apply.
                // The verified result is still the player's choice, but creates no undo entry.
                if (saved.Succeeded && remaining.Count == 0 &&
                    (written || merge.Decisions.All(d => d.Outcome == MergeOutcome.AlreadyMatches)) &&
                    !RememberAppliedSwitches(reviewedSettings)) return false;
                if (written && saved.Succeeded && remaining.Count == 0 &&
                    _draftUndoSwitches is { } undo && undo.Journal == result.JournalPath &&
                    undo.Original.Count == merge.ChangeCount)
                    _reorderedUndo = ReorderedSwitchUndo.Capture(_baselineDocument, _allMods.Select(m => m.Mod).ToArray(), undo.Original);
                if (!saved.Succeeded)
                    ShowOperationError("已核对游戏配置，但更新工作区失败", "Checked game settings but could not save the workspace.", saved.ErrorMessage, "warning");
                else if (remaining.Count > 0)
                    ShowLocalizedToast($"本次写入 {merge.ChangeCount} 项，保留 {remaining.Count} 项未解决草稿，请检查外部变更。", $"Applied {merge.ChangeCount} changes. Review external changes for {remaining.Count} remaining drafts.", "warning");
                else if (written)
                    ShowLocalizedToast($"已应用 {merge.ChangeCount} 项更改，可撤销本次写入。", $"Applied {merge.ChangeCount} changes. Undo is available.", "success");
                else
                    ShowLocalizedToast("磁盘已与草稿一致，无需写入。", "The saved configuration already matches the draft.", "info");
                return saved.Succeeded && remaining.Count == 0 && !HasPendingChanges;
            }

            ShowOperationError("写入未执行", "Could not apply the changes.", result.Error, "error");
        }
        catch (Exception ex)
        {
            ShowOperationError("写入异常", "Could not apply the changes.", ex.Message, "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
        return false;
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
            ShowLocalizedToast(guard.Reason ?? "当前目录与上次写入快照不匹配，已阻止回滚。", "The previous snapshot cannot be restored in this game folder.", "warning");
            return;
        }

        var installation = guard.Installation;
        var journal = LastJournalPath!;
        var original = _draftUndoSwitches is { } changes && changes.Journal == journal ? changes.Original : null;
        var lease = BeginBusy("revert-apply", Loc.Pick("正在按快照逐字节回滚 addonlist.txt…", "Restoring addonlist.txt from the previous snapshot…"));

        try
        {
            var result = await Task.Run(() => new AddonListApplier(_workDirectory) { CanCommit = IsAccountCurrent }
                .Revert(journal, expectedTargetPath: installation.AddonListPath));

            if (result.Success)
            {
                _targetGuard.ClearLastJournal();
                _draftUndoSwitches = null;
                LastJournalPath = null;
                IsApplyReceiptVisible = false;
                LastAppliedUtc = null;
                ActiveProfileId = null;
                OnPropertyChanged(nameof(CanUndoLastApply));
                Activity.Record(ActivityKind.Revert, Loc.Pick("撤销上次配置写入", "Restored the previous configuration"));
                ShowLocalizedToast("已逐字节回滚至上次写入前的 addonlist.txt 快照。", "Restored the previous addonlist.txt snapshot byte for byte.", "success");
                EndBusy(ref lease);
                var reviewedAccount = _accountStore?.DirectoryPath;
                var reviewedSettings = _accountState;
                if (await LoadAndIndexInternalAsync(installation.InstallRoot, skipPreFlush: true, acknowledgedListDigest: result.AfterSha256,
                    acknowledgedSwitches: original) && reviewedAccount == _accountStore?.DirectoryPath &&
                    _baselineDocument?.Sha256 == result.AfterSha256)
                    RememberAppliedSwitches(reviewedSettings);
                return;
            }

            if (result.ChangedSinceVerifiedApply && _reorderedUndo is { } proof && original is not null)
            {
                EndBusy(ref lease);
                if (await OfferReorderedDraftAsync(installation, journal, proof, result.SameContentRewritten)) return;
            }
            ShowOperationError("回滚失败", "Could not restore the previous configuration.", result.Error, "error");
        }
        catch (Exception ex)
        {
            ShowOperationError("回滚异常", "Could not restore the previous configuration.", ex.Message, "error");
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

    private async Task<bool> OfferReorderedDraftAsync(GameInstallation game, string journal, ReorderedSwitchUndo proof, bool sameContent)
    {
        bool Ready() => !IsBusy && !IsGameRunning && !IsLaunchPending && !HasPendingChanges &&
            !HasPendingProfile && !IsReadOnlyMode && CanUndoLastApply && LastJournalPath == journal &&
            ReferenceEquals(_reorderedUndo, proof) && OperationTargetGuard.PathsEqual(game.InstallRoot, _installation?.InstallRoot);
        Task<AddonEditResult?> PreviewAsync() => Task.Run(() => proof.Preview(game, new AddonListReader().Read(game.AddonListPath), sameContent));
        if (!Ready() || await PreviewAsync() is not { } preview || !Ready()) return false;
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = sameContent ? Loc.Pick("把原来的开关状态放入草稿？", "Stage the previous switches?")
                : Loc.Pick("保留新顺序，撤回开关更改？", "Keep the new order and reverse the switches?"),
            Message = sameContent
                ? Loc.Pick("清单内容相同，但文件或修改时间已变化。已保留当前文件。核对并应用草稿后才会写入。",
                    "The list contents are identical, but the file or its modification time changed. Nothing will be written until you review and apply the draft.")
                : Loc.Pick($"清单只发生了重排，已保留当前文件。可以把上次改动的 {preview.Changes.Count} 项开关放入草稿，核对并应用后才会写入。",
                $"Only the list order changed. Stage the previous settings for {preview.Changes.Count} items, keeping the new order. The file stays unchanged until you apply the draft."),
            DetailText = string.Join("\n", preview.Changes.Select(c =>
                $"{(c.To ? Loc.Pick("启用", "Enable") : Loc.Pick("停用", "Disable"))}   {c.Key}")),
            PrimaryButtonText = Loc.Pick("放入草稿", "Stage changes"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
        });
        if (choice != ConfirmResult.Primary) return true;
        if (!Ready() || await PreviewAsync() is not { } confirmed || confirmed.BaselineSha256 != preview.BaselineSha256 ||
            confirmed.NewSha256 != preview.NewSha256 || !Ready() ||
            !await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false) || !Ready() ||
            _baselineDocument?.Sha256 != preview.BaselineSha256) return false;

        var inverse = confirmed.Changes.ToDictionary(c => AddonListDocument.Normalize(c.Key), c => c.To, StringComparer.Ordinal);
        var targets = _allMods.Where(m => m.AddonListKey is { } key && inverse.ContainsKey(AddonListDocument.Normalize(key))).ToArray();
        if (targets.Length != inverse.Count || targets.Any(m => m.Mod.IsBroken || m.IsSafehousePlugin ||
            m.DiskEnabled == inverse[AddonListDocument.Normalize(m.AddonListKey!)])) return false;
        foreach (var mod in targets)
            mod.SetDraftSilent(inverse[AddonListDocument.Normalize(mod.AddonListKey!)]);
        IsApplyReceiptVisible = false;
        RecalculatePending();
        ShowWorkspaceOutcome("已把上次的开关设置放入草稿，保留现在的顺序", "Previous switches staged in the current order",
            "info", "核对后再应用", "Review before applying.");
        return true;
    }
}
