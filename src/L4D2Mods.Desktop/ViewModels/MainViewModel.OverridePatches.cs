using System.Diagnostics.CodeAnalysis;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Configuration;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private LegacyPatchInfo? _legacyPatch;
    public bool ShowLegacyPatchNotice => _legacyPatch is not null &&
        string.Equals(SelectedMod?.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase);
    public bool CanRepairLegacyPatch => _legacyPatch?.Verified == true && !IsReadOnlyMode;
    public string RepairLegacyPatchLabel => Loc.Pick("补齐补丁信息", "Repair patch info");
    public string LegacyPatchNotice => CanRepairLegacyPatch
        ? Loc.Pick("这个旧版覆盖包缺少 addoninfo.txt，游戏可能在刷新附加内容时重新启用它。可备份后补齐信息，不改原有资源、规则或启停状态。",
            "This older patch lacks addoninfo.txt. Refreshing Add-ons may turn it back on. Back it up and add the missing information without changing its resources, rules or switch.")
        : Loc.Pick("这个覆盖包缺少 addoninfo.txt。请在创建补丁的管理器数据目录中核对记录，确认来源前保留原件。若要保持停用，请在退出游戏后再次核对。",
            "The patch lacks addoninfo.txt. Review its records using the original manager data folder. Keep the original file and check the switch again after exiting the game.");

    private void SetLegacyPatch(LegacyPatchInfo? value)
    {
        _legacyPatch = value;
        OnPropertyChanged(nameof(ShowLegacyPatchNotice));
        OnPropertyChanged(nameof(CanRepairLegacyPatch));
        OnPropertyChanged(nameof(LegacyPatchNotice));
        if (value is not null) DiagnosticLogs.Add(LegacyPatchNotice);
    }

    [RelayCommand]
    private Task RepairLegacyPatchAsync() => RunPatchOperationAsync("补齐补丁信息", async installation =>
    {
        if (!CanRepairLegacyPatch || IsLaunchPending || _legacyPatch is not { Verified: true } patch) return;
        var context = CapturePatchContext(installation);
        var answer = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = RepairLegacyPatchLabel,
            Message = Loc.Pick($"已核对上次完成记录和规则。将备份旧覆盖包，保留原有 {patch.Resources} 份资源，只添加 addoninfo.txt。工坊文件、启停状态和规则保持不变。",
                $"The completed operation and its rules match. Back up the old patch and add only addoninfo.txt, keeping its {patch.Resources} resources. Workshop files, switches and rules stay unchanged."),
            DetailText = _overrideService.PatchBackupDirectory,
            PrimaryButtonText = Loc.Pick("备份并修复", "Back up and repair"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Pending, DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (answer != ConfirmResult.Primary || IsLaunchPending || !IsCurrentPatchContext(context) || _legacyPatch != patch) return;
        var lease = BeginBusy("override-info", Loc.Pick("核对原资源并备份覆盖包…", "Checking resources and backing up the patch…"));
        try
        {
            var changed = await Task.Run(() => _overrideService.RepairLegacyPatch(installation, patch));
            if (!changed.Success)
            {
                ShowOperationError("未能补齐补丁信息", "Could not repair the patch information.", changed.Error);
                return;
            }
            Activity.Record(ActivityKind.Patch, Loc.Pick("备份并补齐了覆盖包信息", "Backed up and repaired the override patch information"));
            EndBusy(ref lease);
            await LoadAndIndexAsync(installation.InstallRoot);
            ShowLocalizedToast("已保留原补丁备份并补齐信息，请在游戏附加内容中核对开关。",
                "Original patch backed up and information added. Check the switch in Add-ons.", "success");
        }
        finally { EndBusy(ref lease); }
    });

    // 同一个窗口只允许一项补丁操作（含确认对话框）。不排队，避免旧点击在重新扫描后写入。
    private async Task RunPatchOperationAsync(string action, Func<GameInstallation, Task> execute)
    {
        if (IsGameRunning)
        {
            ShowToast(Loc.Pick("游戏正在运行，请退出后再修改补丁。", "Exit the game before changing patches."), "warning");
            return;
        }

        if (IsBusy || IsOverrideConfirmOpen || !_overrideApplyGate.Wait(0))
        {
            ShowToast(Loc.Pick("请先完成当前操作，再修改补丁。", "Finish the current operation before changing patches."), "warning");
            return;
        }

        try
        {
            var guard = _targetGuard.ValidateGameMutation(action);
            if (!guard.Allowed || guard.Installation is null)
            {
                ShowToast(guard.Reason ?? Loc.Pick("当前无法修改补丁。", "Cannot update the patch right now."), "warning");
                return;
            }
            await execute(guard.Installation);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"{action}失败：{ex.Message}", $"Could not update the patch: {ex.Message}"), "error");
        }
        finally
        {
            _overrideApplyGate.Release();
        }
    }

    // 混搭行和即时回执会在重新扫描结束前创建。显式通知 WPF，否则按钮会停留在创建时的禁用状态。
    partial void OnIsBusyChanged(bool oldValue, bool newValue)
    {
        (LatestPatchReceipt?.UndoRuleCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        ConflictSubjectViewModel[] subjects;
        lock (_conflictUiSyncGate) subjects = ConflictSubjects.ToArray();
        foreach (var subject in subjects)
        {
            foreach (var row in subject.Rows)
                (row.UndoRuleCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        }
    }

    partial void OnIsGameRunningChanged(bool oldValue, bool newValue) =>
        (LatestPatchReceipt?.UndoRuleCommand as IRelayCommand)?.NotifyCanExecuteChanged();

    private sealed record PatchContext(GameInstallation Installation, AddonListDocument? Baseline, string DraftDigest);
    private sealed record PatchRequest(string[] Paths, string Key, string Path, string Name, string[] Losers)
    {
        public OverridePreview Build(ConflictOverrideService service) =>
            service.BuildGroupPreview(Paths, Key, Path, Name, Losers);
    }

    private (PatchContext Context, ConflictItemViewModel Conflict, OverridePreview Preview)? _pendingPatch;

    private PatchContext CapturePatchContext(GameInstallation installation) =>
        new(installation, _baselineDocument, _lastObservedDraftDigest);

    private bool IsCurrentPatchContext(PatchContext context)
    {
        if (IsGameRunning || IsBusy ||
            !ReferenceEquals(_installation, context.Installation) ||
            !ReferenceEquals(_baselineDocument, context.Baseline) ||
            _lastObservedDraftDigest != context.DraftDigest ||
            !_targetGuard.ValidateGameMutation("更新补丁", scopedArtifactInstallRoot: context.Installation.InstallRoot).Allowed)
        {
            WarnStalePatch();
            return false;
        }
        return true;
    }

    private void WarnStalePatch() => ShowToast(Loc.Pick(
        "游戏状态、草稿或冲突列表已变化。请检查当前选择后重试。",
        "The game, draft or conflict list changed. Review the current selection and try again."), "warning");

    private bool IsAvailableWinner(GameInstallation installation, ConflictItemViewModel conflict, string key,
        [NotNullWhen(true)] out ModItemViewModel? winner, string? expectedPath = null)
    {
        winner = _allMods.FirstOrDefault(m => m.StableKey == key);
        bool current;
        lock (_conflictUiSyncGate) current = _allConflicts.Contains(conflict);
        if (!current || winner is null || !conflict.Providers.Any(p => p.StableKey == key) ||
            (expectedPath is not null && !OperationTargetGuard.PathsEqual(expectedPath, winner.PrimaryPath)))
        {
            WarnStalePatch();
            return false;
        }

        if (!winner.DraftEnabled)
        {
            ShowToast(Loc.Pick($"「{winner.DisplayName}」已在草稿中停用，请先启用再生成补丁。",
                $"Enable {winner.DisplayName} in your draft before creating a patch."), "warning");
            return false;
        }

        var check = OperationTargetGuard.ValidateModPathForInstallation(installation, winner.PrimaryPath, winner.DisplayName);
        if (!check.Allowed)
        {
            ShowToast(check.Reason ?? Loc.Pick("补丁来源路径无效。", "Invalid patch source path."), "error");
            return false;
        }
        return true;
    }

    [RelayCommand]
    private Task RequestOverridePatchAsync(string? winnerStableKey) =>
        RequestPatchAsync(SelectedConflict, winnerStableKey, showFullPreview: true);

    public Task RequestOverridePatchForAsync(ConflictItemViewModel? conflict, string? winnerStableKey) =>
        RequestPatchAsync(conflict, winnerStableKey, showFullPreview: false);

    private Task RequestPatchAsync(ConflictItemViewModel? conflict, string? winnerStableKey, bool showFullPreview)
    {
        if (conflict is null || string.IsNullOrWhiteSpace(winnerStableKey)) return Task.CompletedTask;

        return RunPatchOperationAsync("生成覆盖补丁", async installation =>
        {
            if (!IsAvailableWinner(installation, conflict, winnerStableKey, out var winner)) return;
            var context = CapturePatchContext(installation);
            var request = new PatchRequest(conflict.EntryPaths.ToArray(), winnerStableKey, winner.PrimaryPath!, winner.DisplayName,
                conflict.Providers.Where(p => p.StableKey != winnerStableKey && p.IsCurrentlyEnabled)
                    .Select(p => p.DisplayName).ToArray());
            var service = _overrideService;
            var lease = BeginBusy("override-preview", Loc.Pick("正在核对补丁来源和关联文件…", "Checking patch source and dependencies…"));
            OverridePreview preview;
            try
            {
                preview = await Task.Run(() => request.Build(service));
            }
            finally { EndBusy(ref lease); }

            if (!IsCurrentPatchContext(context) || !IsAvailableWinner(installation, conflict, winnerStableKey, out _, request.Path))
                return;

            if (showFullPreview)
            {
                _pendingPatch = (context, conflict, preview);
                PendingOverridePreview = preview;
                _targetGuard.RecordPendingOverride(installation);
                IsOverrideConfirmOpen = true;
                return;
            }

            if (!preview.Allowed || preview.Tier == OverrideTier.BlockedLogic)
            {
                ShowToast(preview.BlockReason ?? Loc.Pick("此冲突无法生成覆盖补丁。", "This conflict cannot be patched."), "warning");
                return;
            }

            if (preview.Tier == OverrideTier.ModelCaution)
            {
                var confirm = await ConfirmLocalizedAsync(() =>
                {
                    var display = DescribeOverride(preview);
                    return new ConfirmRequest
                    {
                        Title = Loc.Pick($"确认优先「{preview.WinnerDisplayName}」的 {conflict.CategoryLabel}",
                            $"Use {conflict.CategoryLabel} from {preview.WinnerDisplayName}?"),
                        Message = display.FinalEffectHeadline,
                        DetailText = display.RiskWarning + "\n" + Loc.Pick(
                            $"将 {preview.FilesToBundle.Count} 个关联模型文件打包到 {ConflictOverrideService.PatchFileName}。原 MOD 文件保持不变。",
                            $"Bundle {preview.FilesToBundle.Count} model files into {ConflictOverrideService.PatchFileName}. The original mods stay untouched."),
                        PrimaryButtonText = Loc.Pick("生成覆盖补丁", "Create patch"),
                        CancelButtonText = Loc.Pick("取消", "Cancel"),
                        Tone = Tone.Pending,
                        IsDestructive = false,
                        DefaultFocus = ConfirmDefaultFocus.Primary,
                    };
                });
                if (confirm != ConfirmResult.Primary) return;
                if (!IsCurrentPatchContext(context) || !IsAvailableWinner(installation, conflict, winnerStableKey, out _, request.Path))
                    return;
            }

            await ApplyOverridePreviewInternalAsync(installation, preview, conflict);
        });
    }

    [RelayCommand]
    private void CancelOverridePatch()
    {
        IsOverrideConfirmOpen = false;
        PendingOverridePreview = null;
        _pendingPatch = null;
        _targetGuard.ClearPendingOverride();
    }

    [RelayCommand]
    private Task ConfirmOverridePatchAsync()
    {
        if (_pendingPatch is not { } pending || !IsOverrideConfirmOpen ||
            !ReferenceEquals(PendingOverridePreview, pending.Preview) || !pending.Preview.Allowed ||
            !OperationTargetGuard.PathsEqual(_targetGuard.PendingOverrideInstallRoot, pending.Context.Installation.InstallRoot))
        {
            CancelOverridePatch();
            WarnStalePatch();
            return Task.CompletedTask;
        }

        CancelOverridePatch();
        return RunPatchOperationAsync("生成覆盖补丁", async installation =>
        {
            if (!IsCurrentPatchContext(pending.Context) ||
                !IsAvailableWinner(installation, pending.Conflict, pending.Preview.WinnerStableKey, out _, pending.Preview.WinnerVpkPath))
                return;
            await ApplyOverridePreviewInternalAsync(installation, pending.Preview, pending.Conflict);
        });
    }

    // 不在“生成补丁”的操作中先删后建。旧补丁缺少清单时，请用户先确认备份并单独清除。
    private bool ReportOrphanPatch(OverrideApplyResult result)
    {
        if (result.Success || result.Error?.Contains("已有同名补丁但缺少规则清单", StringComparison.Ordinal) != true)
            return false;
        HasOrphanOverridePatchFile = true;
        ActiveOverrideRuleCount = 0;
        LatestPatchReceipt = null;
        ShowToast(Loc.Pick(
            $"已保留缺少规则清单的 {ConflictOverrideService.PatchFileName}。请先备份，再选择「清除残留覆盖补丁」并重试。",
            $"Kept {ConflictOverrideService.PatchFileName} because its rules are missing. Back it up, choose Clear Orphan Patch and try again."), "warning");
        return true;
    }

    private async Task ApplyOverridePreviewInternalAsync(
        GameInstallation installation, OverridePreview preview, ConflictItemViewModel conflict)
    {
        var subjectTitle = ConflictSubjectKey.Resolve(conflict).DisplayName;
        var categoryLabel = conflict.CategoryLabel;
        IsPatchApplyInProgress = true;
        var targetEntryPath = preview.ConflictPaths.Count == 0 ? preview.ConflictPath : preview.ConflictPaths[0];
        var lease = BeginBusy("override-patch", Loc.Pick("正在生成覆盖补丁…", "Creating override patch…"));
        try
        {
            var res = await Task.Run(() => _overrideService.ApplyOverride(installation, preview, requireGameStopped: true));
            if (ReportOrphanPatch(res)) return;

            if (res.Success)
            {
                ActiveOverrideRuleCount = res.ActiveRuleCount;
                HasOrphanOverridePatchFile = false;
                var rulePaths = preview.ConflictPaths.Count > 0
                    ? preview.ConflictPaths
                    : new[] { preview.ConflictPath };

                bool IsCurrentReceipt() => ReferenceEquals(LatestPatchReceipt?.RuleConflictPaths, rulePaths);
                Task UndoFromReceiptAsync()
                {
                    if (IsCurrentReceipt())
                        return RemoveOverridePathsAsync(rulePaths, $"{subjectTitle} · {categoryLabel}", expectedRuleTime: res.AppliedRuleTime);
                    WarnStalePatch();
                    return Task.CompletedTask;
                }

                LatestPatchReceipt = new PatchReceiptViewModel
                {
                    SubjectTitle = subjectTitle,
                    CategoryLabel = categoryLabel,
                    WinnerDisplayName = preview.WinnerDisplayName,
                    BundledFileCount = res.TotalBundledFiles,
                    ActiveRuleCount = res.ActiveRuleCount,
                    RuleConflictPaths = rulePaths,
                    Warnings = res.Warnings,
                    UndoRuleCommand = new AsyncRelayCommand(UndoFromReceiptAsync, () => !IsGameRunning && !IsBusy && IsCurrentReceipt()),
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

            ShowToast(Loc.Pick($"生成覆盖补丁失败：{res.Error}", $"Patch failed: {res.Error}"), "error");
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"生成覆盖补丁发生异常：{ex.Message}", $"Patch failed: {ex.Message}"), "error");
        }
        finally
        {
            EndBusy(ref lease);
            IsPatchApplyInProgress = false;
        }
    }

    [RelayCommand]
    public Task RemoveOverrideRuleAsync(ConflictItemViewModel? conflict)
    {
        if (conflict is null || conflict.EntryPaths.Count == 0) return Task.CompletedTask;
        bool current;
        lock (_conflictUiSyncGate) current = _allConflicts.Contains(conflict);
        if (!current || !conflict.IsOverridden)
        {
            WarnStalePatch();
            return Task.CompletedTask;
        }
        var label = $"{ConflictSubjectKey.Resolve(conflict).DisplayName} · {conflict.CategoryLabel}";
        return RemoveOverridePathsAsync(conflict.EntryPaths, label);
    }

    public Task RemoveOverridePathsAsync(IReadOnlyList<string> conflictPaths, string label, bool requireGameStopped = true, DateTimeOffset? expectedRuleTime = null)
    {
        if (conflictPaths is null || conflictPaths.Count == 0) return Task.CompletedTask;
        var paths = conflictPaths.ToArray();
        return RunPatchOperationAsync("撤销覆盖规则", installation => RemoveOverridePathsCoreAsync(installation, paths, label, requireGameStopped, expectedRuleTime));
    }

    private async Task RemoveOverridePathsCoreAsync(GameInstallation installation, string[] conflictPaths, string label, bool requireGameStopped, DateTimeOffset? expectedRuleTime)
    {
        IsPatchApplyInProgress = true;
        var lease = BeginBusy("override-remove", $"正在撤销「{label}」覆盖规则并重建补丁…");

        try
        {
            var res = await Task.Run(() => _overrideService.RemoveRules(installation, conflictPaths, requireGameStopped, expectedRuleTime));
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
        }
    }

    [RelayCommand]
    private Task AutoResolveSafeConflictsAsync(string? strategy) =>
        RunPatchOperationAsync("一键解决安全冲突", installation =>
            AutoResolveSafeConflictsCoreAsync(installation, string.Equals(strategy, "Focused", StringComparison.OrdinalIgnoreCase)));

    private async Task AutoResolveSafeConflictsCoreAsync(GameInstallation installation, bool useFocused)
    {
        var context = CapturePatchContext(installation);
        var rankByAddonKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (_baselineDocument is { Exists: true })
        {
            for (var i = 0; i < _baselineDocument.Entries.Count; i++)
                rankByAddonKey.TryAdd(_baselineDocument.Entries[i].NormalizedKey, i);
        }

        int GetRank(ModItemViewModel mod) => !string.IsNullOrWhiteSpace(mod.AddonListKey) &&
            rankByAddonKey.TryGetValue(AddonListDocument.Normalize(mod.AddonListKey), out var rank) ? rank : int.MaxValue;

        var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);
        var requests = new List<PatchRequest>();
        ConflictItemViewModel[] groups;
        lock (_conflictUiSyncGate) groups = _allConflicts.ToArray();

        foreach (var group in groups)
        {
            if (group.IsOverridden || group.IsIgnored || group.IsBenign || group.IsBlockedLogic ||
                group.EntryPaths.Count == 0 ||
                group.EntryPaths.Any(p => ConflictOverrideService.ClassifyTier(p) != OverrideTier.SafeCosmetic)) continue;

            var enabled = group.Providers.Select(p => modsByKey.GetValueOrDefault(p.StableKey))
                .OfType<ModItemViewModel>().Where(m => m.DraftEnabled).ToArray();
            if (enabled.Length < 2) continue;

            var winner = enabled.OrderBy(m => useFocused && m.Mod.EntryCount > 0 ? m.Mod.EntryCount : int.MaxValue)
                .ThenBy(GetRank).First();
            var check = OperationTargetGuard.ValidateModPathForInstallation(installation, winner.PrimaryPath, winner.DisplayName);
            if (!check.Allowed)
            {
                ShowToast(check.Reason ?? Loc.Pick("补丁来源路径无效。", "Invalid patch source path."), "error");
                return;
            }

            requests.Add(new PatchRequest(group.EntryPaths.ToArray(), winner.StableKey, winner.PrimaryPath!, winner.DisplayName,
                enabled.Where(m => m != winner).Select(m => m.DisplayName).ToArray()));
        }

        if (requests.Count == 0)
        {
            ShowToast(Loc.Pick("当前草稿没有需要自动处理的贴图、材质或音效冲突。模型冲突请手动选择。",
                "No texture, material or sound conflicts to resolve in this draft. Choose models manually."), "info");
            return;
        }

        var service = _overrideService;
        var lease = BeginBusy("override-preview", Loc.Pick($"正在核对 {requests.Count} 组补丁来源…",
            $"Checking sources for {requests.Count} patch groups…"));
        OverridePreview[] previews;
        try
        {
            previews = await Task.Run(() => requests.Select(r => r.Build(service)).ToArray());
        }
        finally { EndBusy(ref lease); }

        if (!IsCurrentPatchContext(context)) return;
        bool sameGroups;
        lock (_conflictUiSyncGate) sameGroups = _allConflicts.SequenceEqual(groups);
        if (!sameGroups)
        {
            WarnStalePatch();
            return;
        }

        if (previews.FirstOrDefault(p => !p.Allowed || p.Tier != OverrideTier.SafeCosmetic) is { } blocked)
        {
            var reason = blocked.BlockReason ?? Loc.Pick("请刷新后重新选择。", "Refresh and choose a source again.");
            ShowToast(Loc.Pick($"未生成补丁。「{blocked.WinnerDisplayName}」预览失败：{reason}",
                $"No patch created. Could not preview {blocked.WinnerDisplayName}: {reason}"), "warning");
            return;
        }

        IsPatchApplyInProgress = true;
        lease = BeginBusy("override-auto-resolve", Loc.Pick($"正在合并 {previews.Length} 组覆盖规则…",
            $"Applying {previews.Length} patch groups…"));
        try
        {
            var res = await Task.Run(() => service.ApplyOverridesBatch(installation, previews, requireGameStopped: true));
            if (ReportOrphanPatch(res)) return;

            if (res.Success)
            {
                ActiveOverrideRuleCount = res.ActiveRuleCount;
                HasOrphanOverridePatchFile = false;
                LatestPatchReceipt = null;
                var strategyName = useFocused ? Loc.Pick("专项小包优先", "Focused mods first") : Loc.Pick("加载顺序高位优先", "Load order");
                var applied = res.AppliedPreviewCount;
                var skipped = previews.Length - applied;
                var outcome = Loc.Pick($"「{strategyName}」已处理 {applied} 组，跳过 {skipped} 组。",
                    $"{strategyName}: applied {applied} groups, skipped {skipped}.");
                Activity.Record(ActivityKind.Patch, outcome, Loc.Pick($"现有 {res.ActiveRuleCount} 条覆盖规则", $"{res.ActiveRuleCount} active rules"));
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                foreach (var w in res.Warnings) DiagnosticLogs.Add($"[auto-resolve] {w}");
                var hasWarnings = skipped > 0 || res.Warnings.Count > 0;
                ShowToast(outcome + (hasWarnings ? Loc.Pick("请在诊断日志中查看原因。", " See diagnostics for details.") : ""),
                    hasWarnings ? "warning" : "success");
                return;
            }

            foreach (var w in res.Warnings) DiagnosticLogs.Add($"[auto-resolve] {w}");
            ShowToast(Loc.Pick($"一键解决失败：{res.Error}", $"Auto-resolve failed: {res.Error}"), "error");
        }
        finally
        {
            EndBusy(ref lease);
            IsPatchApplyInProgress = false;
        }
    }

    [RelayCommand]
    private Task PromoteManagedPatchesToTopAsync() =>
        RunPatchOperationAsync("置顶补丁加载优先级", PromoteManagedPatchesToTopCoreAsync);

    private async Task PromoteManagedPatchesToTopCoreAsync(GameInstallation installation)
    {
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
                ShowLocalizedToast("已将补丁移至清单首部。游戏刷新附加内容时可能重排，请核对实际效果。",
                    "Patches moved to the start of the list. Check in-game results after refreshing Add-ons.", "success");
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
    private Task ClearAllOverridePatchesAsync() =>
        RunPatchOperationAsync("清除覆盖补丁", ClearAllOverridePatchesCoreAsync);

    private async Task ClearAllOverridePatchesCoreAsync(GameInstallation installation)
    {
        var context = CapturePatchContext(installation);
        var orphan = HasOrphanOverridePatchFile;
        var service = _overrideService;
        var targets = await Task.Run(() => service.ReadOverrideTargets(installation));
        if (!IsCurrentPatchContext(context)) return;
        var confirm = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("确认清除覆盖补丁", "Clear override patch?"),
            Message = orphan
                ? Loc.Pick($"缺少规则清单，无法自动重建 {ConflictOverrideService.PatchFileName}。确认后将先保留原文件备份，再清除残留补丁。",
                    $"The rules are missing, so {ConflictOverrideService.PatchFileName} cannot be rebuilt automatically. The original will be backed up before removal.")
                : Loc.Pick($"将清除 {ActiveOverrideRuleCount} 条覆盖规则，冲突资源将恢复默认加载顺序。原 MOD 文件保持不变。",
                    $"Remove {ActiveOverrideRuleCount} rules and restore the default load order for conflicting resources. Original mods stay untouched."),
            PrimaryButtonText = Loc.Pick("清除全部补丁", "Clear all patches"),
            DetailText = orphan ? service.PatchBackupDirectory : null,
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Danger,
            IsDestructive = true,
            DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (confirm != ConfirmResult.Primary || !IsCurrentPatchContext(context)) return;

        var lease = BeginBusy("override-clear", Loc.Pick("正在清除覆盖补丁并更新配置…", "Clearing the patch and updating settings…"));

        try
        {
            var res = await Task.Run(() => service.ClearAllOverrides(installation, requireGameStopped: true, reviewed: targets));
            if (res.Success)
            {
                ActiveOverrideRuleCount = 0;
                HasOrphanOverridePatchFile = false;
                LatestPatchReceipt = null;
                Activity.Record(ActivityKind.PatchClear, "清除全部冲突覆盖补丁");
                EndBusy(ref lease);
                await LoadAndIndexAsync(installation.InstallRoot);
                ShowToast(Loc.Pick("已清除全部覆盖补丁，原 MOD 文件保持不变。", "Cleared all patches. Original mods stay untouched."), "success");
                return;
            }

            ShowToast(Loc.Pick($"清除补丁失败：{res.Error}", $"Could not clear patches: {res.Error}"), "error");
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
