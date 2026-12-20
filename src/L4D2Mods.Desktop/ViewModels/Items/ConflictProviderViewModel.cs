using CommunityToolkit.Mvvm.ComponentModel;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class ConflictProviderViewModel : ObservableObject
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public required string EffectSubtitle { get; init; }
    public string? PreviewPath { get; init; }
    public string? WorkshopId { get; init; }
    public required string ScopeText { get; init; }
    public required string ModTotalSizeText { get; init; }
    public required string CrcHex { get; init; }
    public required string EntrySizeText { get; init; }

    [ObservableProperty]
    private bool _isCurrentlyEnabled = true;

    public bool IsOverrideWinner { get; init; }
    public bool IsOverriddenByOther { get; init; }
    public int TotalCompetingCount { get; init; } = 2;
    public string ResourceCategoryLabel { get; init; } = "资源";

    public bool IsWorkshop => !string.IsNullOrWhiteSpace(WorkshopId);
    public string StateBadgeText => IsCurrentlyEnabled ? "当前启用中" : "已标为待停用";

    /// <summary>v3.0 语义状态色调。</summary>
    public Tone StateTone => IsCurrentlyEnabled ? Tone.Ok : Tone.Pending;

    public string ToggleDraftButtonText => IsCurrentlyEnabled ? "停用此项" : "恢复启用";

    public string KeepOnlyButtonText => TotalCompetingCount <= 2
        ? "只留这个（停用另 1 个）"
        : $"只留这个（停用其余 {TotalCompetingCount - 1} 个）";

    public string OverrideButtonText => IsOverrideWinner
        ? $"已优先此项「{ResourceCategoryLabel}」（点此重选）"
        : TotalCompetingCount <= 2
            ? $"仅用此项「{ResourceCategoryLabel}」（另 1 个保留）"
            : $"仅用此项「{ResourceCategoryLabel}」（其余 {TotalCompetingCount - 1} 个保留）";

    partial void OnIsCurrentlyEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateBadgeText));
        OnPropertyChanged(nameof(StateTone));
        OnPropertyChanged(nameof(ToggleDraftButtonText));
    }
}
