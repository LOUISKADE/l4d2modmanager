using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>
/// 冲突混搭矩阵中的单个单元格（某「资源类别行 × 提供者 MOD 列」交叉点）。
/// 缺省类别显示占位符「—」且不可选；胜出 MOD 被标为待停用或源 VPK 缺失时显式提示「补丁副本仍生效」。
/// </summary>
public sealed partial class MixCellViewModel : ObservableObject
{
    public required string ProviderStableKey { get; init; }
    public required string ProviderDisplayName { get; init; }
    public required string CategoryTopLevel { get; init; }
    public required string CategoryLabel { get; init; }

    /// <summary>该列 MOD 不包含此类别文件时的占位格（显示「—」且不可选）。</summary>
    public bool IsPlaceholder { get; init; }

    public bool IsWinner { get; init; }
    public bool IsBlockedLogic { get; init; }
    public bool IsSourceDisabledDraft { get; init; }
    public bool IsMissingSourceVpk { get; init; }
    public bool IsProviderDisabledDraft { get; init; }
    public bool IsGameRunning { get; init; }

    [ObservableProperty] private bool _isApplying;
    [ObservableProperty] private bool _isQueued;

    public ICommand? SelectCommand { get; init; }

    /// <summary>
    /// 单元格是否允许点击设为胜出方：
    /// - 占位格、逻辑禁止混盖行、游戏运行中、已标为待停用的列（§6.7）、正在写入或排队中均不可选。
    /// </summary>
    public bool CanSelect =>
        !IsPlaceholder
        && !IsBlockedLogic
        && !IsGameRunning
        && !IsProviderDisabledDraft
        && !IsApplying
        && !IsQueued
        && SelectCommand is not null;

    public bool HasWarning => IsWinner && (IsSourceDisabledDraft || IsMissingSourceVpk);

    public string StatusText
    {
        get
        {
            if (IsPlaceholder) return "—";
            if (IsApplying) return Loc.Pick("写入补丁…", "Patching…");
            if (IsQueued) return Loc.Pick("排队稍候…", "Queued…");
            if (IsBlockedLogic) return Loc.Pick("逻辑禁止混盖", "Cannot mix logic");
            if (IsWinner && IsMissingSourceVpk) return Loc.Pick("已采用 · 源 VPK 已缺失（补丁副本仍生效）", "Winner · Source missing (patch active)");
            if (IsWinner && IsSourceDisabledDraft) return Loc.Pick("已采用 · 来源 MOD 待停用（补丁副本仍生效）", "Winner · Source disabled (patch active)");
            if (IsWinner) return Loc.Pick("已采用", "Selected Winner");
            if (IsProviderDisabledDraft) return Loc.Pick("来源 MOD 待停用", "Mod pending disable");
            return Loc.Pick("选用此项", "Pick Winner");
        }
    }

    public string CompactStatus => IsQueued || IsApplying ? StatusText
        : HasWarning ? Loc.Pick("来源异常", "Check source")
        : IsWinner ? Loc.Pick("已采用", "Selected")
        : IsProviderDisabledDraft ? Loc.Pick("待停用", "Disabled")
        : Loc.Pick("选用", "Use");
    public string AccessibleChoice => $"{CategoryLabel} · {ProviderDisplayName} · {StatusText}";

    public Tone CellTone
    {
        get
        {
            if (IsPlaceholder) return Tone.Neutral;
            if (IsBlockedLogic) return Tone.Danger;
            if (IsApplying || IsQueued) return Tone.Pending;
            if (IsWinner && (IsSourceDisabledDraft || IsMissingSourceVpk)) return Tone.Pending;
            if (IsWinner) return Tone.Patched;
            return Tone.Neutral;
        }
    }

    partial void OnIsApplyingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CompactStatus));
        OnPropertyChanged(nameof(AccessibleChoice));
        OnPropertyChanged(nameof(CellTone));
    }

    partial void OnIsQueuedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CompactStatus));
        OnPropertyChanged(nameof(AccessibleChoice));
        OnPropertyChanged(nameof(CellTone));
    }
}
