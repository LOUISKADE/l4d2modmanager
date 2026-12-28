using L4D2Mods.Core.Mods;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record ModFilterCriteria
{
    public string SearchText { get; init; } = string.Empty;
    public string SourceFilter { get; init; } = "All";
    public string StatusFilter { get; init; } = "All";
    public string ScopeFilter { get; init; } = "All";
    public bool OnlyConflicts { get; init; }
    public bool OnlyHasUpdate { get; init; }
}

public readonly record struct ModFilterProjection(
    string StableKey,
    string DisplayName,
    string EffectSubtitle,
    string? WorkshopId,
    string? AddonListKey,
    ModSource Source,
    bool DraftEnabled,
    bool HasProblem,
    string ScopeCode,
    bool HasConflicts,
    bool HasRemoteUpdate,
    bool Unlisted = false);

public readonly record struct PendingDraftSummary(
    int EnabledCount,
    int PendingEnableCount,
    int PendingDisableCount,
    int PendingChangeCount);

public sealed record BatchDraftApplyResult
{
    public required int ChangedCount { get; init; }
    public required bool TargetEnabled { get; init; }
    public required IReadOnlyList<string> ChangedStableKeys { get; init; }
}

/// <summary>
/// 附加内容列表筛选、待应用统计与批量启停的纯逻辑引擎（与 Codex smoke 断言同源，供 Desktop 与正式单测共用）。
/// </summary>
public static class ModLibraryDraftEngine
{
    public static bool MatchesFilter(in ModFilterProjection mod, ModFilterCriteria criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        if (criteria.SourceFilter == "Workshop" && mod.Source != ModSource.Workshop) return false;
        if (criteria.SourceFilter == "Local" && mod.Source != ModSource.Local) return false;

        if (criteria.StatusFilter == "Enabled" && !mod.DraftEnabled) return false;
        if (criteria.StatusFilter == "Disabled" && (mod.DraftEnabled || mod.Unlisted)) return false;
        if (criteria.StatusFilter == "Broken" && !mod.HasProblem) return false;

        if (criteria.ScopeFilter != "All"
            && !string.Equals(mod.ScopeCode, criteria.ScopeFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (criteria.OnlyConflicts && !mod.HasConflicts) return false;
        if (criteria.OnlyHasUpdate && !mod.HasRemoteUpdate) return false;

        var query = criteria.SearchText.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            var matched = mod.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                          || mod.EffectSubtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                          || mod.StableKey.Contains(query, StringComparison.OrdinalIgnoreCase)
                          || (mod.WorkshopId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
                          || (mod.AddonListKey?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
            if (!matched) return false;
        }

        return true;
    }

    public static bool ShouldRefilterOnDraftChange(string statusFilter) =>
        statusFilter is "Enabled" or "Disabled";

    public static PendingDraftSummary ComputePending(IEnumerable<(bool DiskEnabled, bool DraftEnabled)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return CountChanges(items.Select(m => (m.DiskEnabled != m.DraftEnabled, m.DraftEnabled)));
    }

    public static PendingDraftSummary CountChanges(IEnumerable<(bool IsModified, bool DraftEnabled)> items)
    {
        var enabledCount = 0;
        var enables = 0;
        var disables = 0;

        foreach (var (isModified, draftEnabled) in items)
        {
            if (draftEnabled) enabledCount++;
            if (isModified)
            {
                if (draftEnabled) enables++;
                else disables++;
            }
        }

        return new PendingDraftSummary(enabledCount, enables, disables, enables + disables);
    }

    /// <summary>
    /// 批量设置当前筛选结果中的草稿启停状态，仅统计真正发生变化的条目。
    /// 先对快照遍历再由调用方统一刷新，避免迭代期间集合变更。
    /// </summary>
    public static BatchDraftApplyResult ApplyBatchDraft<T>(
        IReadOnlyList<T> filteredItems,
        bool targetEnabled,
        Func<T, bool?> getDraftEnabled,
        Action<T, bool> setDraftSilent,
        Func<T, string> getStableKey)
    {
        ArgumentNullException.ThrowIfNull(filteredItems);
        ArgumentNullException.ThrowIfNull(getDraftEnabled);
        ArgumentNullException.ThrowIfNull(setDraftSilent);
        ArgumentNullException.ThrowIfNull(getStableKey);

        var changed = new List<string>();
        foreach (var item in filteredItems)
        {
            if (getDraftEnabled(item) == targetEnabled)
            {
                continue;
            }

            setDraftSilent(item, targetEnabled);
            changed.Add(getStableKey(item));
        }

        return new BatchDraftApplyResult
        {
            ChangedCount = changed.Count,
            TargetEnabled = targetEnabled,
            ChangedStableKeys = changed,
        };
    }

    public static (string Message, string Severity) FormatBatchDraftToast(
        int changedCount,
        bool targetEnabled,
        string? saveSuffix,
        string saveSeverity)
    {
        var action = targetEnabled ? "启用" : "停用";
        if (changedCount == 0)
        {
            return ($"当前筛选中没有需要{action}的项。", "info");
        }

        if (saveSeverity is "error" or "warning" && !string.IsNullOrWhiteSpace(saveSuffix))
        {
            return ($"已将 {changedCount} 项设为{action}，{saveSuffix}", saveSeverity);
        }

        var suffix = string.IsNullOrWhiteSpace(saveSuffix) ? string.Empty : $"（{saveSuffix}）";
        return ($"已将 {changedCount} 项设为{action}{suffix}。", "info");
    }
}
