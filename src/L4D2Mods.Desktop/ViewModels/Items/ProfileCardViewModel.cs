using L4D2Mods.Desktop.Services;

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
        ? (string.IsNullOrWhiteSpace(TopHighlights) ? Loc.Pick("已保存的本地 MOD 配装方案", "Saved local mod loadout") : TopHighlights)
        : Profile.Description!;

    public int EnabledCount => Profile.EnabledCount;
    public int TotalCount => Profile.TotalCount;

    public string RoleLabel => Profile.Role switch
    {
        "coop" => Loc.Pick("好友开黑", "Co-op"),
        "host" => Loc.Pick("房主配置", "Host"),
        _ => Loc.Pick("个人游玩", "Solo"),
    };

    /// <summary>v3.0 方案角色语义色调。</summary>
    public Tone RoleTone => Profile.Role switch
    {
        "coop" => Tone.Patched,
        "host" => Tone.Danger,
        _ => Tone.Ok,
    };

    public bool HasDiskSnapshot { get; init; } = true;
    public int MissingCount { get; init; }
    public bool IsActiveOnDisk => HasDiskSnapshot && MissingCount == 0 && DiffCountFromDisk == 0;

    /// <summary>v3.0 磁盘差异语义色调。</summary>
    public Tone DiffTone => !HasDiskSnapshot ? Tone.Neutral : IsActiveOnDisk ? Tone.Ok : Tone.Pending;

    /// <summary>v3.0 首页方案卡紧凑差异文案（如 "+3 −5" 或 "当前生效"）。</summary>
    public string DiffCompactText
    {
        get
        {
            if (!HasDiskSnapshot) return Loc.Pick("待扫描", "Not scanned");
            if (MissingCount > 0) return Loc.Pick($"缺少 {MissingCount} 项", $"{MissingCount} missing");
            if (DiffCountFromDisk == 0)
            {
                return Loc.Pick("当前生效", "Active");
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

            return Loc.Pick($"差异 {DiffCountFromDisk}", $"Diff {DiffCountFromDisk}");
        }
    }

    public string DiffBadgeText => !HasDiskSnapshot ? Loc.Pick("先完成扫描再核对差异", "Scan the library to compare changes")
        : MissingCount > 0 ? Loc.Pick($"本机缺少 {MissingCount} 项，请先核对来源", $"{MissingCount} mods missing locally")
        : DiffCountFromDisk == 0
        ? Loc.Pick("当前正在使用", "Active on disk")
        : Loc.Pick($"应用后启用 {EnableDiffCount} 项，停用 {DisableDiffCount} 项",
            $"Applying enables {EnableDiffCount} and disables {DisableDiffCount} mods");

    public string UpdatedText => Loc.Pick(
        $"更新于 {Profile.UpdatedUtc.ToLocalTime():MM-dd HH:mm}",
        $"Updated {Profile.UpdatedUtc.ToLocalTime():MM-dd HH:mm}");
}
