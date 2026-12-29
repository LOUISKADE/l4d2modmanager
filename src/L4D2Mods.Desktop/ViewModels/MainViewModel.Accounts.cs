using System.IO;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Environment;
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
        ? Loc.Pick("Steam 登录状态已变。已暂停写入和启动，请刷新后核对账号。", "Steam sign-in changed. Refresh before applying changes or launching.")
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
        OnPropertyChanged(nameof(NeedsAccountReview));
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
    private bool AcceptDraftEdit()
    {
        if (_indexFault is null)
        {
            if (_accountStore is null || IsAccountCurrent()) return true;
            MarkAccountStale();
        }
        else
        {
            var notice = DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null);
            ShowLocalizedToast(notice.Chinese, notice.English, "warning");
        }
        var saved = _workspaceAutoSave.CurrentBaseline.BaseSnapshot ?? new WorkspaceStateSnapshot();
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
        _accountStale = false;
        _accountSubscriptionCount = null;
        _unmatchedWorkshopCount = 0;
        _hasPreviousWorkspace = false;
        NotifyAccountContext();
    }

    private void PrepareAccountContext(GameDetectionResult detection, GameInstallation game)
    {
        // An injected, fixed detector can own its own workspace (demo / isolated harness).
        if (_readSessionAccount is null) return;
        _accountStale = false;
        _accountState = null;
        _pendingAccountChoices = null;
        _accountStore = new AccountWorkspaceStore(_workDirectory, detection.Account, game.InstallRoot);
        _workspaceStateStore = new WorkspaceStateStore(Path.Combine(_accountStore.DirectoryPath, "workspace_state.json"));
        _workspaceAutoSave = new WorkspaceAutoSaveCoordinator(_workspaceStateStore);
        _hasPreviousWorkspace = File.Exists(Path.Combine(_workDirectory, "workspace_state.json"));
        try { _accountState = _accountStore.Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogs.Add(Loc.Pick("账号配置读取失败，已保留旧文件。", "Unable to read account settings. Existing files were kept."));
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
        !string.IsNullOrWhiteSpace(mod.AddonListKey) && !mod.IsSafehousePlugin && !mod.IsLocalStagedProxy;
    private static bool IsSharedPatch(ModItemViewModel mod) =>
        string.Equals(mod.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase);

    private bool RecordAccount(AccountLibraryState expected, bool rememberDisk)
    {
        if (_accountStore is not { } store || !ReferenceEquals(expected, _accountState) || !IsAccountCurrent()) return false;
        try
        {
            if (rememberDisk)
            {
                var switches = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var mod in _allMods)
                {
                    if (!IsAccountSwitch(mod) || IsSharedPatch(mod)) continue;
                    // The game can drop a row without removing the VPK. A missing row
                    // supplies no new choice. Keep only this account's reviewed value.
                    if (!mod.IsUnlisted) switches.Add(mod.StableKey, mod.DiskEnabled);
                    else if (expected.Switches.TryGetValue(mod.StableKey, out var previous))
                        switches.Add(mod.StableKey, previous);
                }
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

    private bool RememberAppliedSwitches() => _accountState is not { IsCurrentOwner: true } state ||
        (_baselineDocument is { Problem: null } && RecordAccount(state, rememberDisk: true));

    [RelayCommand]
    private Task ReviewAccountAsync() => ChooseAccountSettingsAsync(saveOnly: false);

    [RelayCommand]
    private Task SaveAccountSwitchesAsync() => ChooseAccountSettingsAsync(saveOnly: true);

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
        if (_accountState is not { } state || _installation is not { } game ||
            _baselineDocument is not { Problem: null } baseline || !HasTrustedSnapshot || IsReadOnlyMode)
        {
            ShowLocalizedToast("请先刷新并确认清单可读。", "Refresh and verify that the add-on list is readable.", "warning");
            return;
        }

        var digest = _lastObservedDraftDigest;
        var hasSaved = state.HasSavedSwitches && !saveOnly;
        var edits = new List<(ModItemViewModel Mod, bool Enabled)>();
        if (!saveOnly)
        {
            foreach (var mod in _allMods)
            {
                if (mod.IsModified || mod.IsUnlisted || HasMatchingPersonalChoice(mod)) continue;
                // Never turn a shared managed package on from an account record.
                if (IsSharedPatch(mod))
                {
                    if (mod.DiskEnabled && !state.IsCurrentOwner) edits.Add((mod, false));
                    continue;
                }
                if (!IsAccountSwitch(mod)) continue;
                var enabled = hasSaved && state.Switches.GetValueOrDefault(mod.StableKey);
                if (enabled == mod.DiskEnabled || enabled && (mod.IsTextOnly || mod.Mod.IsBroken)) continue;
                edits.Add((mod, enabled));
            }
        }

        var detail = string.Join("\n", edits.Take(12).Select(e =>
            $"{(e.Enabled ? "+" : "−")}  {e.Mod.DisplayName}"));
        if (edits.Count > 12) detail += $"\n… +{edits.Count - 12}";
        var patch = _allMods.Any(m => m.DiskEnabled && IsSharedPatch(m));
        var stagePatchOff = edits.Any(e => IsSharedPatch(e.Mod));
        var turnOn = edits.Count(e => e.Enabled);
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = saveOnly ? SaveAccountLabel : ReviewAccountLabel,
            Message = AccountDetails + "\n\n" + (saveOnly
                ? Loc.Pick("只保存已写入磁盘的普通 MOD 开关，不含待应用草稿。", "Save ordinary switches from disk, excluding pending edits.")
                : Loc.Pick($"「{(hasSaved ? "载入本号草稿" : "从停用开始")}」将暂存启用 {turnOn} 项、停用 {edits.Count - turnOn} 项。保留已有草稿、未登记项和托管插件。点击「应用到游戏」后才写入。",
                    $"{(hasSaved ? "Stage saved settings" : "Start disabled")} stages {turnOn} on and {edits.Count - turnOn} off. Existing edits, unlisted items and managed plugins stay unchanged until you apply.")) +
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
        if (!IsAccountCurrent() || current.Sha256 != baseline.Sha256 || current.Exists != baseline.Exists || current.Problem is not null)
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
        ShowLocalizedToast(stage ? $"已暂存 {edits.Count} 项，核对后再应用。" : "已确认本账号配置，游戏文件未更改。",
            stage ? $"Staged {edits.Count} changes. Review before applying." : "Account settings confirmed. Game files were not changed.", "info");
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
