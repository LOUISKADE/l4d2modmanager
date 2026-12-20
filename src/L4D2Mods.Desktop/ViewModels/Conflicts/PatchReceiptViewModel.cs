using System.Windows.Input;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>
/// 冲突混搭矩阵下方的即时补丁写入回执（§6.7）。
/// 已直连 Batch B 真实 <c>ConflictOverrideService.RemoveRules</c>（G1），支持「撤销此项」与「清除全部补丁」。
/// </summary>
public sealed class PatchReceiptViewModel
{
    public required string SubjectTitle { get; init; }
    public required string CategoryLabel { get; init; }
    public required string WinnerDisplayName { get; init; }
    public required int BundledFileCount { get; init; }
    public required int ActiveRuleCount { get; init; }
    public required IReadOnlyList<string> RuleConflictPaths { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public ICommand? UndoRuleCommand { get; init; }
    public ICommand? ClearAllPatchesCommand { get; init; }

    public string Headline => $"已生效：{SubjectTitle} · {CategoryLabel} ← {WinnerDisplayName}";
    public string FileSummaryText => $"写入 {BundledFileCount} 个文件 · 当前补丁共 {ActiveRuleCount} 条规则";
    public bool HasWarnings => Warnings.Count > 0;
    public string WarningText => HasWarnings ? string.Join("；", Warnings) : string.Empty;
    public bool CanUndoRule => RuleConflictPaths.Count > 0 && UndoRuleCommand is not null;
    public Tone Tone => HasWarnings ? Tone.Pending : Tone.Patched;
}
