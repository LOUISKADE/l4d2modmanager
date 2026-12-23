using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;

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
        Action onProfilePickChanged)
    {
        Mod = mod;
        ScopeInfo = scopeInfo;
        EffectAnalysis = effectAnalysis;
        WorkshopMeta = workshopMeta;
        ConflictPaths = conflictPaths;
        _onDraftChanged = onDraftChanged;
        _onProfilePickChanged = onProfilePickChanged;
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
            ? "[安全屋插件] 3D模型材质着色器无损修复补丁"
            : string.Equals(AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase)
                ? "[安全屋插件] 冲突无损优先覆盖补丁"
                : !string.IsNullOrWhiteSpace(WorkshopMeta?.Title)
                    ? WorkshopMeta!.Title!
                    : Mod.DisplayName;

    public bool HasWorkshopTitle => !string.IsNullOrWhiteSpace(WorkshopMeta?.Title);

    public string EffectSubtitle => EffectAnalysis?.EffectSubtitle
        ?? (HasProblem ? "VPK 读取异常，无法分析内容" : "正在分析内部资源…");

    public IReadOnlyList<ModTargetAnnotation> Annotations =>
        EffectAnalysis?.Annotations ?? Array.Empty<ModTargetAnnotation>();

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

    public bool IsWorkshop => Mod.Source == ModSource.Workshop;

    /// <summary>缓存后的远端更新标志（仅在构造与 <see cref="UpdateWorkshopMetadata"/> 时重算，避免列表绑定高频遍历 Members）。</summary>
    public bool HasRemoteUpdate => _hasRemoteUpdate;

    public string RemoteUpdateText => HasRemoteUpdate && WorkshopMeta?.TimeUpdatedUtc is DateTimeOffset remote
        ? $"工坊于 {remote.ToLocalTime():yyyy-MM-dd HH:mm} 更新（新于本机文件）"
        : string.Empty;

    public bool DiskEnabled { get; private set; }

    public bool IsUnlisted => Mod.Enabled is null;

    [ObservableProperty]
    private bool _draftEnabled;

    partial void OnDraftEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusTone));
        if (!_suppressNotification)
        {
            _onDraftChanged();
        }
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

    public bool IsModified => DraftEnabled != DiskEnabled;

    public string StatusLabel => IsModified
        ? (DraftEnabled ? "待启用" : "待停用")
        : (IsUnlisted ? "未列出" : (DiskEnabled ? "已启用" : "已停用"));

    /// <summary>v3.0 语义状态色调。</summary>
    public Tone StatusTone => IsModified
        ? Tone.Pending
        : (HasProblem ? Tone.Danger : (DiskEnabled ? Tone.Ok : Tone.Neutral));

    public string SourceText => Mod.Source == ModSource.Workshop
        ? "工坊"
        : (IsLocalStagedProxy ? "工坊(免热加载代理)" : "本地");

    public string ShapeText => Mod.Shape switch
    {
        ModPackageShape.SingleFile => "单文件 VPK",
        ModPackageShape.SplitVolume => $"物理拆卷 ({Mod.Members.Count} 卷)",
        ModPackageShape.CampaignParts => "战役分件",
        _ => "未知格式",
    };

    public string SizeText => FormatBytes(Mod.TotalBytes);

    public string EntryCountText => Mod.EntryCount > 0 ? $"{Mod.EntryCount} 项资源" : "-";

    public string SubtitleText => (IsWorkshop || (IsLocalStagedProxy && !string.IsNullOrWhiteSpace(Mod.WorkshopId)))
        ? $"#{Mod.WorkshopId}  ·  {SizeText}  ·  {EntryCountText}"
        : $"{Path.GetFileName(Mod.PrimaryPath ?? Mod.StableKey)}  ·  {SizeText}  ·  {EntryCountText}";

    public string ScopeCode => ScopeInfo?.Scope ?? string.Empty;

    public string ScopeText => ScopeInfo?.Scope switch
    {
        LobbyScope.All => "全员必需",
        LobbyScope.Host => "仅房主",
        LobbyScope.Personal => "个人外观",
        LobbyScope.Review => "待确认",
        _ => "未分析",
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

    public string ConflictBadgeText => ConflictCount > 0 ? $"冲突 {ConflictCount}" : string.Empty;

    public IReadOnlyList<CachedMember> Members => Mod.Members;

    public string DirectoryDigestShort => string.IsNullOrEmpty(Mod.DirectoryDigest)
        ? "无"
        : Mod.DirectoryDigest.Length > 16 ? Mod.DirectoryDigest[..16] + "…" : Mod.DirectoryDigest;

    public void SetDraftSilent(bool enabled)
    {
        _suppressNotification = true;
        try
        {
            DraftEnabled = enabled;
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

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
        return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
    }
}
