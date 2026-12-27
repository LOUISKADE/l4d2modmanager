namespace L4D2Mods.Infrastructure.Configuration;

/// <summary>三方合并对单个条目的裁决。</summary>
public enum MergeOutcome
{
    /// <summary>采用方案里的值。</summary>
    ApplyTarget = 0,

    /// <summary>磁盘上已经是目标值，不需要动。</summary>
    AlreadyMatches = 1,

    /// <summary>外部改动优先，保留磁盘现状。</summary>
    KeepExternal = 2,

    /// <summary>双方都改了且结果不同，需要玩家决定。</summary>
    Conflict = 3,
}

public sealed record MergeDecision
{
    public required string Key { get; init; }

    public bool? Baseline { get; init; }

    public bool? Current { get; init; }

    public required bool Desired { get; init; }

    public required MergeOutcome Outcome { get; init; }

    public string? Note { get; init; }

    public string Describe() => Outcome switch
    {
        MergeOutcome.ApplyTarget => $"采用方案：{Key} → {(Desired ? 1 : 0)}",
        MergeOutcome.AlreadyMatches => $"已是目标值：{Key} = {(Desired ? 1 : 0)}",
        MergeOutcome.KeepExternal => $"保留外部改动：{Key} 磁盘为 {(Current == true ? 1 : 0)}",
        _ => $"冲突：{Key} 基线 {(Baseline == true ? 1 : 0)}，磁盘 {(Current == true ? 1 : 0)}，方案 {(Desired ? 1 : 0)}",
    };
}

public sealed record MergePlan
{
    public required IReadOnlyList<MergeDecision> Decisions { get; init; }

    /// <summary>实际要写进文件的目标集合（已剔除冲突项）。</summary>
    public required IReadOnlyDictionary<string, bool> Effective { get; init; }

    /// <summary>没有基线，按纯差异处理。</summary>
    public bool BaselineMissing { get; init; }

    public int ConflictCount => Decisions.Count(d => d.Outcome == MergeOutcome.Conflict);

    public int ChangeCount => Decisions.Count(d => d.Outcome == MergeOutcome.ApplyTarget);

    public bool HasConflicts => ConflictCount > 0;
}

/// <summary>
/// addonlist.txt 的三方合并（规格第 6 节）。
///
/// 三方分别是：
/// - <paramref name="baseline"/>：管理器上次读到的状态（可能为 null，表示首次应用）；
/// - <paramref name="current"/>：**应用前重新读**的磁盘状态；
/// - <paramref name="desired"/>：玩家选择的方案。
///
/// 规则：
/// - 只有管理器改（磁盘 == 基线）→ 采用方案；
/// - 只有外部改（磁盘 ≠ 基线 且 磁盘 ≠ 方案）→ 保留磁盘，记为冲突；
/// - 双方改成同一值（磁盘 == 方案）→ 直接接受；
/// - 冲突时**默认保留磁盘**，不覆盖玩家在游戏里刚做的选择。
/// </summary>
public sealed class AddonListMerger
{
    public MergePlan Compute(
        AddonListDocument? baseline,
        AddonListDocument current,
        IReadOnlyDictionary<string, bool> desired)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(desired);
        var decisions = new List<MergeDecision>(desired.Count);
        var effective = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var (key, want) in desired)
        {
            var baselineValue = baseline?.Find(key)?.Enabled;
            var currentValue = current.Find(key)?.Enabled;

            var outcome = Decide(baselineValue, currentValue, want, baseline is null);

            switch (outcome)
            {
                case MergeOutcome.ApplyTarget:
                    effective[key] = want;
                    break;

                case MergeOutcome.AlreadyMatches:
                    effective[key] = want;
                    break;

                case MergeOutcome.KeepExternal:
                case MergeOutcome.Conflict:
                    // 外部删除了这一项 → 不写；外部改了 → 跟随外部
                    if (currentValue.HasValue)
                    {
                        effective[key] = currentValue.Value;
                    }

                    break;
            }

            decisions.Add(new MergeDecision
            {
                Key = key,
                Baseline = baselineValue,
                Current = currentValue,
                Desired = want,
                Outcome = outcome,
                Note = BuildNote(outcome, baseline is null),
            });
        }

        return new MergePlan
        {
            Decisions = decisions,
            Effective = effective,
            BaselineMissing = baseline is null,
        };
    }

    private static MergeOutcome Decide(bool? baselineValue, bool? currentValue, bool want, bool noBaseline)
    {
        if (noBaseline)
        {
            // 没有基线可比：磁盘现状即基线，按纯差异处理
            return currentValue == want ? MergeOutcome.AlreadyMatches : MergeOutcome.ApplyTarget;
        }

        if (currentValue == baselineValue)
        {
            // 外部没动过
            return currentValue == want ? MergeOutcome.AlreadyMatches : MergeOutcome.ApplyTarget;
        }

        // 外部动过
        if (currentValue == want)
        {
            return MergeOutcome.AlreadyMatches;
        }

        // 外部改了，方案也要改，但结果不同
        return currentValue.HasValue
            ? MergeOutcome.Conflict
            : MergeOutcome.KeepExternal;
    }

    private static string BuildNote(MergeOutcome outcome, bool noBaseline) => outcome switch
    {
        MergeOutcome.Conflict => "磁盘和方案改了同一项且结果不同；已保留磁盘，需玩家确认。",
        MergeOutcome.KeepExternal => "条目在磁盘上被删除；本次不重新加入。",
        _ when noBaseline => "没有历史基线，按磁盘现状做纯差异。",
        _ => "磁盘与基线一致，可以安全应用。",
    };
}
