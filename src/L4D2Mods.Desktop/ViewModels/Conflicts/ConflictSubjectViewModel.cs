using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>混搭矩阵的一列（竞争同一对象的某一个 MOD）。</summary>
public sealed partial class ConflictProviderColumnViewModel : ObservableObject
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public string? PreviewPath { get; init; }
    public string EffectSubtitle { get; init; } = string.Empty;
    public string ScopeText { get; init; } = "-";
    public string ModTotalSizeText { get; init; } = "-";

    [ObservableProperty] private bool _isDraftEnabled = true;

    public ICommand? ToggleDraftCommand { get; init; }
    public ICommand? KeepOnlyCommand { get; init; }

    public string DraftStateText => IsDraftEnabled ? Loc.Pick("启用中", "Active") : Loc.Pick("待停用", "Disable");
    public Tone DraftStateTone => IsDraftEnabled ? Tone.Ok : Tone.Pending;

    partial void OnIsDraftEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(DraftStateText));
        OnPropertyChanged(nameof(DraftStateTone));
    }
}

/// <summary>混搭矩阵的一行（同一对象下的一个资源类别，如 3D 模型 / 贴图 / 音效 / 脚本）。</summary>
public sealed class ConflictCategoryRowViewModel
{
    public const string UndecidedGuidanceText = "未指定 · 由加载顺序决定";

    public required ConflictItemViewModel Conflict { get; init; }
    public required IReadOnlyList<MixCellViewModel> Cells { get; init; }
    public required bool IsGameRunning { get; init; }
    public string? BlockReasonText { get; init; }
    public string LocalizedBlockReasonText => Loc.IsEnglish
        ? "Logic/script files cannot be mixed — keep only one mod."
        : (string.IsNullOrWhiteSpace(BlockReasonText) ? "脚本/地图逻辑文件禁止强行混盖，请保留其一。" : BlockReasonText!);
    public bool HasDisabledWinnerWarning { get; init; }
    public bool HasMissingSourceWarning { get; init; }
    public ICommand? UndoRuleCommand { get; init; }
    public ICommand? ToggleIgnoreCommand { get; init; }

    public string ConflictKey => Conflict.ConflictKey;
    public string TopLevel => Conflict.TopLevel;
    public string CategoryLabel => Conflict.CategoryLabel;
    public int FileCount => Conflict.FileCount;
    public bool IsOverridden => Conflict.IsOverridden;
    public bool IsIgnored => Conflict.IsIgnored;
    public bool IsBlockedLogic => Conflict.IsBlockedLogic;
    public string? OverrideWinnerDisplayName => Conflict.OverrideWinnerDisplayName;

    public bool CanUndoRule => IsOverridden && !IsGameRunning && UndoRuleCommand is not null;

    public string CategoryIconKey => TopLevel.ToLowerInvariant() switch
    {
        "models" => "Icon.Cat.Model",
        "materials" or "particles" or "resource" => "Icon.Cat.Texture",
        "sound" => "Icon.Cat.Sound",
        "scripts" or "maps" or "missions" => "Icon.Cat.Script",
        _ => "Icon.Package",
    };

    public string StatusSummaryText
    {
        get
        {
            if (IsIgnored) return Loc.Pick("已忽略", "Ignored");
            if (Conflict.SameContent && !IsOverridden)
                return Loc.Pick("内容相同，无需指定", "Identical content · No choice needed");
            if (IsBlockedLogic) return string.IsNullOrWhiteSpace(BlockReasonText)
                ? Loc.Pick("逻辑/脚本文件禁止混盖，请保留其一", "Logic/script files cannot be mixed — keep one mod")
                : (Loc.IsEnglish ? "Logic/script files cannot be mixed — keep one mod." : BlockReasonText!);
            if (IsOverridden && HasMissingSourceWarning) return Loc.Pick($"已补丁（{OverrideWinnerDisplayName}）· 源 VPK 已缺失（副本仍生效）", $"Patched ({OverrideWinnerDisplayName}) · Source VPK missing");
            if (IsOverridden && HasDisabledWinnerWarning) return Loc.Pick($"已补丁（{OverrideWinnerDisplayName}）· 来源 MOD 待停用（副本仍生效）", $"Patched ({OverrideWinnerDisplayName}) · Source pending disable");
            if (IsOverridden) return Loc.Pick($"已补丁 · 采用「{OverrideWinnerDisplayName}」", $"Patched · Winner: {OverrideWinnerDisplayName}");
            return Loc.Pick(UndecidedGuidanceText, "Undecided · Game picks load-order winner");
        }
    }

