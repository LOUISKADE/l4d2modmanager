using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace L4D2Mods.Core.Collections;

/// <summary>
/// 支持单次 Reset 批量替换的 <see cref="ObservableCollection{T}"/> 子类（完全兼容 WPF 绑定）。
/// 在常规单删/小幅增改时走原地 Remove/Move/Insert 保留选中项与滚动位置；
/// 仅在完全替换或超阈值大幅重排（如 1,000 项逆序/整批恢复）时原地更新底层列表并仅发 1 次 Reset，
/// 仍严格保留所有存活元素的同一对象引用。
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public BatchObservableCollection()
    {
    }

    public BatchObservableCollection(IEnumerable<T> collection)
        : base(collection)
    {
    }

    public void ReplaceAllInPlace(IReadOnlyList<T> desired)
    {
        ArgumentNullException.ThrowIfNull(desired);
        CheckReentrancy();

        Items.Clear();
        for (var i = 0; i < desired.Count; i++)
        {
            Items.Add(desired[i]);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// 把目标集合原地调整成期望序列，尽量只做 Remove/Move/Insert，
/// 避免搜索/筛选每输入一个字符就 Clear 整表导致选中项被 WPF 清掉、以及上千次集合通知。
/// </summary>
public static class ObservableCollectionSync
{
    public const int DefaultBulkResetThreshold = 64;

    public static void SyncWith<T>(this ObservableCollection<T> target, IReadOnlyList<T> desired) =>
        SyncWith(target, desired, DefaultBulkResetThreshold);

    public static void SyncWith<T>(
        this ObservableCollection<T> target,
        IReadOnlyList<T> desired,
        int bulkResetThreshold)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(desired);

        var comparer = EqualityComparer<T>.Default;

        // 1. O(N) 零分配无变化短路
        if (target.Count == desired.Count)
        {
            var identical = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!comparer.Equals(target[i], desired[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        // 2. 清空短路：单次 Clear 替代 N 次 RemoveAt
        if (desired.Count == 0)
        {
            if (target.Count > 0)
            {
                target.Clear();
            }

            return;
        }

        // 3. 空目标批量填充短路
        if (target.Count == 0)
        {
            if (target is BatchObservableCollection<T> emptyBatch && desired.Count > bulkResetThreshold)
            {
                emptyBatch.ReplaceAllInPlace(desired);
                return;
            }

            for (var i = 0; i < desired.Count; i++)
            {
                target.Add(desired[i]);
            }

            return;
        }

        var wanted = new HashSet<T>(desired, comparer);
        var survivingCount = 0;
        for (var i = 0; i < target.Count; i++)
        {
            if (wanted.Contains(target[i]))
            {
                survivingCount++;
            }
        }

        // 4. 完全无交集替换：不存在可保留的存活项引用
        if (survivingCount == 0)
        {
            if (target is BatchObservableCollection<T> disjointBatch)
            {
                disjointBatch.ReplaceAllInPlace(desired);
                return;
            }

            target.Clear();
            for (var i = 0; i < desired.Count; i++)
            {
                target.Add(desired[i]);
            }

            return;
        }

        // 5. BatchObservableCollection 大幅重排 / 大批量增删专门路径（保留存活对象引用，单次 Reset）
        if (target is BatchObservableCollection<T> batchTarget && bulkResetThreshold > 0)
        {
            var removals = target.Count - survivingCount;
            var insertions = Math.Max(0, desired.Count - survivingCount);
            var outOfOrder = EstimateOutOfOrderMoves(target, desired, wanted, comparer);
            var estimatedMutations = removals + insertions + outOfOrder;
            var scale = Math.Max(target.Count, desired.Count);

            if (estimatedMutations > bulkResetThreshold && estimatedMutations * 4 >= scale)
            {
                batchTarget.ReplaceAllInPlace(desired);
                return;
            }
        }

        // 6. 常规增量同步：严格保留对象引用、选择与滚动位置
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && comparer.Equals(target[i], desired[i]))
            {
                continue;
            }

            var existing = -1;
            // 尾元素优先探查：逆序等场景直接 O(1) 命中，消除 O(N^2) 线性扫描
            var lastIdx = target.Count - 1;
            if (lastIdx > i && comparer.Equals(target[lastIdx], desired[i]))
            {
                existing = lastIdx;
            }
            else
            {
                for (var j = i + 1; j < lastIdx; j++)
                {
                    if (comparer.Equals(target[j], desired[i]))
                    {
                        existing = j;
                        break;
                    }
                }
            }

            if (existing >= 0)
            {
                target.Move(existing, i);
            }
            else
            {
                target.Insert(i, desired[i]);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static int EstimateOutOfOrderMoves<T>(
        ObservableCollection<T> target,
        IReadOnlyList<T> desired,
        HashSet<T> wanted,
        EqualityComparer<T> comparer)
    {
        var keyComparer = new RankKeyComparer<T>(comparer);
        var desiredRank = new Dictionary<RankKey<T>, int>(desired.Count, keyComparer);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredRank.TryAdd(new RankKey<T>(desired[i]), i);
        }

        var maxRankSeen = -1;
        var outOfOrder = 0;
        for (var i = 0; i < target.Count; i++)
        {
            var item = target[i];
            if (!wanted.Contains(item) || !desiredRank.TryGetValue(new RankKey<T>(item), out var rank))
            {
                continue;
            }

            if (rank < maxRankSeen)
            {
                outOfOrder++;
            }
            else
            {
                maxRankSeen = rank;
            }
        }

        return outOfOrder;
    }

    private readonly struct RankKey<T>(T value)
    {
        public readonly T Value = value;
    }

    private sealed class RankKeyComparer<T>(EqualityComparer<T> inner) : IEqualityComparer<RankKey<T>>
    {
        public bool Equals(RankKey<T> x, RankKey<T> y) => inner.Equals(x.Value, y.Value);

        public int GetHashCode(RankKey<T> obj) => obj.Value is null ? 0 : inner.GetHashCode(obj.Value);
    }
}
