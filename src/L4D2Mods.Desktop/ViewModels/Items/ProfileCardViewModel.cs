namespace L4D2Mods.Desktop.ViewModels;

public sealed class ProfileCardViewModel
{
    public required L4D2Mods.Infrastructure.Profiles.ModProfile Profile { get; init; }
    public string? CoverPreviewPath { get; init; }
    public int DiffCountFromDisk { get; init; }
    public int EnableDiffCount { get; init; }
    public int DisableDiffCount { get; init; }
    public bool IsPendingTarget { get; init; }
    public string TopHighlights { get; init; } = string.Empty;

    public string Id => Profile.Id;
    public string Name => Profile.Name;
    public string Description => string.IsNullOrWhiteSpace(Profile.Description)
        ? (string.IsNullOrWhiteSpace(TopHighlights) ? "已保存的本地 MOD 配装方案" : TopHighlights)
        : Profile.Description!;

    public int EnabledCount => Profile.EnabledCount;
    public int TotalCount => Profile.TotalCount;

    public string RoleLabel => Profile.Role switch
    {
        "coop" => "好友开黑",
        "host" => "房主配置",
        _ => "个人游玩",
    };

    /// <summary>v3.0 方案角色语义色调。</summary>
    public Tone RoleTone => Profile.Role switch
    {
        "coop" => Tone.Patched,
        "host" => Tone.Danger,
        _ => Tone.Ok,
    };

    public bool IsActiveOnDisk => DiffCountFromDisk == 0;

    /// <summary>v3.0 磁盘差异语义色调。</summary>
    public Tone DiffTone => DiffCountFromDisk == 0 ? Tone.Ok : Tone.Pending;

    /// <summary>v3.0 首页方案卡紧凑差异文案（如 "+3 −5" 或 "当前生效"）。</summary>
    public string DiffCompactText
    {
        get
        {
            if (DiffCountFromDisk == 0)
            {
                return "当前生效";
            }

            if (EnableDiffCount > 0 && DisableDiffCount > 0)
            {
                return $"+{EnableDiffCount} −{DisableDiffCount}";
            }

            if (EnableDiffCount > 0)
            {
                return $"+{EnableDiffCount}";
            }

            if (DisableDiffCount > 0)
            {
                return $"−{DisableDiffCount}";
            }

            return $"差异 {DiffCountFromDisk}";
        }
    }

    public string DiffBadgeText => DiffCountFromDisk == 0 ? "当前正在使用" : $"需切换 {DiffCountFromDisk} 项";

    public string UpdatedText => $"更新于 {Profile.UpdatedUtc.ToLocalTime():MM-dd HH:mm}";
}
