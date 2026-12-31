using System.IO;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // Only personal choices follow the account. Indexes, physical patches, transaction
    // locks and recovery journals must still belong to the shared installation.
    private readonly Func<string?, AccountScope>? _readSessionAccount;
    private AccountWorkspaceStore? _accountStore;
    private AccountLibraryState? _accountState;
    private volatile bool _accountStale;
    private bool _hasPreviousWorkspace;
    private int? _accountSubscriptionCount;
    private int _unmatchedWorkshopCount;
    private IReadOnlyDictionary<string, bool>? _pendingAccountChoices;
    private string AccountHistoryRoot => _accountStore?.DirectoryPath ?? _workDirectory;

    public bool HasAccountContext => _accountStore is not null && HasTrustedSnapshot;
    public bool HasAddonListProblem => HasInstallation && _baselineDocument?.Problem is not null;
    public string AddonListProblemNotice => !HasAddonListProblem ? string.Empty :
        Loc.Pick("addonlist.txt 需要检查。请先核对清单，再应用更改或启动游戏。",
            "Check addonlist.txt before applying changes or launching the game.");
    public string RepairAddonListLabel => Loc.Pick("检查并修复清单", "Inspect & repair list");
    public bool CanEditAccountDraft => !_accountStale && !IsBusy && _indexFault is null;
    public bool NeedsAccountReview => _accountStale || (_accountStore is not null && _accountState?.IsCurrentOwner != true);
    public bool ShowAccountNotice => HasAccountContext && NeedsAccountReview;
    public bool CanUseAccountSubscriptions => !_accountStale && _lastDetection?.Account.IsActiveSession == true;
    public bool HasPreviousWorkspace => _hasPreviousWorkspace && HasAccountContext;
    public string ReviewAccountLabel => _accountStale ? Loc.Pick("刷新账号", "Refresh account") :
        Loc.Pick("核对账号配置", "Review account");
    public string SaveAccountLabel => Loc.Pick("记住当前启停", "Save current switches");
    public string CopyLegacyLabel => Loc.Pick("导入旧工作区副本", "Import previous workspace");
    public string AccountPanelTitle => Loc.Pick("Steam 账号与 MOD 配置", "Steam account and mod settings");
    public string AccountBadge => CanUseAccountSubscriptions
        ? $"Steam {GameProbe.MaskSteamId(_lastDetection!.Account.SteamId64)}"
        : Loc.Pick("本地离线配置", "Local offline settings");
    public string AccountNotice => _accountStale
        ? ShowWorkspaceReload
            ? Loc.Pick("登录状态已变。可切回原账号重试保存，或在底部重新加载工作区，放弃未保存的修改。",
                "Sign-in changed. Switch back to retry saving, or reload the workspace below to discard unsaved edits.")
            : Loc.Pick("Steam 登录状态已变。已暂停写入和启动，请刷新后核对账号。", "Steam sign-in changed. Refresh before applying changes or launching.")
        : _accountState is null
            ? Loc.Pick("无法读取账号配置，已保护现有数据。请检查数据目录并刷新。", "Account settings unavailable. Check the data folder and refresh.")
            : _accountState.IsOffline
                ? Loc.Pick("未识别活动账号。可浏览本地 MOD，或确认使用独立的离线配置。", "No active account detected. Browse local mods or review offline settings.")
                : _accountState.HasKnownOwner && !_accountState.IsCurrentOwner
                    ? Loc.Pick($"{AccountBadge} · 上次使用的是另一份配置。请先核对共用的 MOD 清单。", $"{AccountBadge} · Another account used this library. Review the shared list first.")
                    : Loc.Pick($"{AccountBadge} · 首次使用，请确认这份 MOD 清单是否适合当前账号。", $"{AccountBadge} · Review the shared list before first use.");

    public string AccountDetails
    {
        get
        {
            if (_accountStale || _accountState is null) return AccountNotice;
            var summary = !CanUseAccountSubscriptions
                ? Loc.Pick("未读取任何账号的订阅。", "No account subscriptions read.")
                : _accountSubscriptionCount is int n
                    ? Loc.Pick($"本号订阅缓存 {n} 项，本地有 {_unmatchedWorkshopCount} 个工坊包未在其中。", $"Cached subscriptions: {n}. Local Workshop packs absent from this cache: {_unmatchedWorkshopCount}.")
                    : Loc.Pick("当前账号订阅缓存不可用，不借用其他账号的记录。", "No usable subscription cache for this account. Other accounts are ignored.");
            var saved = _accountState.SavedAt is { } t
                ? Loc.Pick($"上次记录 {t.LocalDateTime:yyyy-MM-dd HH:mm}。", $"Last saved {t.LocalDateTime:yyyy-MM-dd HH:mm}.")
                : Loc.Pick("尚未保存启停。", "No saved switches yet.");
            return $"{AccountBadge} · {saved} {summary}\n" + Loc.Pick(
                "草稿和开关按账号分开。游戏文件、手动方案、覆盖补丁及排序共用。切号不写游戏文件。",
                "Drafts and switches are separate. Files, manual loadouts, patches and order are shared. Switching never writes to the game.");
        }
    }

    private void NotifyAccountContext()
    {
        OnPropertyChanged(nameof(CanEditAccountDraft));
        OnPropertyChanged(nameof(CanChangeVisibleMods));
        OnPropertyChanged(nameof(HasAccountContext));
        OnPropertyChanged(nameof(HasAddonListProblem));
        OnPropertyChanged(nameof(AddonListProblemNotice));
        OnPropertyChanged(nameof(RepairAddonListLabel));
        OnPropertyChanged(nameof(NeedsAccountReview));
        OnPropertyChanged(nameof(ShowAccountReviewLockInDock));
        OnPropertyChanged(nameof(LaunchGameToolTip));
        OnPropertyChanged(nameof(ApplyDraftToolTip));
        OnPropertyChanged(nameof(ShowAccountNotice));
        OnPropertyChanged(nameof(CanUseAccountSubscriptions));
        OnPropertyChanged(nameof(HasPreviousWorkspace));
        OnPropertyChanged(nameof(ReviewAccountLabel));
        OnPropertyChanged(nameof(SaveAccountLabel));
        OnPropertyChanged(nameof(CopyLegacyLabel));
        OnPropertyChanged(nameof(AccountPanelTitle));
        OnPropertyChanged(nameof(AccountBadge));
        OnPropertyChanged(nameof(AccountNotice));
        OnPropertyChanged(nameof(AccountDetails));
        OnPropertyChanged(nameof(CanApplyDraftNow));
        OnPropertyChanged(nameof(CanLaunchGame));
    }

    private static string? SessionId(AccountScope account) => account.IsActiveSession ? account.SteamId64 : null;
    private GameInstallation BindAccountSession(GameInstallation game, GameDetectionResult detection)
    {
        var probe = _readSessionAccount;
        if (probe is null) return game;
        var expected = SessionId(detection.Account);
        var generation = WorkshopAccountGeneration;
        return game.WithSessionCheck(() => generation == WorkshopAccountGeneration && !_accountStale &&
            SessionId(probe(detection.SteamRoot)) == expected);
    }

    private bool HasChangedAccount(GameDetectionResult next) => _accountStale ||
        _lastDetection is { } old && (SessionId(old.Account) != SessionId(next.Account) ||
            !string.Equals(old.SteamRoot, next.SteamRoot, StringComparison.OrdinalIgnoreCase));

    private bool SessionStillMatches()
    {
        var loaded = _lastDetection;
        return _readSessionAccount is null || loaded is null ||
            SessionId(loaded.Account) == SessionId(_readSessionAccount(loaded.SteamRoot));
    }

    private bool IsAccountCurrent() => !_accountStale && SessionStillMatches();

    private void MarkAccountStale()
    {
        if (_accountStale) return;
        _accountStale = true;
        ResetAccountWorkshopState();
        _preLaunchConsole = null;
        IsLaunchPending = false;
        NotifyAccountContext();
    }

    // Even a checkbox click can race sign-out between two monitor ticks. Restore the
    // in-memory baseline without emitting another edit or flushing to the previous user.
    private bool CanChangeWorkspace()
    {
        if (IsBusy)
        {
            ShowLocalizedToast("请等待当前任务完成。", "Wait for the current operation to finish.", "warning");
            return false;
        }
        if (_indexFault is not null)
        {
            ShowToast(DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null).Text, "warning");
            return false;
        }
        if (IsAccountCurrent()) return true;
        MarkAccountStale();
        ShowToast(AccountNotice, "warning");
        return false;
    }

    private bool AcceptDraftEdit()
    {
        if (_indexFault is null)
        {
            if (_accountStore is null || IsAccountCurrent()) return true;
            MarkAccountStale();
            ShowToast(AccountNotice, "warning");
        }
        else
        {
            var notice = DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null);
            ShowLocalizedToast(notice.Chinese, notice.English, "warning");
        }
        var saved = _workspaceAutoSave.UnsavedSnapshot ??
            _workspaceAutoSave.CurrentBaseline.BaseSnapshot ?? new WorkspaceStateSnapshot();
        RestoreWorkspaceCollections(saved);
        foreach (var mod in _allMods)
        {
            var present = saved.DraftOverrides.TryGetValue(mod.StableKey, out var on);
            mod.SetDraftSilent(present ? on : mod.DiskEnabled, registerUnlisted: present);
        }
        return false;
    }

    // Called on the UI thread only. Background work uses the side-effect-free probe above.
    private string? AccountWriteBlocker()
    {
        if (_indexFault is not null) return DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null).Text;
        if (!IsAccountCurrent()) MarkAccountStale();
        if (IsLaunchPending || IsGameRunning)
            return Loc.Pick("游戏正在启动或运行，请退出游戏后重试。", "The game is starting or running. Exit the game first.");
        if (HasAddonListProblem) return AddonListProblemNotice;
        return NeedsAccountReview ? AccountNotice : null;
    }

    private bool EnsureAccountCurrent()
    {
        if (AccountWriteBlocker() is not { } reason) return true;
        ShowToast(reason, "warning");
        return false;
    }

    private void ClearAccountContext()
    {
        _accountStore = null;
        _accountState = null;
        _pendingAccountChoices = null;
        _accountStale = false;
        _accountSubscriptionCount = null;
        _unmatchedWorkshopCount = 0;
        _hasPreviousWorkspace = false;
        NotifyAccountContext();
    }

    private AccountLibraryState? ReadAccountState(AccountWorkspaceStore? store)
    {
        try { return store?.Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogs.Add(Loc.Pick("账号配置读取失败，已保留旧文件。", "Unable to read account settings. Existing files were kept."));
            return null;
        }
    }

    private void UpdateAccountSummary(SubscriptionSnapshot? cached)
    {
        _accountSubscriptionCount = null;
        _unmatchedWorkshopCount = 0;
        if (cached is { Found: true, Problem: null })
        {
            var ids = cached.Items.Select(i => i.WorkshopId).ToHashSet(StringComparer.Ordinal);
            _accountSubscriptionCount = ids.Count;
            _unmatchedWorkshopCount = _allMods.Count(m => m.IsWorkshop && m.WorkshopId is { } id && !ids.Contains(id));
        }
        OnPropertyChanged(nameof(AccountDetails));
    }

    private static bool IsAccountSwitch(ModItemViewModel mod) =>
        !string.IsNullOrWhiteSpace(mod.AddonListKey) && !mod.IsSafehousePlugin;

    private static string AccountSwitchKey(ModItemViewModel mod) =>
        LocalStagingService.TryExtractWorkshopId(mod.AddonListKey) is { } id ? $"workshop:{id}" : mod.StableKey;

    private static bool IsSharedPatch(ModItemViewModel mod) =>
        string.Equals(mod.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsBundleOutput(ModItemViewModel mod) =>
        mod.AddonListKey?.StartsWith(SafehousePluginService.VpkBundlePrefix, StringComparison.OrdinalIgnoreCase) == true
        && mod.IsSafehousePlugin;

    // The manifest describes the whole bundle. There is no per-chunk member map.
    private IReadOnlySet<string>? EnabledBundleSources(bool draft)
    {
        if (_bundleStatus is not { AllPartsActive: true, SourceKeys: { } keys }) return null;
        if (draft && _allMods.Any(m => IsBundleOutput(m) && m.DiskEnabled && !m.DraftEnabled)) return null;
        return keys;
    }

    private static bool IsBundleMember(ModItemViewModel mod, IReadOnlySet<string>? keys) =>
        keys is not null && mod.AddonListKey is { } key && keys.Contains(AddonListDocument.Normalize(key));

    private bool RecordAccount(AccountLibraryState expected, bool rememberDisk, string? unsubscribedId = null)
    {
        if (_accountStore is not { } store || !ReferenceEquals(expected, _accountState) || !IsAccountCurrent()) return false;
        try
        {
            if (rememberDisk)
            {
                // A proxy and its source are one logical switch. An absent file or
                // unlisted row supplies no new choice. Preserve this user's last value.
                var switches = new Dictionary<string, bool>(StringComparer.Ordinal);
                var bundled = EnabledBundleSources(draft: false);
                var incomplete = _bundleStatus is { IsActive: true, AllPartsActive: false } ? _bundleStatus.SourceKeys : null;
                foreach (var mod in _allMods)
                {
                    if (!IsAccountSwitch(mod) || IsSharedPatch(mod) || mod.IsUnlisted) continue;
                    var key = AccountSwitchKey(mod);
                    if (!mod.DiskEnabled && IsBundleMember(mod, incomplete)) continue;
                    switches[key] = mod.DiskEnabled || IsBundleMember(mod, bundled) || switches.GetValueOrDefault(key);
                }
                foreach (var prior in expected.Switches) switches.TryAdd(prior.Key, prior.Value);
                if (unsubscribedId is not null) switches.Remove($"workshop:{unsubscribedId}");
                store.Save(expected, switches);
            }
            else store.ConfirmOwner(expected);
            _accountState = store.Read();
            NotifyAccountContext();
            return _accountState.IsCurrentOwner;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkAccountStale();
            ShowLocalizedToast("账号配置保存失败，原文件已保留。请刷新并核对数据目录。",
                "Could not save account settings. Refresh and check the data folder.", "warning");
            return false;
        }
    }

    private bool RememberAppliedSwitches(AccountLibraryState? reviewed, string? unsubscribedId = null)
    {
        if (reviewed is null) return _accountStore is null;
        if (reviewed.IsCurrentOwner && _accountState is { } current && reviewed.MatchesRevision(current) &&
            _baselineDocument is { Problem: null } && _indexFault is null)
            return RecordAccount(current, rememberDisk: true, unsubscribedId);

        MarkAccountStale();
        ShowLocalizedToast("清单或个人启停已变化。请刷新后核对，未覆盖账号记录。",
            "The list or settings changed. Refresh and review. Account settings were not overwritten.", "warning");
        return false;
    }

    // Only the reviewed account may adopt the result of a direct game write.
    // A plain refresh, an incomplete scan or a switch during reload must never adopt it.
    private async Task<bool> ReloadAfterSwitchWriteAsync(GameInstallation game, bool changed = true,
        string? acknowledgedListDigest = null, string? unsubscribedId = null)
    {
        var generation = WorkshopAccountGeneration;
        var reviewed = _accountState;
        AddonListDocument? written = null;
        if (changed && reviewed?.IsCurrentOwner == true)
        {
            var lease = BeginBusy("verify-switches", Loc.Pick("正在核对清单…", "Verifying the list…"));
            try { written = await Task.Run(() => new AddonListReader().Read(game.AddonListPath)); }
            finally { EndBusy(ref lease); }
        }
        if (!await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false, acknowledgedListDigest: acknowledgedListDigest)
            || !HasTrustedSnapshot || !IsWorkshopCurrent(generation) ||
            !OperationTargetGuard.PathsEqual(_installation?.InstallRoot, game.InstallRoot))
        {
            // A completed write invalidates the old snapshot, unlike a failed plain refresh.
            if (written is not null && generation == WorkshopAccountGeneration) MarkAccountStale();
            return false;
        }

        if (written is null) return true;
        if (written.Problem is not null ||
            _baselineDocument is not { Problem: null } current || current.Sha256 != written.Sha256 ||
            (acknowledgedListDigest is not null && current.Sha256 != acknowledgedListDigest) ||
            !current.HasSameSemantics(written))
        {
            MarkAccountStale();
            ShowLocalizedToast("操作完成，但无法核对清单或账号。未更新个人启停，请刷新并核对。",
                "Operation completed. Verify the list and account before saving personal switches.", "warning");
            return false;
        }
        return RememberAppliedSwitches(reviewed, unsubscribedId);
    }

    [RelayCommand]
    private Task ReviewAccountAsync() => ChooseAccountSettingsAsync(saveOnly: false);

    [RelayCommand]
    private Task SaveAccountSwitchesAsync() => ChooseAccountSettingsAsync(saveOnly: true);

    private bool CanReviewList()
    {
        if (_indexFault is not null || IsReadOnlyMode)
        {
            ShowToast(_indexFault is not null
                ? DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null).Text
                : Loc.Pick("索引库只读。请关闭其他实例或检查数据目录权限，然后刷新。",
                    "The index is read-only. Close other instances or check folder permissions, then refresh."), "warning");
            return false;
        }
        if (!HasTrustedSnapshot || _accountStore is not null && _accountState is null)
        {
            ShowLocalizedToast("账号配置或库快照尚未就绪，请先刷新后重试。",
                "Account settings or library snapshot is not ready yet. Refresh and retry.", "warning");
            return false;
        }
        return true;
    }

    [RelayCommand]
    private Task RepairAddonListAsync() => RepairAddonListInteractiveAsync(continueAccountReview: false);

    private async Task RepairAddonListInteractiveAsync(bool continueAccountReview)
    {
        if (IsBusy || IsGameRunning || IsLaunchPending)
        {
            ShowLocalizedToast("请先退出游戏并等待当前任务完成。", "Exit the game and wait for current tasks to finish.", "warning");
            return;
        }
        if (_installation is not { } game || _baselineDocument is not { Problem: not null } badDoc)
        {
            ShowLocalizedToast("当前未检测到需要修复的清单异常。", "No add-on list issue currently detected.", "info");
            return;
        }

        // First-use repair precedes ownership confirmation. The live session must still be the same.
        bool StillCurrent()
        {
            if (IsBusy || IsGameRunning || IsLaunchPending || !ReferenceEquals(game, _installation) ||
                !ReferenceEquals(badDoc, _baselineDocument) || !CanReviewList()) return false;
            if (!IsAccountCurrent())
            {
                MarkAccountStale();
                ShowToast(AccountNotice, "warning");
                return false;
            }
            if (!ReferenceEquals(game, _targetGuard.SnapshotInstallation) ||
                !OperationTargetGuard.PathsEqual(badDoc.Path, game.AddonListPath))
            {
                ShowLocalizedToast("目标目录已变化，请先刷新。", "The game folder changed. Refresh first.", "warning");
                return false;
            }
            return true;
        }
        if (!StillCurrent()) return;

        var inspection = BeginBusy("inspect-addonlist", Loc.Pick("正在检查清单…", "Checking the add-on list…"));
        AddonListRepairPlan plan;
        try { plan = await Task.Run(() => AddonListRepairService.InspectRepair(badDoc)); }
        finally { EndBusy(ref inspection); }
        if (!StillCurrent()) return;
        ConfirmResult choice;
        if (plan.CanAutoRepair)
        {
            choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("检查并修复 addonlist.txt", "Inspect & repair addonlist.txt"),
                Message = Loc.Pick(
                    $"当前游戏清单无法安全读取：{badDoc.Problem}\n\n" +
                    $"自动修复预览：{plan.PreviewSummary}\n\n" +
                    "修复前会把原文件完整备份到管理器数据目录的 snapshots 文件夹。",
                    $"The add-on list could not be read safely: {badDoc.Problem}\n\n" +
                    $"Repair preview: {plan.Describe(english: true)}\n\n" +
                    "The original file will be backed up to the snapshots folder before replacing."),
                DetailText = badDoc.Path,
                PrimaryButtonText = Loc.Pick("备份并自动修复清单", "Backup & repair list"),
                SecondaryButtonText = Loc.Pick("打开文件位置", "Reveal file"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                DefaultFocus = ConfirmDefaultFocus.Cancel,
                Tone = Tone.Pending,
            });
            if (choice == ConfirmResult.Secondary)
            {
                OpenInExplorer(badDoc.Path);
                return;
            }
            if (choice != ConfirmResult.Primary) return;
        }
        else
        {
            choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("addonlist.txt 无法自动修复", "addonlist.txt cannot be auto-repaired"),
                Message = Loc.Pick(
                    $"读取异常：{badDoc.Problem}\n\n原因：{plan.RefusalReason}\n请先备份并核对文件名、原编码和条目，手动处理后点击刷新。",
                    $"Issue: {badDoc.Problem}\n\nReason: {plan.RefusalReason}\nBack up the file and check the original encoding, filenames and entries before editing. Refresh when done."),
                DetailText = badDoc.Path,
                PrimaryButtonText = Loc.Pick("打开文件位置", "Reveal file"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                DefaultFocus = ConfirmDefaultFocus.Cancel,
                Tone = Tone.Danger,
            });
            if (choice == ConfirmResult.Primary) OpenInExplorer(badDoc.Path);
            return;
        }

        if (!StillCurrent()) return;
        if (HasPendingStartupRecovery || IsGameDirectoryReadOnly)
        {
            ShowLocalizedToast("请先检查待恢复操作和游戏目录写入权限，再修复清单。",
                "Check pending recovery and game folder permissions before repairing.", "warning");
            return;
        }

        FlushWorkspaceBeforeTransition();
        if (_workspaceAutoSave.HasUnsavedChanges || !_workspaceAutoSave.IsPersistedConfirmed)
        {
            ShowLocalizedToast("草稿尚未安全保存，未修复清单。请检查工作区权限或解决保存冲突。",
                "The draft is not safely saved. Resolve the workspace issue before repairing.", "warning");
            return;
        }
        var reviewedAccount = _accountStore?.DirectoryPath;

        var lease = BeginBusy("repair-addonlist", Loc.Pick("正在备份并修复 addonlist.txt…", "Backing up and repairing addonlist.txt…"));
        AddonListRepairResult result;
        try
        {
            result = await Task.Run(() => AddonListRepairService.ApplyRepair(game, badDoc, plan, _workDirectory));
        }
        finally
        {
            EndBusy(ref lease);
        }

        if (!result.Succeeded)
        {
            if (!IsAccountCurrent()) MarkAccountStale();
            if (result.ErrorMessage is { } error) DiagnosticLogs.Add($"[addonlist] {error}");
            ShowLocalizedToast(result.ErrorMessage ?? "修复清单失败。", "Repair failed. Check the diagnostic log and refresh.", "warning");
            return;
        }

        Activity.Record(ActivityKind.Apply, Loc.Pick("备份并修复 addonlist.txt", "Backed up and repaired addonlist.txt"));
        var refreshed = await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false);
        if (!refreshed || !HasTrustedSnapshot || _baselineDocument is not { Problem: null } current ||
            current.Sha256 != result.NewSha256 || !plan.MatchesRepaired(current) ||
            !OperationTargetGuard.PathsEqual(_installation?.InstallRoot, game.InstallRoot) ||
            reviewedAccount != _accountStore?.DirectoryPath || !IsAccountCurrent())
        {
            MarkAccountStale();
            ShowLocalizedToast($"清单已写入，但未能核对刷新结果。请刷新后再继续。备份：{result.BackupPath}",
                $"List written, but refresh could not be verified. Refresh before continuing. Backup: {result.BackupPath}", "warning");
            return;
        }
        if (!CanReviewList()) return;
        ShowLocalizedToast(
            $"已修复 addonlist.txt，原文件已备份至：{result.BackupPath}",
            $"Repaired addonlist.txt. Backup saved to: {result.BackupPath}",
            "success");

        if (continueAccountReview && NeedsAccountReview)
            await ChooseAccountSettingsAsync(saveOnly: false);
    }

    private async Task ChooseAccountSettingsAsync(bool saveOnly)
    {
        if (IsBusy || IsGameRunning || IsLaunchPending)
        {
            ShowLocalizedToast("请先退出游戏并等待当前任务完成。", "Exit the game and wait for current tasks to finish.", "warning");
            return;
        }
        if (!IsAccountCurrent())
        {
            MarkAccountStale();
            if (saveOnly || !await LoadAndIndexInternalAsync(_manualRootOverride, skipPreFlush: false)) return;
        }
        if (!CanReviewList() || _accountState is not { } state || _installation is not { } game) return;
        if (_baselineDocument is null)
        {
            ShowLocalizedToast("尚未读取到游戏清单，请先刷新后重试。",
                "The add-on list has not been loaded yet. Refresh and retry.", "warning");
            return;
        }
        if (_baselineDocument is { Problem: not null })
        {
            await RepairAddonListInteractiveAsync(continueAccountReview: !saveOnly);
            return;
        }
        var baseline = _baselineDocument;

        var digest = _lastObservedDraftDigest;
        var hasSaved = state.HasSavedSwitches && !saveOnly;
        var edits = new List<(ModItemViewModel Mod, bool Enabled)>();
        if (!saveOnly)
        {
            var staged = CollectActiveStagedWorkshopIds(listedOnly: true);
            bool Desired(ModItemViewModel mod) => hasSaved && state.Switches.GetValueOrDefault(AccountSwitchKey(mod)) &&
                !(mod.IsWorkshop && mod.WorkshopId is { } id && staged.Contains(id));
            var bundled = EnabledBundleSources(draft: true);
            var keepBundle = state.IsCurrentOwner && bundled is not null &&
                _allMods.Where(m => IsBundleMember(m, bundled)).All(Desired);
            foreach (var mod in _allMods)
            {
                if (IsBundleOutput(mod))
                {
                    if (!keepBundle && mod.DraftEnabled && !mod.IsUnlisted) edits.Add((mod, false));
                    continue;
                }
                if (mod.IsModified || mod.IsUnlisted || HasMatchingPersonalChoice(mod)) continue;
                // Never turn a shared managed package on from an account record.
                if (IsSharedPatch(mod))
                {
                    if (mod.DiskEnabled && !state.IsCurrentOwner) edits.Add((mod, false));
                    continue;
                }
                if (!IsAccountSwitch(mod)) continue;
                var enabled = Desired(mod) && !(keepBundle && IsBundleMember(mod, bundled));
                if (enabled == mod.DiskEnabled || enabled && (mod.IsTextOnly || mod.Mod.IsBroken)) continue;
                edits.Add((mod, enabled));
            }
        }

        var detail = string.Join("\n", edits.Take(12).Select(e =>
            $"{(e.Enabled ? "+" : "−")}  {e.Mod.DisplayName}"));
        if (edits.Count > 12) detail += $"\n… +{edits.Count - 12}";
        var patch = _allMods.Any(m => m.DiskEnabled && IsSharedPatch(m));
        var stagePatchOff = edits.Any(e => IsSharedPatch(e.Mod));
        var stageBundleOff = edits.Any(e => IsBundleOutput(e.Mod));
        var turnOn = edits.Count(e => e.Enabled);
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = saveOnly ? SaveAccountLabel : ReviewAccountLabel,
            Message = AccountDetails + "\n\n" + (saveOnly
                ? Loc.Pick("只保存已写入磁盘的普通 MOD 开关，不含待应用草稿。", "Save ordinary switches from disk, excluding pending edits.")
                : Loc.Pick($"「{(hasSaved ? "载入本号草稿" : "从停用开始")}」将暂存启用 {turnOn} 项、停用 {edits.Count - turnOn} 项。保留已有个人草稿和未登记项。点击「应用到游戏」后才写入。",
                    $"{(hasSaved ? "Stage saved settings" : "Start disabled")} stages {turnOn} on and {edits.Count - turnOn} off. Personal edits and unlisted mods are kept. Nothing is written until you apply.")) +
                (stageBundleOff ? Loc.Pick("\n草稿将停用共享合包，按本账号选择使用原件。合包文件会保留。",
                    "\nThe draft disables the shared bundle and uses the selected originals. Bundle files are kept.") : "") +
                (stagePatchOff ? Loc.Pick("\n草稿包含停用共享覆盖补丁，不会删除补丁。", "\nThe draft disables the shared override without deleting it.")
                    : patch ? Loc.Pick("\n共享覆盖补丁已启用，请核对混搭效果。", "\nA shared override is enabled. Check its effects.") : ""),
            DetailText = detail.Length == 0 ? null : detail,
            PrimaryButtonText = saveOnly ? Loc.Pick("保存磁盘启停", "Save disk switches")
                : hasSaved ? Loc.Pick("载入本号草稿", "Stage saved settings") : Loc.Pick("沿用当前启停", "Keep disk switches"),
            SecondaryButtonText = saveOnly ? null : hasSaved ? Loc.Pick("仅沿用当前清单", "Keep disk list")
                : Loc.Pick("从停用开始", "Start disabled"),
            CancelButtonText = Loc.Pick("取消", "Cancel"), DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending
        });
        if (choice == ConfirmResult.Cancel || !ReferenceEquals(state, _accountState) ||
            !ReferenceEquals(game, _installation) || !ReferenceEquals(baseline, _baselineDocument) ||
            digest != _lastObservedDraftDigest || IsGameRunning || IsBusy || IsLaunchPending) return;
        var current = new AddonListReader().Read(game.AddonListPath);
        if (!IsAccountCurrent() || current.Sha256 != baseline.Sha256 || !current.HasSameSemantics(baseline))
        {
            MarkAccountStale();
            ShowLocalizedToast("账号或清单已变化，请刷新后重新核对。", "Account or list changed. Refresh and review again.", "warning");
            return;
        }
        var stage = !saveOnly && (hasSaved ? choice == ConfirmResult.Primary : choice == ConfirmResult.Secondary);
        if (stage && edits.Count > 0)
        {
            foreach (var edit in edits) edit.Mod.SetDraftSilent(edit.Enabled);
            RecalculatePending();
            if (_workspaceAutoSave.HasUnsavedChanges || !_workspaceAutoSave.IsPersistedConfirmed || _accountStale)
            {
                ShowLocalizedToast("草稿尚未保存，未切换清单归属。请先解决保存问题。",
                    "Draft not saved. Account assignment unchanged. Resolve the save issue first.", "warning");
                return;
            }
            ActiveSection = "Mods";
        }
        if (_workspaceAutoSave.HasUnsavedChanges)
        {
            ShowLocalizedToast("草稿尚未保存，请先刷新并核对工作区。", "Resolve the unsaved draft before continuing.", "warning");
            return;
        }
        if (!RecordAccount(state, rememberDisk: saveOnly || !hasSaved && !stage)) return;
        // Confirming ownership does not apply or discard the personal draft.
        ShowLocalizedToast(stage ? $"已暂存 {edits.Count} 项，核对后再应用。" : "已确认本账号配置，核对步骤未写入游戏文件。",
            stage ? $"Staged {edits.Count} changes. Review before applying." : "Account confirmed. The review step made no game file changes.", "info");
    }

    // Pre-account workspaces lack an owner. Never attach one just because the path matches.
    [RelayCommand]
    private async Task CopyPreviousWorkspaceAsync()
    {
        if (!HasPreviousWorkspace || !EnsureAccountCurrent() || IsBusy || IsGameRunning || IsLaunchPending ||
            IsReadOnlyMode || _installation is not { } game || _accountState is not { } state) return;
        var previous = new WorkspaceStateStore(Path.Combine(_workDirectory, "workspace_state.json"));
        var loaded = previous.LoadForInstallation(game.InstallRoot, allowAutoAttributeLegacy: false);
        var source = loaded.Snapshot;
        if (source is null || loaded.IsAllCorrupted || WorkspaceStateStore.ComputeContentDigest(source) == WorkspaceStateStore.EmptyContentDigest)
        {
            ShowLocalizedToast("没有可归属到此游戏目录的旧工作区。", "No previous workspace belongs to this installation.", "info");
            return;
        }
        var digest = _lastObservedDraftDigest;
        var decision = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = CopyLegacyLabel,
            Message = Loc.Pick($"旧工作区没有账号归属。将它的 {source.DraftOverrides.Count} 项草稿、忽略项和白名单复制到 {AccountBadge}。替换本号的工作区，保留旧文件，不写游戏清单。",
                $"The previous workspace has no account. Replace the workspace for {AccountBadge} with its {source.DraftOverrides.Count} draft changes, ignored items and exceptions? Original files and game settings stay intact."),
            PrimaryButtonText = Loc.Pick("确认复制", "Copy settings"),
            CancelButtonText = Loc.Pick("取消", "Cancel"), DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending
        });
        if (decision != ConfirmResult.Primary || IsBusy || IsGameRunning || IsLaunchPending ||
            !ReferenceEquals(game, _installation) || !ReferenceEquals(state, _accountState) ||
            digest != _lastObservedDraftDigest || !EnsureAccountCurrent()) return;
        var result = _workspaceAutoSave.SaveForInstallation(game.InstallRoot, source, explicitUserAction: true);
        if (!result.Succeeded)
        {
            ShowLocalizedToast("工作区未复制，请刷新后重试。", "Workspace not copied. Refresh and retry.", "warning");
            return;
        }
        await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: true);
    }
}
