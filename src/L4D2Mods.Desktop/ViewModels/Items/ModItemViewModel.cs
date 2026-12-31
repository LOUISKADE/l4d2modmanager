using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class ModItemViewModel : ObservableObject
{
    private readonly Action _onDraftChanged;
    private readonly Action _onProfilePickChanged;
    private readonly DateTimeOffset _localLastWriteUtc;
    private bool _suppressNotification;
    private bool _hasRemoteUpdate;

    public ModItemViewModel(
        CachedMod mod,
        ScopeClassification? scopeInfo,
        ModEffectAnalysis? effectAnalysis,
        WorkshopItemMetadata? workshopMeta,
        IReadOnlyList<string> conflictPaths,
        Action onDraftChanged,
        Action onProfilePickChanged,
        bool isWhitelistedNonVpk = false)
    {
        Mod = mod;
        ScopeInfo = scopeInfo;
        EffectAnalysis = effectAnalysis;
        WorkshopMeta = workshopMeta;
        ConflictPaths = conflictPaths;
        _onDraftChanged = onDraftChanged;
        _onProfilePickChanged = onProfilePickChanged;
        _isPersistedInNonVpkWhitelist = isWhitelistedNonVpk;
        _localLastWriteUtc = mod.Members.Count > 0 ? mod.Members.Max(m => m.LastWriteUtc) : mod.IndexedUtc;
        _hasRemoteUpdate = ComputeHasRemoteUpdate(workshopMeta, _localLastWriteUtc);
        DiskEnabled = mod.Enabled == true;
        _draftEnabled = DiskEnabled;
        _isPickedForProfile = DiskEnabled;
    }

    public CachedMod Mod { get; }

    public ScopeClassification? ScopeInfo { get; private set; }

    public ModEffectAnalysis? EffectAnalysis { get; private set; }

    public WorkshopItemMetadata? WorkshopMeta { get; private set; }

    public IReadOnlyList<string> ConflictPaths { get; private set; }

    public string StableKey => Mod.StableKey;

    public bool IsSafehousePlugin => SafehousePluginService.IsManagedPluginFileName(AddonListKey);

    public bool IsLocalStagedProxy => LocalStagingService.IsStagedProxyFileName(AddonListKey);

    public string SafehousePluginBadgeText =>
        string.Equals(AddonListKey, SafehousePluginService.VmtFixPatchFileName, StringComparison.OrdinalIgnoreCase)
            ? "安全屋插件 · 着色器修复"
            : string.Equals(AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase)
                ? "安全屋插件 · 冲突覆盖补丁"
                : string.Empty;

    public string DisplayName =>
        string.Equals(AddonListKey, SafehousePluginService.VmtFixPatchFileName, StringComparison.OrdinalIgnoreCase)
            ? Loc.Pick("[安全屋插件] 3D模型材质着色器无损修复补丁", "[Safehouse] Model material shader repair")
            : string.Equals(AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase)
                ? Loc.Pick("[安全屋插件] 冲突无损优先覆盖补丁", "[Safehouse] Conflict override patch")
                : !string.IsNullOrWhiteSpace(WorkshopMeta?.Title)
                    ? WorkshopMeta!.Title!
                    : Mod.DisplayName;

    public bool HasWorkshopTitle => !string.IsNullOrWhiteSpace(WorkshopMeta?.Title);

    public string EffectSubtitle => IsTextOnly
        ? Loc.Pick("纯文本文件 · 无可挂载的 VPK 资源", "Text only · No mountable VPK assets")
        : EffectAnalysis is not null
        ? (Loc.IsEnglish && !string.IsNullOrWhiteSpace(EffectAnalysis.EffectSubtitleEn)
            ? EffectAnalysis.EffectSubtitleEn
            : EffectAnalysis.EffectSubtitle)
        : (IsWhitelistedNonVpk
            ? Loc.Pick(
                $"白名单非 VPK 分发包（{NonVpkFormatTag}，跳过 VPK 解析与冲突比对）",
                $"Whitelisted Non-VPK archive ({NonVpkFormatTag}, skipped by VPK/conflict scanner)")
            : IsNonVpkArchive
                ? Loc.Pick(
                    $"候选非 VPK 分发容器（{NonVpkFormatTag}，确认来源可信后可加入白名单）",
                    $"Candidate Non-VPK archive ({NonVpkFormatTag}, review source before whitelisting)")
                : (HasProblem
                    ? Loc.Pick("VPK 读取异常，无法分析内容", "Corrupt or unreadable VPK header")
                    : Loc.Pick("正在分析内部资源…", "Analyzing internal assets…")));

    public IReadOnlyList<ModTargetAnnotation> Annotations =>
        EffectAnalysis?.Annotations ?? Array.Empty<ModTargetAnnotation>();

    public IReadOnlyList<LocalizedModAnnotation> LocalizedAnnotations =>
        Annotations.Select(a => new LocalizedModAnnotation(
            Loc.IsEnglish && !string.IsNullOrWhiteSpace(a.TargetObjectEn) ? a.TargetObjectEn : a.TargetObject,
            Loc.IsEnglish && !string.IsNullOrWhiteSpace(a.EffectSummaryEn) ? a.EffectSummaryEn : a.EffectSummary,
            Loc.Pick($"{a.FileCount} 文件", $"{a.FileCount} file{(a.FileCount == 1 ? "" : "s")}")))
        .ToList();

    public bool HasAnnotations => Annotations.Count > 0;

    public string? DescriptionText => !string.IsNullOrWhiteSpace(WorkshopMeta?.Description)
        ? WorkshopMeta!.Description
        : EffectAnalysis?.ExtractedDescription;

    public bool HasDescription => !string.IsNullOrWhiteSpace(DescriptionText);

    public string? WorkshopId => Mod.WorkshopId;

    public string? AddonListKey => Mod.AddonListKey;

    public ModSource Source => Mod.Source;

    public string? PreviewPath => Mod.PreviewPath;

    public string? PrimaryPath => Mod.PrimaryPath;

    public string? Problem => Mod.Problem;

    public bool HasProblem => !string.IsNullOrWhiteSpace(Mod.Problem);

    public bool IsTextOnly => ArchiveHeaderSniffer.IsPlainText(Mod.Problem);
    public string FileIssueLabel => IsTextOnly ? Loc.Pick("纯文本", "Text only") : Loc.Get("Str.Lib.BadgeProblem");
    public Tone FileIssueTone => IsTextOnly ? Tone.Pending : Tone.Danger;

    public bool IsNonVpkArchive => ArchiveHeaderSniffer.TryParseNonVpkProblem(Mod.Problem, out _, out _);

    public string NonVpkFormatTag => ArchiveHeaderSniffer.TryParseNonVpkProblem(Mod.Problem, out var tag, out _)
        ? tag
        : string.Empty;

    public string CleanProblemText => IsTextOnly
        ? Loc.Pick($"文件大小 {Mod.TotalBytes} 字节。标为停用只会添加到草稿，原文件和订阅均保留。",
            $"{Mod.TotalBytes} bytes. Staging this item for disabling keeps the file and any subscription.")
        : ArchiveHeaderSniffer.TryParseNonVpkProblem(Mod.Problem, out _, out var detail)
        ? detail
        : (Mod.Problem ?? string.Empty);

    /// <summary>工作区持久化集合中是否记录了该 MOD 的白名单键（用于识别过期键并始终提供移除入口）。</summary>
    [ObservableProperty]
    private bool _isPersistedInNonVpkWhitelist;

    partial void OnIsPersistedInNonVpkWhitelistChanged(bool value)
    {
        NotifyNonVpkWhitelistPropertiesChanged();
    }

    /// <summary>
    /// R-02 作用域守卫：仅当该 MOD 当前仍为非 VPK 候选容器且位于持久化白名单中时才真正处于白名单豁免态；
    /// 一旦作者更新为正常可读 VPK 或变成真损坏 VPK，豁免立刻自动失效，绝不静默漏检或锁死退订。
    /// </summary>
    public bool IsWhitelistedNonVpk
    {
        get => IsPersistedInNonVpkWhitelist && IsNonVpkArchive;
        set => IsPersistedInNonVpkWhitelist = value;
    }

    /// <summary>曾加入白名单但当前文件已变为正常 VPK 或真坏包（界面保留显式移除过期键的入口）。</summary>
    public bool HasStaleNonVpkWhitelistKey => IsPersistedInNonVpkWhitelist && !IsNonVpkArchive;

    private void NotifyNonVpkWhitelistPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsWhitelistedNonVpk));
        OnPropertyChanged(nameof(HasStaleNonVpkWhitelistKey));
        OnPropertyChanged(nameof(HasEffectiveProblem));
        OnPropertyChanged(nameof(ShowDangerProblemBanner));
        OnPropertyChanged(nameof(ShowNonVpkInfoBanner));
        OnPropertyChanged(nameof(NonVpkWhitelistButtonText));
        OnPropertyChanged(nameof(NonVpkListBadgeText));
        OnPropertyChanged(nameof(NonVpkBannerTone));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(EffectSubtitle));
        OnPropertyChanged(nameof(CanUnsubscribeDirectly));
    }

    /// <summary>是否属于真正需要红标告警的问题包（白名单非 VPK 包与非损坏工坊分发包不再误报为损坏）。</summary>
    public bool HasEffectiveProblem => HasProblem && !IsWhitelistedNonVpk;

    public bool ShowDangerProblemBanner => HasProblem && !IsNonVpkArchive;
    public string ProblemGuidance
    {
        get
        {
            if (IsTextOnly)
                return IsWorkshop
                    ? Loc.Pick("这个 .vpk 文件实际是纯文本，游戏不能加载它。作者可能另有安装说明，请先查看工坊页。",
                        "This .vpk contains only text. The game cannot load it. Check the Workshop page for the author’s instructions.")
                    : Loc.Pick("这个 .vpk 文件实际是纯文本。请核对原始文件及安装说明。",
                        "This .vpk contains only text. Check the original file and installation instructions.");
            if (Mod.TotalBytes is >= 0 and < 64)
                return Loc.Pick($"文件只有 {Mod.TotalBytes} 字节，可能是占位内容。先核对来源和下载状态，再决定是否停用。",
                    $"Only {Mod.TotalBytes} bytes. This may be a placeholder. Review the source and download status before disabling it.");
            if (PrimaryPath?.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase) == true ||
                CleanProblemText.Contains("分卷", StringComparison.Ordinal))
                return Loc.Pick("核对同名的 _dir.vpk 和全部分卷是否在同一目录，再复核索引。",
                    "Check the directory VPK and its numbered volumes are together, then recheck the index.");
            return Loc.Pick("请先核对来源、文件是否下载完整和读取权限，再复核索引。",
                "Check the source, download status and file access, then recheck the index.");
        }
    }

    public bool ShowNonVpkInfoBanner => IsNonVpkArchive;

    public Tone NonVpkBannerTone => IsWhitelistedNonVpk ? Tone.Patched : Tone.Pending;

    public string NonVpkWhitelistButtonText => IsWhitelistedNonVpk
        ? Loc.Pick("移出白名单", "Remove from Whitelist")
        : Loc.Pick("加入非 VPK 白名单", "Add to Non-VPK Whitelist");

    public string NonVpkListBadgeText => IsWhitelistedNonVpk
        ? Loc.Pick("白名单", "Whitelisted")
        : Loc.Pick("非 VPK", "Non-VPK");

    public bool CanUnsubscribeDirectly => IsWorkshop && !string.IsNullOrWhiteSpace(WorkshopId) && !IsWhitelistedNonVpk && !IsTextOnly;

    public bool IsWorkshop => Mod.Source == ModSource.Workshop;

    /// <summary>缓存后的远端更新标志（仅在构造与 <see cref="UpdateWorkshopMetadata"/> 时重算，避免列表绑定高频遍历 Members）。</summary>
    public bool HasRemoteUpdate => _hasRemoteUpdate;

    public string RemoteUpdateText => HasRemoteUpdate && WorkshopMeta?.TimeUpdatedUtc is DateTimeOffset remote
        ? Loc.Pick(
            $"工坊于 {remote.ToLocalTime():yyyy-MM-dd HH:mm} 更新（新于本机文件）",
            $"Workshop updated {remote.ToLocalTime():yyyy-MM-dd HH:mm} (newer than local file)")
        : string.Empty;

    public bool DiskEnabled { get; private set; }

    public bool IsUnlisted => Mod.Enabled is null;

    // Missing and explicitly disabled both render an unchecked switch. Only an
    // explicit request to disable an unlisted file may create a new "0" row.
    private bool _explicitlyOff;
    public bool NeedsListChoice => IsUnlisted && !IsModified && !string.IsNullOrWhiteSpace(AddonListKey);

    [ObservableProperty]
    private bool _draftEnabled;

    partial void OnDraftEnabledChanged(bool value)
    {
        _explicitlyOff = false;
        NotifyDraftStatus();
        if (!_suppressNotification)
        {
            _onDraftChanged();
        }
    }

    private void NotifyDraftStatus()
    {
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(NeedsListChoice));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusTone));
    }

    [ObservableProperty]
    private bool _isPickedForProfile;

    partial void OnIsPickedForProfileChanged(bool value)
    {
        if (!_suppressNotification)
        {
            _onProfilePickChanged();
        }
    }

    public bool IsModified => _explicitlyOff || DraftEnabled != DiskEnabled;

    public string StatusLabel => IsModified
        ? (DraftEnabled ? Loc.Pick("待启用", "Pending On") : Loc.Pick("待停用", "Pending Off"))
        : IsTextOnly && DiskEnabled ? Loc.Pick("清单已开", "Listed on")
        : (IsWhitelistedNonVpk
            ? Loc.Pick("白名单分发包", "Whitelisted")
            : (IsUnlisted ? Loc.Pick("未列出", "Unlisted") : (DiskEnabled ? Loc.Pick("已启用", "Enabled") : Loc.Pick("已停用", "Disabled"))));

    /// <summary>v3.0 语义状态色调。</summary>
    public Tone StatusTone => IsModified
        ? Tone.Pending
        : (IsWhitelistedNonVpk
            ? Tone.Patched
            : (HasEffectiveProblem ? FileIssueTone : (DiskEnabled ? Tone.Ok : Tone.Neutral)));

    public string SourceText => Mod.Source == ModSource.Workshop
        ? Loc.Pick("工坊", "Workshop")
        : (IsLocalStagedProxy ? Loc.Pick("工坊(免热加载代理)", "Workshop (Local Proxy)") : Loc.Pick("本地", "Local"));

    public string ShapeText => IsTextOnly ? Loc.Pick("纯文本文件", "Text file") : Mod.Shape switch
    {
        ModPackageShape.SingleFile => Loc.Pick("单文件 VPK", "Single VPK"),
        ModPackageShape.SplitVolume => Loc.Pick($"物理拆卷 ({Mod.Members.Count} 卷)", $"Split Volume ({Mod.Members.Count} parts)"),
        ModPackageShape.CampaignParts => Loc.Pick("战役分件", "Campaign Parts"),
        _ => Loc.Pick("未知格式", "Unknown"),
    };

    public string SizeText => FormatBytes(Mod.TotalBytes);

    public string EntryCountText => Mod.EntryCount > 0 ? Loc.Pick($"{Mod.EntryCount} 项资源", $"{Mod.EntryCount} assets") : "-";

    public string SubtitleText => (IsWorkshop || IsLocalStagedProxy) && !string.IsNullOrWhiteSpace(WorkshopId)
        ? $"#{Mod.WorkshopId}  ·  {SizeText}  ·  {EntryCountText}"
        : $"{Path.GetFileName(Mod.PrimaryPath ?? Mod.StableKey)}  ·  {SizeText}  ·  {EntryCountText}";

    public string ScopeCode => ScopeInfo?.Scope ?? string.Empty;

    public string ScopeText => ScopeInfo?.Scope switch
    {
        LobbyScope.All => Loc.Pick("全员必需", "Lobby-All"),
        LobbyScope.Host => Loc.Pick("仅房主", "Host Only"),
        LobbyScope.Personal => Loc.Pick("个人外观", "Personal"),
        LobbyScope.Review => Loc.Pick("待确认", "Review"),
        _ => Loc.Pick("未分析", "Unanalyzed"),
    };

    /// <summary>
    /// v3.0 例外徽标原则（§4.6）：「个人外观」属于默认常态，紧凑列表行不渲染徽标；
    /// 仅「全员必需 / 仅房主 / 待确认」等例外作用范围渲染。
    /// </summary>
    public bool IsExceptionScopeBadge => ScopeInfo?.Scope is LobbyScope.All or LobbyScope.Host or LobbyScope.Review;

    /// <summary>v3.0 联机作用范围语义色调（「影响全员」= Neutral + 分享图标）。</summary>
    public Tone ScopeTone => ScopeInfo?.Scope switch
    {
        LobbyScope.All => Tone.Neutral,
        LobbyScope.Host => Tone.Patched,
        LobbyScope.Personal => Tone.Neutral,
        LobbyScope.Review => Tone.Pending,
        _ => Tone.Neutral,
    };

    public string ScopeReason => ScopeInfo?.Reason ?? "尚未分析此 MOD 的联机作用范围（仅启发式线索，非作者声明）。";

    public string ScopeJoinAction => ScopeInfo?.JoinAction ?? "-";

    public string ScopeHostAction => ScopeInfo?.HostAction ?? "-";

    public int ConflictCount => ConflictPaths.Count;

    public bool HasConflicts => ConflictCount > 0;

    public string ReviewConflictsText => Loc.Pick($"前往冲突混搭台处理 {ConflictCount} 处冲突",
        ConflictCount == 1 ? "Review 1 conflict" : $"Review {ConflictCount} conflicts");

    public string ConflictBadgeText => ConflictCount > 0 ? Loc.Pick($"冲突 {ConflictCount}", $"Conflicts {ConflictCount}") : string.Empty;

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(DirectoryDigestShort));
        OnPropertyChanged(nameof(ProblemGuidance));
        OnPropertyChanged(nameof(CleanProblemText));
        OnPropertyChanged(nameof(FileIssueLabel));
        OnPropertyChanged(nameof(EffectSubtitle));
        OnPropertyChanged(nameof(NonVpkWhitelistButtonText));
        OnPropertyChanged(nameof(NonVpkListBadgeText));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(ShapeText));
        OnPropertyChanged(nameof(EntryCountText));
        OnPropertyChanged(nameof(SubtitleText));
        OnPropertyChanged(nameof(ReviewConflictsText));
        OnPropertyChanged(nameof(ScopeText));
        OnPropertyChanged(nameof(ConflictBadgeText));
        OnPropertyChanged(nameof(RemoteUpdateText));
        OnPropertyChanged(nameof(LocalizedAnnotations));
    }

    public IReadOnlyList<CachedMember> Members => Mod.Members;

    public string DirectoryDigestShort => string.IsNullOrEmpty(Mod.DirectoryDigest)
        ? Loc.Pick("无", "None")
        : Mod.DirectoryDigest.Length > 16 ? Mod.DirectoryDigest[..16] + "…" : Mod.DirectoryDigest;

    public void SetDraftSilent(bool enabled, bool registerUnlisted = false)
    {
        _suppressNotification = true;
        try
        {
            DraftEnabled = enabled;
            var explicitOff = registerUnlisted && !enabled && IsUnlisted && !string.IsNullOrWhiteSpace(AddonListKey);
            if (_explicitlyOff != explicitOff)
            {
                _explicitlyOff = explicitOff;
                NotifyDraftStatus();
            }
        }
        finally
        {
            _suppressNotification = false;
        }
    }

    public void SetPickedSilent(bool picked)
    {
        _suppressNotification = true;
        try
        {
            IsPickedForProfile = picked;
        }
        finally
        {
            _suppressNotification = false;
        }
    }

    public void UpdateWorkshopMetadata(WorkshopItemMetadata? meta)
    {
        WorkshopMeta = meta;
        _hasRemoteUpdate = ComputeHasRemoteUpdate(meta, _localLastWriteUtc);
        OnPropertyChanged(nameof(WorkshopMeta));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(HasWorkshopTitle));
        OnPropertyChanged(nameof(DescriptionText));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(HasRemoteUpdate));
        OnPropertyChanged(nameof(RemoteUpdateText));
    }

    public void UpdateConflicts(IReadOnlyList<string> paths)
    {
        ConflictPaths = paths;
        OnPropertyChanged(nameof(ConflictPaths));
        OnPropertyChanged(nameof(ConflictCount));
        OnPropertyChanged(nameof(ReviewConflictsText));
        OnPropertyChanged(nameof(HasConflicts));
        OnPropertyChanged(nameof(ConflictBadgeText));
    }

    private static bool ComputeHasRemoteUpdate(WorkshopItemMetadata? meta, DateTimeOffset localLastWriteUtc)
    {
        if (meta?.TimeUpdatedUtc is not DateTimeOffset remote)
        {
            return false;
        }

        return remote > localLastWriteUtc.AddMinutes(5);
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
        return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
    }
}

public sealed record LocalizedModAnnotation(string DisplayTarget, string DisplaySummary, string DisplayFileCount);