    public Tone RowTone => IsIgnored || (Conflict.SameContent && !IsOverridden)
        ? Tone.Neutral
        : IsBlockedLogic
            ? Tone.Danger
            : IsOverridden
                ? ((HasDisabledWinnerWarning || HasMissingSourceWarning) ? Tone.Pending : Tone.Patched)
                : Tone.Pending;
}

/// <summary>
/// 冲突混搭矩阵的左侧「对象行组」与右侧「类别 × 提供者」矩阵 ViewModel（§6.7）。
/// </summary>
public sealed class ConflictSubjectViewModel
{
    public required ConflictSubjectKey SubjectKey { get; init; }
    public required IReadOnlyList<ConflictProviderColumnViewModel> Columns { get; init; }
    public required IReadOnlyList<ConflictCategoryRowViewModel> Rows { get; init; }

    public string Key => SubjectKey.Key;
    public string Title => Loc.IsEnglish
        ? L4D2Mods.Core.Mods.ModEffectAnalyzer.TranslateTargetToEnglish(SubjectKey.DisplayName)
        : SubjectKey.DisplayName;
    public int ColumnCount => Columns.Count;
    public bool NeedsHorizontalScroll => Columns.Count > 4;
    public int TotalRowCount => Rows.Count;
    public int PatchedRowCount => Rows.Count(r => r.IsOverridden);
    public int ActionableRowCount => Rows.Count(r => !r.IsOverridden && !r.IsIgnored);
    public bool HasDisabledWinnerWarning => Rows.Any(r => r.HasDisabledWinnerWarning);
    public bool HasMissingSourceWarning => Rows.Any(r => r.HasMissingSourceWarning);
    public bool HasBlockedLogicRow => Rows.Any(r => r.IsBlockedLogic);
    public bool IsAllResolved => ActionableRowCount == 0;

    public Tone SubjectTone => IsAllResolved
        ? (PatchedRowCount > 0
            ? ((HasDisabledWinnerWarning || HasMissingSourceWarning) ? Tone.Pending : Tone.Patched)
            : Tone.Neutral)
        : (HasBlockedLogicRow ? Tone.Danger : Tone.Pending);

    public string SubtitleText => Loc.Pick(
        $"{Columns.Count} 个 MOD · {Rows.Count} 类资源" +
        (ActionableRowCount > 0 ? $" · {ActionableRowCount} 项待决定" : (PatchedRowCount > 0 ? $" · {PatchedRowCount} 项已混搭" : " · 已处理")),
        $"{Columns.Count} mods · {Rows.Count} asset types" +
        (ActionableRowCount > 0 ? $" · {ActionableRowCount} undecided" : (PatchedRowCount > 0 ? $" · {PatchedRowCount} patched" : " · resolved")));

    /// <summary>底部「最终效果配方条」摘要文案。</summary>
    public string RecipeSummaryText
    {
        get
        {
            var segments = new List<string>(Rows.Count);
            foreach (var row in Rows)
            {
                if (row.IsIgnored)
                {
                    continue;
                }

                if (row.IsOverridden && !string.IsNullOrWhiteSpace(row.OverrideWinnerDisplayName))
                {
                    var warn = (row.HasDisabledWinnerWarning || row.HasMissingSourceWarning) ? " [源待核对]" : string.Empty;
                    segments.Add($"{row.CategoryLabel} ← {row.OverrideWinnerDisplayName}{warn}");
                }
                else if (row.IsBlockedLogic)
                {
                    segments.Add($"{row.CategoryLabel} ← 逻辑冲突（需二选一）");
                }
                else
                {
                    segments.Add($"{row.CategoryLabel} ← 未决");
                }
            }

            return segments.Count > 0
                ? string.Join("  ·  ", segments)
                : ConflictCategoryRowViewModel.UndecidedGuidanceText;
        }
    }
}
