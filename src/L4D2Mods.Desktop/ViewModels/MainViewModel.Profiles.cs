using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Collections;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== PROFILES & MOD PICKER (F07 + v3.0 DRAFT-FIRST SWITCH) ====================
    public ObservableCollection<ModProfile> Profiles { get; } = new();
    public ObservableCollection<ProfileCardViewModel> ProfileCards { get; } = new();
    public BatchObservableCollection<ModItemViewModel> ProfilePickerMods { get; } = new();

    [ObservableProperty] private bool _isProfileEditorOpen;
    [ObservableProperty] private string _newProfileName = string.Empty;
    [ObservableProperty] private string _newProfileDescription = string.Empty;
    [ObservableProperty] private string _newProfileRole = "coop"; // coop | personal | host
    [ObservableProperty] private string _profilePickerSearch = string.Empty;
    [ObservableProperty] private string _profilePickerFilter = "All"; // All | Picked | Maps
    [ObservableProperty] private int _pickedModCount;
    [ObservableProperty] private string _pickedTotalSizeText = "0 MB";
    private ModProfile? _editingProfile;
    public string ProfileEditorTitle => _editingProfile?.Name is { } name
        ? Loc.Pick($"编辑方案「{name}」", $"Edit loadout · {name}")
        : Loc.Pick("新建配装方案", "Create loadout");

    // Only the initial suggestion follows the UI language. A manually entered name can
    // happen to equal that suggestion and still belongs to the user.
    private string? _exportPackName;
    public string ExportPackName
    {
        get => _exportPackName ?? Loc.Pick("我的联机方案", "My co-op loadout");
        set => SetProperty(ref _exportPackName, value);
    }
    [ObservableProperty] private string _shareSubTab = "Export"; // Export | Import

    // v3.0 方案切换走草稿状态（§6.10；B3）
    [ObservableProperty] private ModProfile? _pendingProfile;
    [ObservableProperty] private bool _pendingProfileDiverged;
    [ObservableProperty] private string? _activeProfileId;

    public bool HasPendingProfile => PendingProfile is not null;

    public string PendingProfileBannerText => PendingProfile is null
        ? string.Empty
        : PendingProfileDiverged
            ? Loc.Pick($"切换方案「{PendingProfile.Name}」（含手动调整）", $"Loadout “{PendingProfile.Name}” with manual edits")
            : Loc.Pick($"切换方案「{PendingProfile.Name}」", $"Loadout “{PendingProfile.Name}”");

    public bool HasNoProfiles => ProfileCards.Count == 0;
    public bool CanCreateLoadout => HasTrustedSnapshot && TotalModCount > 0;
    public bool ShowSavedLoadoutActions => CanCreateLoadout && !HasNoProfiles;
    public bool ShowFirstLoadout => HasInstallation && HasNoProfiles;
    public bool HasLibraryIssues => HasTrustedSnapshot && BrokenModCount > 0;
    public string LibraryIssueSummary
    {
        get
        {
            var textFiles = _allMods.Count(m => m.IsTextOnly && m.HasEffectiveProblem);
            if (textFiles > 0)
                return Loc.Pick($"{BrokenModCount} 项 MOD 需要核对。其中 {textFiles} 项是纯文本，游戏无法挂载。",
                    $"Review {BrokenModCount} mod(s). Text-only files that the game cannot mount: {textFiles}.");
            return Loc.Pick($"{BrokenModCount} 项 MOD 需要核对。请检查文件格式与分卷是否完整。",
                $"{BrokenModCount} {(BrokenModCount == 1 ? "mod needs" : "mods need")} review. Check file formats and missing volumes.");
        }
    }
    public string FirstLoadoutTitle => CanCreateLoadout ? Loc.Pick("保存第一套方案", "Save your first loadout")
        : !HasTrustedSnapshot ? Loc.Pick("等待可用的本机索引", "Waiting for the local index")
        : Loc.Pick("这个目录里还没有 MOD", "No mods here yet");
    public string FirstLoadoutHint => CanCreateLoadout
        ? Loc.Pick("把当前启用的组合保存下来。以后换地图或和朋友联机，随时可以预览差异再切回。",
            "Save the current selection so you can compare and restore it after changing maps or playing with friends.")
        : !HasTrustedSnapshot ? Loc.Pick("等另一个实例完成扫描后重试，或在诊断页核对目录。", "Retry when the other scan ends or check your folder in Diagnostics.")
        : Loc.Pick("在游戏中下载工坊内容，或将本地 VPK 放入 left4dead2\\addons 后刷新。", "Download Workshop files in the game or add local VPKs to left4dead2\\addons, then refresh.");
    public string FirstLoadoutActionText => CanCreateLoadout ? Loc.Pick("保存当前组合", "Save current selection") : Loc.Pick("重新扫描", "Rescan");
    public System.Windows.Input.ICommand FirstLoadoutAction => CanCreateLoadout ? QuickSnapshotCurrentProfileCommand : RefreshAllCommand;


    // ==================== HOME HERO & RAIL COMPUTED METRICS (v3.0 §4.1) ====================
    public string HeroProfileTitle
    {
        get
        {
            if (HasPendingChanges)
            {
                return PendingProfile is not null && !PendingProfileDiverged
                    ? PendingProfile.Name
                    : Loc.Pick("自定义草稿", "Custom draft");
            }
            if (!string.IsNullOrWhiteSpace(ActiveProfileId) && ProfileCards.Any(c => c.Id == ActiveProfileId && c.IsActiveOnDisk))
            {
                var matched = Profiles.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.Ordinal));
                if (matched is not null)
                {
                    return matched.Name;
                }
            }

            var diskActive = ProfileCards.FirstOrDefault(c => c.IsActiveOnDisk);
            if (diskActive is not null)
            {
                return diskActive.Name;
            }

            return HasInstallation
                ? Loc.Pick("当前自定义配置", "Custom Active Setup")
                : IsBusy ? Loc.Pick("正在查找游戏…", "Looking for the game…")
                : Loc.Pick("定位游戏目录", "Locate your game");
        }
    }

    public string HeroStatusSubtitle
    {
        get
        {
            if (!HasInstallation)
            {
                return Loc.Pick("请先在「插件与诊断」中选择 Left 4 Dead 2 游戏目录", "Select your Left 4 Dead 2 folder in Diagnostics");
            }

            if (HasPendingChanges)
            {
                return Loc.Pick($"草稿预览 · {PendingChangeCount} 项尚未应用", $"Draft preview · {PendingChangeCount} pending");
            }
            if (IsReadOnlyMode)
            {
                return Loc.Pick($"只读扫描模式 · 共 {TotalModCount} 项 MOD", $"Read-only index · {TotalModCount} mods");
            }

            if (LastAppliedUtc is { } applied)
            {
                return Loc.Pick($"当前生效 · 上次应用 {applied.ToLocalTime():HH:mm}", $"Active · Last applied {applied.ToLocalTime():HH:mm}");
            }

            return Loc.Pick($"当前生效 · 共 {TotalModCount} 项本地与工坊 MOD", $"Active · {TotalModCount} local & Workshop mods");
        }
    }

    public int InstalledPluginCount =>
        (IsVmtFixInstalled ? 1 : 0)
        + (IsCoopFastJoinInstalled ? 1 : 0)
        + (IsLocalStagingActive ? 1 : 0)
        + (IsVpkBundleActive ? 1 : 0);
    public int LobbyAllModCount => _allMods.Count(m => m.DraftEnabled && m.ScopeCode == LobbyScope.All);
    public bool HasOpenConflicts => ConflictPathCount > 0;

    public string EnabledComparison => HasPendingChanges
        ? $"{_allMods.Count(m => m.DiskEnabled)} → {EnabledModCount}"
        : EnabledModCount.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string EnabledComparisonCaption => HasPendingChanges
        ? Loc.Pick("磁盘 → 草稿", "On disk → draft") : Loc.Pick("已启用 MOD", "Enabled mods");
    public string ConflictBasisLabel => IsDraftConflictPreviewStale
        ? Loc.Pick("预检已过期", "Recheck draft")
        : IsDraftConflictPreview ? Loc.Pick("草稿预检", "Draft preview")
        : Loc.Pick("磁盘扫描", "On disk");
    public string ConflictCountCaption => Loc.Pick($"冲突路径 · {ConflictBasisLabel}", $"Paths · {ConflictBasisLabel}");

    private void NotifyHomeHeroPropertiesChanged()
    {
        OnPropertyChanged(nameof(CanCreateLoadout));
        OnPropertyChanged(nameof(ShowSavedLoadoutActions));
        OnPropertyChanged(nameof(ShowFirstLoadout));
        OnPropertyChanged(nameof(FirstLoadoutTitle));
        OnPropertyChanged(nameof(FirstLoadoutHint));
        OnPropertyChanged(nameof(FirstLoadoutActionText));
        OnPropertyChanged(nameof(FirstLoadoutAction));
        OnPropertyChanged(nameof(HasLibraryIssues));
        OnPropertyChanged(nameof(LibraryIssueSummary));
        OnPropertyChanged(nameof(EnabledComparison));
        OnPropertyChanged(nameof(EnabledComparisonCaption));
        OnPropertyChanged(nameof(ConflictCountCaption));
        OnPropertyChanged(nameof(HeroProfileTitle));
        OnPropertyChanged(nameof(HeroStatusSubtitle));
        OnPropertyChanged(nameof(InstalledPluginCount));
        OnPropertyChanged(nameof(IsCoopFastJoinPartial));
        OnPropertyChanged(nameof(LobbyAllModCount));
        OnPropertyChanged(nameof(HasOpenConflicts));
    }

    // The editor and export picker share row objects. Editing a loadout is a separate
    // session: restore the export selection, filter and query on both Save and Cancel.
    private sealed record PickerSnapshot(HashSet<string> Picked, string Query, string Filter);
    private PickerSnapshot? _beforeEditing;

    private void RememberSharePicker()
    {
        _beforeEditing ??= new PickerSnapshot(
            _allMods.Where(m => m.IsPickedForProfile).Select(m => m.StableKey).ToHashSet(StringComparer.Ordinal),
            ProfilePickerSearch, ProfilePickerFilter);
    }

    partial void OnIsProfileEditorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAnyModalOpen));
        if (value || _beforeEditing is not { } prior) return;
        _beforeEditing = null;
        _profilePickerSearchDebouncer.CancelPending();
        _suppressFilterRefresh = true;
        try
        {
            ProfilePickerSearch = prior.Query;
            ProfilePickerFilter = prior.Filter;
            foreach (var mod in _allMods) mod.SetPickedSilent(prior.Picked.Contains(mod.StableKey));
        }
        finally { _suppressFilterRefresh = false; }
        RecalculatePickedCount();
        ApplyProfilePickerFilter();
    }

    partial void OnPendingProfileChanged(ModProfile? value)
    {
        NotifyHomeHeroPropertiesChanged();
        OnPropertyChanged(nameof(HasPendingProfile));
        OnPropertyChanged(nameof(PendingProfileBannerText));
        OnPropertyChanged(nameof(PendingSummaryText));
    }

    partial void OnPendingProfileDivergedChanged(bool value)
    {
        NotifyHomeHeroPropertiesChanged();
        OnPropertyChanged(nameof(PendingProfileBannerText));
        OnPropertyChanged(nameof(PendingSummaryText));
    }

    partial void OnProfilePickerSearchChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _profilePickerSearchDebouncer.Schedule();
    }

    partial void OnProfilePickerFilterChanged(string value)
    {
        if (_suppressFilterRefresh) return;
        _profilePickerSearchDebouncer.CancelPending();
        ApplyProfilePickerFilter();
    }

    [RelayCommand] private void SetNewProfileRole(string role) => NewProfileRole = role;
    [RelayCommand] private void SetProfilePickerFilter(string filter) => ProfilePickerFilter = filter;
    [RelayCommand] private void SetShareSubTab(string tab) => ShareSubTab = tab;

    private void OnProfileDraftApplied()
    {
        NotifyDraftAppliedForShell();
        if (PendingProfile is not null)
        {
            ActiveProfileId = PendingProfileDiverged ? null : PendingProfile.Id;
            if (!PendingProfileDiverged) Activity.Record(ActivityKind.Profile, $"切换方案「{PendingProfile.Name}」");
            PendingProfile = null;
            PendingProfileDiverged = false;
        }

        RebuildProfileCards();
    }

    private void OnProfileDraftDiscarded()
    {
        PendingProfile = null;
        PendingProfileDiverged = false;
        RebuildProfileCards();
    }

    private HashSet<string> CollectActiveStagedWorkshopIds(bool listedOnly = false)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _allMods)
        {
            if (listedOnly && m.IsUnlisted) continue;
            if (L4D2Mods.Infrastructure.Optimization.LocalStagingService.TryExtractWorkshopId(m.AddonListKey) is { } wid)
            {
                ids.Add(wid);
            }
        }

        return ids;
    }

    private void UpdatePendingProfileDivergence()
    {
        if (PendingProfile is null)
        {
            PendingProfileDiverged = false;
            return;
        }

        var normalized = ProfileStateResolver.NormalizeStates(PendingProfile.States);
        var activeStaged = CollectActiveStagedWorkshopIds();
        var bundled = EnabledBundleSources(draft: true);
        var diverged = false;
        foreach (var m in _allMods)
        {
            if (string.IsNullOrWhiteSpace(m.AddonListKey) || m.IsSafehousePlugin)
            {
                continue;
            }

            var expected = ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged);
            if (m.NeedsListChoice || (m.DraftEnabled || IsBundleMember(m, bundled)) != expected)
            {
                diverged = true;
                break;
            }
        }

        PendingProfileDiverged = diverged;
    }

    private void LoadProfiles(bool surfaceWarningToast = false)
    {
        var loaded = _profilePersistence.LoadAll();
        _lastProfileLoadOutcome = loaded;

        Profiles.Clear();
        foreach (var p in loaded.Profiles)
        {
            Profiles.Add(p);
        }

        RebuildProfileCards();

        if (!string.IsNullOrWhiteSpace(loaded.DiagnosticLine)
            && (DiagnosticLogs.Count == 0 || !string.Equals(DiagnosticLogs[^1], loaded.DiagnosticLine, StringComparison.Ordinal)))
        {
            DiagnosticLogs.Add(loaded.DiagnosticLine);
        }

        if (surfaceWarningToast && !string.IsNullOrWhiteSpace(loaded.WarningMessage))
        {
            ShowToast(loaded.WarningMessage, loaded.IsAllCorrupted ? "error" : "warning");
        }
    }

    private void RebuildProfileCards()
    {
        ProfileCards.Clear();
        var stagedIds = CollectActiveStagedWorkshopIds();
        var bundled = EnabledBundleSources(draft: false);

        foreach (var p in Profiles)
        {
            var diff = 0;
            var enableDiff = 0;
            var disableDiff = 0;
            string? mapCover = null;
            string? fallbackCover = null;
            var highlights = new List<string>();
            var normalized = ProfileStateResolver.NormalizeStates(p.States);
            var activeStaged = stagedIds;

            foreach (var m in _allMods)
            {
                if (string.IsNullOrWhiteSpace(m.AddonListKey) || m.IsSafehousePlugin)
                {
                    continue;
                }

                var want = ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged);
                if (m.IsUnlisted || (m.DiskEnabled || IsBundleMember(m, bundled)) != want)
                {
                    diff++;
                    if (want) enableDiff++;
                    else disableDiff++;
                }

                if (want)
                {
                    if (fallbackCover is null && !string.IsNullOrWhiteSpace(m.PreviewPath))
                    {
                        fallbackCover = m.PreviewPath;
                    }

                    if (mapCover is null && m.Mod.HasMissions && !string.IsNullOrWhiteSpace(m.PreviewPath))
                    {
                        mapCover = m.PreviewPath;
                    }

                    if (m.Mod.HasMissions && highlights.Count < 2)
                    {
                        highlights.Add(Loc.Pick($"地图：{m.DisplayName}", $"Map · {m.DisplayName}"));
                    }
                }
            }

            ProfileCards.Add(new ProfileCardViewModel
            {
                Profile = p,
                CoverPreviewPath = mapCover ?? fallbackCover,
                HasDiskSnapshot = HasTrustedSnapshot && _allMods.Count > 0,
                MissingCount = ProfileStateResolver.CountMissingEnabled(_allMods.Select(m => m.AddonListKey), p.States),
                DiffCountFromDisk = diff,
                EnableDiffCount = enableDiff,
                DisableDiffCount = disableDiff,
                IsPendingTarget = PendingProfile is not null && string.Equals(PendingProfile.Id, p.Id, StringComparison.Ordinal),
                TopHighlights = highlights.Count > 0 ? string.Join(" · ", highlights) : string.Empty,
            });
        }

        OnPropertyChanged(nameof(ProfileCardColumns));
        OnPropertyChanged(nameof(HasNoProfiles));
        NotifyHomeHeroPropertiesChanged();
    }

    private void ApplyProfilePickerFilter()
    {
        var q = ProfilePickerSearch.Trim();
        var matches = new List<ModItemViewModel>();

        foreach (var m in _allMods)
        {
            if (m.IsSafehousePlugin) continue;
            if (ProfilePickerFilter == "Picked" && !m.IsPickedForProfile) continue;
            if (ProfilePickerFilter == "Maps" && !m.Mod.HasMissions) continue;

            if (!string.IsNullOrEmpty(q))
            {
                var hit = m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || m.EffectSubtitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || (m.WorkshopId?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
                if (!hit) continue;
            }

            matches.Add(m);
        }

        ProfilePickerMods.SyncWith(matches);
    }

    private void RecalculatePickedCount()
    {
        var picked = _allMods.Where(m => m.IsPickedForProfile).ToList();
        if (PickedModCount == picked.Count) NotifyExportSelectionSummary();
        else PickedModCount = picked.Count;
        if (ProfilePickerFilter == "Picked" && !_suppressFilterRefresh)
            ApplyProfilePickerFilter();
        var bytes = picked.Sum(m => m.Mod.TotalBytes);
        PickedTotalSizeText = bytes >= 1024L * 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB"
            : $"{bytes / 1024.0 / 1024.0:F1} MB";
    }

    [RelayCommand]
    private void PickCoopRequiredForProfile()
    {
        if (IsBusy) return;
        foreach (var m in _allMods)
        {
            var isCoopEssential = !m.IsSafehousePlugin && (
                m.ScopeCode == LobbyScope.All
                || m.ScopeCode == LobbyScope.Host
                || m.Mod.HasMissions || m.EffectAnalysis?.HasCampaignOrMapContent == true);
            m.SetPickedSilent(isCoopEssential);
        }

        RecalculatePickedCount();
        ShowLocalizedToast($"已自动勾选 {PickedModCount} 个联机必需/地图 MOD（跳过个人外观，预计 {PickedTotalSizeText}）。", $"Selected {PickedModCount} multiplayer or map mods · {PickedTotalSizeText}. Skipped personal cosmetics.", "info");
    }

    [RelayCommand]
    private void PickFromSavedProfile(ModProfile? profile)
    {
        if (IsBusy || profile is null) return;
        var normalized = ProfileStateResolver.NormalizeStates(profile.States);
        var activeStaged = CollectActiveStagedWorkshopIds();

        foreach (var m in _allMods)
        {
            var picked = !string.IsNullOrWhiteSpace(m.AddonListKey)
                         && !m.IsSafehousePlugin
                         && ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged);
            m.SetPickedSilent(picked);
        }

        ExportPackName = profile.Name;
        RecalculatePickedCount();
        ShowLocalizedToast($"已套用方案「{profile.Name}」的 {PickedModCount} 个 MOD（预计 {PickedTotalSizeText}）。", $"Selected {PickedModCount} mods from “{profile.Name}” · {PickedTotalSizeText}.", "info");
    }

    [RelayCommand]
    private void OpenNewProfileEditor()
    {
        if (IsBusy) return;
        RememberSharePicker();
        _editingProfile = null;
        NewProfileName = string.Empty;
        NewProfileDescription = string.Empty;
        NewProfileRole = "coop";
        OnPropertyChanged(nameof(ProfileEditorTitle));
        _suppressFilterRefresh = true;
        try
        {
            _profilePickerSearchDebouncer.CancelPending();
            ProfilePickerSearch = string.Empty;
            ProfilePickerFilter = "All";
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        PickFromCurrentEnabled();
        ApplyProfilePickerFilter();
        IsProfileEditorOpen = true;
    }

    [RelayCommand]
    private void QuickSnapshotCurrentProfile()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateReadOnlyView("保存当前配装方案");
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前尚无可信目录快照，无法保存方案。", "Refresh the library before saving a loadout.", "warning");
            return;
        }

        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var bundled = EnabledBundleSources(draft: true);
        foreach (var m in _allMods)
        {
            if (string.IsNullOrWhiteSpace(m.AddonListKey) || m.IsSafehousePlugin) continue;
            var key = ProfileStateResolver.CanonicalizeStorageKey(m.AddonListKey);
            states[key] = m.DraftEnabled || IsBundleMember(m, bundled) || states.GetValueOrDefault(key);
        }

        var name = Profiles.Count == 0 ? Loc.Pick("日常默认配置", "Default loadout") : Loc.Pick($"当前快照 {DateTime.Now:MM-dd HH:mm}", $"Snapshot {DateTime.Now:MM-dd HH:mm}");
        var profile = new ModProfile
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Description = Loc.Pick($"保存自当前启用的 {states.Values.Count(v => v)} 个 MOD", $"Saved with {states.Values.Count(v => v)} enabled mods"),
            Role = "personal",
            States = states,
        };

        var saveOutcome = _profilePersistence.TryUpsert(profile);
        if (!saveOutcome.Succeeded)
        {
            if (!string.IsNullOrWhiteSpace(saveOutcome.DiagnosticLine))
            {
                DiagnosticLogs.Add(saveOutcome.DiagnosticLine);
            }

            ShowOperationError("保存方案失败，已保留原文件未覆盖", "Could not save this loadout. The original file was kept.", saveOutcome.ErrorMessage);
            return;
        }

        LoadProfiles();
        Activity.Record(ActivityKind.Profile, $"创建快照方案「{profile.Name}」");
        ShowLocalizedToast($"已一键保存当前配置为方案「{profile.Name}」，随时可一键切回！", $"Saved current settings as “{profile.Name}”.", "success");
    }

    [RelayCommand]
    private void CloseProfileEditor()
    {
        IsProfileEditorOpen = false;
        _editingProfile = null;
    }

    [RelayCommand]
    private void PickFromCurrentEnabled()
    {
        if (IsBusy) return;
        var bundled = EnabledBundleSources(draft: true);
        foreach (var m in _allMods)
            m.SetPickedSilent(!m.IsSafehousePlugin && (m.DraftEnabled || IsBundleMember(m, bundled)));
        RecalculatePickedCount();
    }

    [RelayCommand]
    private void PickAllVisibleForProfile()
    {
        if (IsBusy) return;
        // C3：全选可见前强制冲刷搜索防抖，确保以最新搜索条件匹配的列表为准
        _profilePickerSearchDebouncer.FlushNow();
        foreach (var m in ProfilePickerMods) m.SetPickedSilent(true);
        RecalculatePickedCount();
    }

    [RelayCommand]
    private void ClearAllPickedForProfile()
    {
        if (IsBusy) return;
        // Clear is explicit. Drop even unavailable selections from this edit, never from the saved profile.
        if (_editingProfile is { } original)
            _editingProfile = original with { States = new Dictionary<string, bool>() };
        foreach (var m in _allMods) m.SetPickedSilent(false);
        RecalculatePickedCount();
    }

    [RelayCommand]
    private void EditProfileInPicker(ModProfile? profile)
    {
        if (IsBusy || profile is null) return;
        RememberSharePicker();
        _editingProfile = profile;
        NewProfileName = profile.Name;
        NewProfileDescription = profile.Description ?? string.Empty;
        NewProfileRole = profile.Role;
        OnPropertyChanged(nameof(ProfileEditorTitle));
        _suppressFilterRefresh = true;
        try
        {
            _profilePickerSearchDebouncer.CancelPending();
            ProfilePickerSearch = string.Empty;
            ProfilePickerFilter = "All";
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        var normalized = ProfileStateResolver.NormalizeStates(profile.States);
        var activeStaged = CollectActiveStagedWorkshopIds();

        foreach (var m in _allMods)
        {
            var picked = !string.IsNullOrWhiteSpace(m.AddonListKey)
                         && !m.IsSafehousePlugin
                         && ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged);
            m.SetPickedSilent(picked);
        }

        RecalculatePickedCount();
        ApplyProfilePickerFilter();
        IsProfileEditorOpen = true;
    }

    [RelayCommand]
    private void DuplicateProfile(ModProfile? profile)
    {
        if (IsBusy || profile is null) return;
        var copy = profile with
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = Loc.Pick($"{profile.Name} (副本)", $"{profile.Name} (copy)"),
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
        };
        var saveOutcome = _profilePersistence.TryUpsert(copy);
        if (!saveOutcome.Succeeded)
        {
            if (!string.IsNullOrWhiteSpace(saveOutcome.DiagnosticLine))
            {
                DiagnosticLogs.Add(saveOutcome.DiagnosticLine);
            }

            ShowOperationError("复制方案失败，已保留原文件未覆盖", "Could not duplicate this loadout. The original was kept.", saveOutcome.ErrorMessage);
            return;
        }

        LoadProfiles();
        Activity.Record(ActivityKind.Profile, $"复制方案「{copy.Name}」");
        ShowLocalizedToast($"已复制方案为「{copy.Name}」，可点击「编辑」微调。", $"Created “{copy.Name}”. Choose Edit to adjust it.", "success");
    }

    [RelayCommand]
    private void SavePickedAsProfile()
    {
        if (IsBusy) return;
        var guard = _targetGuard.ValidateReadOnlyView("保存配装方案");
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前尚无可信目录快照，无法保存方案。", "Refresh the library before saving a loadout.", "warning");
            return;
        }

        var name = NewProfileName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowLocalizedToast("请先输入方案名称（例如「周五战役开黑」或「纯净高清外观」）。", "Enter a name for this loadout first.", "warning");
            return;
        }

        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _allMods)
        {
            if (!string.IsNullOrWhiteSpace(m.AddonListKey) && !m.IsSafehousePlugin)
            {
                var storageKey = ProfileStateResolver.CanonicalizeStorageKey(m.AddonListKey);
                states[storageKey] = m.IsPickedForProfile || states.GetValueOrDefault(storageKey);
            }
        }

        // 编辑器只展示当前库。暂时缺失的 MOD 保留原选择，但同一工坊项的代理和原包以本次选择为准。
        if (_editingProfile is { } original)
        {
            var present = states.Keys.Select(AddonListDocument.Normalize).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, enabled) in original.States)
            {
                var canonical = AddonListDocument.Normalize(ProfileStateResolver.CanonicalizeStorageKey(key));
                if (!present.Contains(canonical)) states[key] = enabled;
            }
        }

        var profile = new ModProfile
        {
            Id = _editingProfile?.Id ?? Guid.NewGuid().ToString("N")[..12],
            CreatedUtc = _editingProfile?.CreatedUtc ?? DateTimeOffset.UtcNow,
            Name = name,
            Description = string.IsNullOrWhiteSpace(NewProfileDescription) ? null : NewProfileDescription.Trim(),
            Role = NewProfileRole,
            States = states,
        };

        var saveOutcome = _profilePersistence.TryUpsert(profile);
        if (!saveOutcome.Succeeded)
        {
            if (!string.IsNullOrWhiteSpace(saveOutcome.DiagnosticLine))
            {
                DiagnosticLogs.Add(saveOutcome.DiagnosticLine);
            }

            // 保留编辑弹窗与用户输入内容，绝不丢失未保存修改，也不覆盖已损坏原件
            ShowOperationError("保存方案失败，已保留原文件未覆盖", "Could not save this loadout. The original file was kept.", saveOutcome.ErrorMessage);
            return;
        }

        LoadProfiles();
        Activity.Record(ActivityKind.Profile, $"保存方案「{profile.Name}」", $"启用 {profile.EnabledCount} 项 MOD");
        _editingProfile = null;
        NewProfileName = string.Empty;
        NewProfileDescription = string.Empty;
        IsProfileEditorOpen = false;
        ShowLocalizedToast($"方案「{profile.Name}」已保存（包含 {profile.EnabledCount} 项启用 MOD）。", $"Saved “{profile.Name}” with {profile.EnabledCount} enabled mods.", "success");
    }

    /// <summary>
    /// v3.0 首页主动作：切换到此方案（仅生成草稿并在悬浮 Dock 确认，不跳转页面、不立即写盘；§6.10 B3）。
    /// </summary>
    private bool CanLoadProfile(ModProfile profile)
    {
        if (!CanChangeWorkspace()) return false;
        var missing = ProfileStateResolver.CountMissingEnabled(_allMods.Select(m => m.AddonListKey), profile.States);
        if (missing == 0) return true;
        ShowToast(Loc.Pick($"方案「{profile.Name}」缺少 {missing} 项 MOD。请先补齐，或编辑方案并清空后重新选择。已保留当前配置。",
            $"{profile.Name} needs {missing} missing mods. Install them or clear and reselect mods in the editor. Your settings are unchanged."), "warning");
        return false;
    }

    private async Task<bool> ReviewDraftReplacementAsync(ModProfile profile)
    {
        if (!CanLoadProfile(profile)) return false;
        if (!HasPendingChanges) return true;
        var states = ProfileStateResolver.NormalizeStates(profile.States);
        var staged = CollectActiveStagedWorkshopIds();
        var count = _allMods.Count(m => m.IsModified && !m.IsSafehousePlugin &&
            !string.IsNullOrWhiteSpace(m.AddonListKey) &&
            m.DraftEnabled != ProfileStateResolver.ResolveDesired(states, m.AddonListKey, staged));
        if (count == 0) return true;
        var game = _installation;
        var digest = _lastObservedDraftDigest;
        var decision = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("替换未应用的草稿？", "Replace pending changes?"),
            Message = Loc.Pick($"方案「{profile.Name}」会覆盖草稿中的 {count} 项选择。取消可保留现有草稿。",
                $"“{profile.Name}” would replace {count} choices in the draft. Cancel to keep the current draft."),
            PrimaryButtonText = Loc.Pick("替换并继续", "Replace and continue"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Pending, DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        return decision == ConfirmResult.Primary && ReferenceEquals(game, _installation) &&
            HasTrustedSnapshot && digest == _lastObservedDraftDigest && CanLoadProfile(profile);
    }

    [RelayCommand]
    private async Task SwitchProfileToDraftAsync(ModProfile? profile)
    {
        if (profile is null) return;

        var guard = _targetGuard.ValidateReadOnlyView("切换方案到草稿");
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前尚无可信目录快照，无法切换方案。", "Refresh this game folder before switching loadouts.", "warning");
            return;
        }

        if (!await ReviewDraftReplacementAsync(profile)) return;
        if (!ApplyProfileToDraftInternal(profile)) return;
        RebuildProfileCards();

        if (!HasPendingChanges)
        {
            ActiveProfileId = profile.Id;
            PendingProfile = null;
            RebuildProfileCards();
            ShowLocalizedToast($"当前游戏配置已经与「{profile.Name}」完全一致，无需重复写入。", $"The game already uses the settings from “{profile.Name}”.", "success");
            return;
        }

        if (IsGameRunning)
        {
            ShowWorkspaceOutcome($"已将「{profile.Name}」载入草稿（游戏运行中，退出游戏后在底部确认应用）",
                $"Loaded “{profile.Name}” as a draft. Exit the game before applying", "warning");
            return;
        }

        ShowWorkspaceOutcome(
            $"已将方案「{profile.Name}」载入草稿（启用 +{PendingEnableCount} / 停用 -{PendingDisableCount}）",
            $"Loaded “{profile.Name}” as a draft. Enable {PendingEnableCount} · Disable {PendingDisableCount}",
            "info", "在底部确认应用即可生效", "Choose Apply Changes to save it to the game.");
    }

    /// <summary>一键切换至此方案（保留既有 v2 契约命令，直接安全写入并保留快照）。</summary>
    [RelayCommand]
    private async Task ApplyProfileDirectlyAsync(ModProfile? profile)
    {
        if (profile is null) return;
        if (IsBusy)
        {
            ShowLocalizedToast("当前有扫描/写入操作正在进行，请稍候再切换方案。", "Wait for the current operation to finish before switching loadouts.", "warning");
            return;
        }

        var guard = _targetGuard.ValidateGameMutation("套用方案", requireBaselineMatch: true);
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许套用方案。", "Check the game folder and write access before applying this loadout.", "warning");
            return;
        }

        if (!await ReviewDraftReplacementAsync(profile)) return;
        if (!ApplyProfileToDraftInternal(profile)) return;

        if (!HasPendingChanges)
        {
            ActiveProfileId = profile.Id;
            PendingProfile = null;
            ShowLocalizedToast($"当前游戏配置已经与「{profile.Name}」完全一致，无需重复写入。", $"The game already uses the settings from “{profile.Name}”.", "success");
            return;
        }

        if (IsGameRunning)
        {
            ShowWorkspaceOutcome($"已将「{profile.Name}」载入草稿（游戏运行中，退出游戏后点击底部「应用更改」生效）",
                $"Loaded “{profile.Name}” as a draft. Exit the game before applying", "warning");
            return;
        }

        await ApplyDraftAsync();
    }

    /// <summary>一键选用此方案并直接启动 Left 4 Dead 2（保留为方案卡次级快捷入口）。</summary>
    [RelayCommand]
    private async Task PlayWithProfileAsync(ModProfile? profile)
    {
        if (profile is null || IsLaunchPending) return;
        if (IsBusy)
        {
            ShowLocalizedToast("当前有扫描/写入操作正在进行，请稍候再启动游戏。", "Wait for the current operation to finish before launching the game.", "warning");
            return;
        }

        if (IsGameRunning)
        {
            ShowToast(Loc.Pick("游戏已在运行。", "The game is already running."), "info");
            return;
        }
        var reviewedArguments = BuildGameLaunchArguments();
        var reviewedRoot = _installation?.InstallRoot;
        if (!CanLoadProfile(profile) || !await ReviewGameLaunchAsync(reviewedArguments, viaLoadout: true) ||
            !await ReviewDraftReplacementAsync(profile) || !await LaunchListStillCurrentAsync() ||
            reviewedArguments != BuildGameLaunchArguments()) return;
        var guard = _targetGuard.ValidateGameMutation("套用方案并启动游戏", requireBaselineMatch: true);
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前目录状态不允许套用方案。", "Check the game folder and write access before applying this loadout.", "warning");
            return;
        }

        if (!ApplyProfileToDraftInternal(profile)) return;

        if (HasPendingChanges)
        {
            if (!await TryApplyDraftAsync(forLaunch: true)) return;
        }
        else
        {
            ActiveProfileId = profile.Id;
            PendingProfile = null;
        }

        await RequestGameLaunchAsync(reviewedArguments, reviewedRoot);
    }

    [RelayCommand]
    private async Task LoadProfileToDraftAsync(ModProfile? profile)
    {
        if (profile is null) return;
        var guard = _targetGuard.ValidateReadOnlyView("载入方案到草稿");
        if (!guard.Allowed)
        {
            ShowLocalizedToast(guard.Reason ?? "当前尚无可信目录快照，无法载入方案。", "Refresh the library before loading this draft.", "warning");
            return;
        }

        if (!await ReviewDraftReplacementAsync(profile)) return;
        if (!ApplyProfileToDraftInternal(profile)) return;
        ActiveSection = "Mods";
        ShowWorkspaceOutcome($"已将方案「{profile.Name}」载入草稿（{PendingChangeCount} 项差异）",
            $"Loaded “{profile.Name}” as a draft with {PendingChangeCount} changes",
            "info", "确认后点底部「应用更改」", "Choose Apply Changes to save it to the game.");
    }

    private bool ApplyProfileToDraftInternal(ModProfile profile)
    {
        var normalized = ProfileStateResolver.NormalizeStates(profile.States);
        var activeStaged = CollectActiveStagedWorkshopIds();
        var proposed = new Dictionary<ModItemViewModel, bool>();
        var bundled = EnabledBundleSources(draft: true);
        // One bundle switch cannot represent a mixed selection. Use the
        // originals instead, without removing the shared files.
        var keepBundle = bundled is not null &&
            bundled.All(key => ProfileStateResolver.ResolveDesired(normalized, key, activeStaged));
        foreach (var m in _allMods)
        {
            if (IsBundleOutput(m) && m.DraftEnabled && !keepBundle) proposed[m] = false;
            if (string.IsNullOrWhiteSpace(m.AddonListKey) || m.IsSafehousePlugin) continue;
            proposed[m] = !(keepBundle && IsBundleMember(m, bundled)) &&
                ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged);
        }

        // Save first. A rejected loadout must never become the draft applied by a later click.
        var snapshot = BuildCurrentWorkspaceSnapshot(keepMatchingChoices: true, proposed);
        var result = PersistWorkspaceState(explicitUserAction: true, snapshot, proposed: true);
        if (!result.Succeeded || !_workspaceAutoSave.IsPersistedConfirmed)
        {
            ShowLocalizedToast("方案未载入，已保留原草稿。请检查工作区后重试。",
                "Loadout not loaded. Your draft was kept. Check the workspace and retry.", "warning");
            return false;
        }

        PendingProfile = profile;
        foreach (var (mod, enabled) in proposed) mod.SetDraftSilent(enabled, registerUnlisted: true);
        return TryRecalculatePending(snapshot);
    }

    [RelayCommand]
    private async Task DeleteProfileAsync(ModProfile? profile)
    {
        if (IsBusy || profile is null) return;
        var confirm = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("删除方案确认", "Delete loadout?"),
            Message = Loc.Pick($"确定要删除本地方案「{profile.Name}」吗？（不会删除任何 MOD 文件）",
                $"Delete the local loadout “{profile.Name}”? All mod files will be kept."),
            PrimaryButtonText = Loc.Pick("删除方案", "Delete loadout"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            Tone = Tone.Danger,
            IsDestructive = true,
            DefaultFocus = ConfirmDefaultFocus.Cancel,
        });
        if (confirm != ConfirmResult.Primary || IsBusy) return;

        var deleteOutcome = _profilePersistence.TryDelete(profile.Id);
        if (!deleteOutcome.Succeeded)
        {
            if (!string.IsNullOrWhiteSpace(deleteOutcome.DiagnosticLine))
            {
                DiagnosticLogs.Add(deleteOutcome.DiagnosticLine);
            }

            ShowOperationError("删除方案失败，已保留原文件未覆盖", "Could not delete this loadout. The original file was kept.", deleteOutcome.ErrorMessage);
            return;
        }

        if (PendingProfile is not null && string.Equals(PendingProfile.Id, profile.Id, StringComparison.Ordinal))
        {
            PendingProfile = null;
            PendingProfileDiverged = false;
        }

        LoadProfiles();
        Activity.Record(ActivityKind.Profile, $"删除方案「{profile.Name}」");
        ShowLocalizedToast($"已删除方案「{profile.Name}」。", $"Deleted “{profile.Name}”.", "info");
    }

    [RelayCommand]
    private async Task ExportSpecificProfileAsync(ModProfile? profile)
    {
        if (IsBusy || profile is null) return;
        var normalized = ProfileStateResolver.NormalizeStates(profile.States);
        var activeStaged = CollectActiveStagedWorkshopIds();

        var keys = _allMods
            .Where(m => !m.IsSafehousePlugin
                        && !string.IsNullOrWhiteSpace(m.AddonListKey)
                        && ProfileStateResolver.ResolveDesired(normalized, m.AddonListKey, activeStaged))
            .Select(m => m.StableKey)
            .ToHashSet(StringComparer.Ordinal);

        await ExportInternalAsync(keys, profile.Name);
    }
}
