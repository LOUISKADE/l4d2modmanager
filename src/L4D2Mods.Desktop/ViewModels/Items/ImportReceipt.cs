using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Packing;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>The committed result is not the post-install preview (which usually shows zero new copies).</summary>
public sealed record ImportReceipt(int CreatedFiles, int ReusedItems, int ConfigChanges, int UnresolvedItems,
    bool OrderApplied, int RulesApplied, int RulesSkipped, bool Committed, bool RolledBack,
    bool RequiresAttention, bool ConfigUndo, bool PendingCleanup)
{
    internal static ImportReceipt From(InstallResult result, MainViewModel.ShareV2ApplyOutcome? extra) => new(
        result.FilesCopied, result.ItemsReused, result.ConfigChanges, result.UnresolvedCount,
        extra?.OrderApplied ?? false, extra?.AppliedOverrideRuleCount ?? 0, extra?.SkippedOverrideRuleCount ?? 0,
        result.Success, result.RolledBack, result.UnresolvedCount > 0 || extra?.HasProblems == true || result.CleanupWarning is not null,
        !string.IsNullOrEmpty(extra?.OrderJournalPath ?? result.JournalPath), result.CleanupWarning is not null);

    public Tone Tone => !Committed ? Tone.Danger : RequiresAttention ? Tone.Pending : Tone.Ok;
    public string Title => !Committed
        ? RolledBack ? Loc.Pick("导入失败，已回滚", "Import rolled back") : Loc.Pick("导入未完成", "Import incomplete")
        : RequiresAttention ? Loc.Pick("上次导入仍有待处理项", "Last import needs attention") : Loc.Pick("上次导入结果", "Last import");

    public string Summary => Loc.Pick(
        $"新增 {CreatedFiles} 文件 · 复用 {ReusedItems} 项 · 启停 {ConfigChanges} 项 · 跳过 {UnresolvedItems} 项",
        $"{CreatedFiles} {(CreatedFiles == 1 ? "file" : "files")} added · {ReusedItems} reused · {ConfigChanges} {(ConfigChanges == 1 ? "setting" : "settings")} · {UnresolvedItems} skipped");

    public string Scope
    {
        get
        {
            if (!Committed) return RolledBack
                ? Loc.Pick("已撤回本轮库文件改动。", "The library changes were rolled back.")
                : Loc.Pick("请查看失败原因及未完成操作记录。", "Review the error and check unfinished operations.");
            var order = OrderApplied ? Loc.Pick("顺序已更新", "Order updated") : Loc.Pick("顺序未改", "Order unchanged");
            var result = Loc.Pick($"{order} · 规则应用 {RulesApplied} / 跳过 {RulesSkipped}", $"{order} · {RulesApplied} {(RulesApplied == 1 ? "rule" : "rules")} applied / {RulesSkipped} skipped");
            if (PendingCleanup) result += Loc.Pick(" · 备份待清理", " · Cleanup pending");
            if (ConfigUndo) result += Loc.Pick("。撤销仅恢复最近一次启停文件写入，不删除 MOD 或补丁。", ". Undo only restores the latest configuration write. Mods and patches remain.");
            return result;
        }
    }
}
