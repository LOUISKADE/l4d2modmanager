using System.IO;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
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
