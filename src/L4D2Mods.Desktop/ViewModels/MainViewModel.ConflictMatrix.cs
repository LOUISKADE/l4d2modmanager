using System.IO;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Collections;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>
    /// 按 <see cref="ConflictSubjectKey"/>（G3 + 正则兜底）将过滤后的非无害冲突聚合为对象中心「混搭矩阵」行组。
    /// 保留 <see cref="BenignConflictCount"/> 底部折叠计数，不把 <c>sound.cache</c> 等无害项塞进矩阵。
    /// </summary>
    internal void RebuildConflictSubjects(bool allowReorder)
    {
        lock (_conflictUiSyncGate)
        {
            RebuildConflictSubjectsCore(allowReorder);
        }
    }

    /// <summary>R-07 线程安全辅助：在 <c>_conflictUiSyncGate</c> 锁内原子判定非空并重建矩阵，防止与后台重载竞态。</summary>
    internal void RebuildConflictSubjectsIfNonEmpty(bool allowReorder)
    {
        lock (_conflictUiSyncGate)
        {
            if (_allConflicts.Count > 0)
            {
                RebuildConflictSubjectsCore(allowReorder);
            }
        }
    }

    private void RebuildConflictSubjectsCore(bool allowReorder)
    {
        var prevSubjectKey = SelectedConflictSubject?.Key;
        var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);
        var missingSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var missingRules = RefreshMissingOverrideSourceStatus();
        foreach (var missingRule in missingRules)
        {
            if (string.IsNullOrWhiteSpace(missingRule.ConflictPath))
            {
                continue;
            }

            foreach (var p in missingRule.ConflictPath.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                missingSourcePaths.Add(ConflictGrouping.NormalizeEntryPath(p));
            }
        }

        var benignCount = 0;
        var subjectBuckets = new Dictionary<string, (ConflictSubjectKey Key, List<ConflictItemViewModel> Items)>(StringComparer.Ordinal);

        foreach (var item in FilteredConflicts)
        {
            // 显式勾选的重叠项需展示提供方，其余无害缓存和链式钩子继续折叠。
            var reviewOverlap = (ShowCampaignPartOverlaps && item.IsCampaignPartOverlap)
                || (ShowSameContentConflicts && item.SameContent && !item.EntryPaths.All(ConflictItemViewModel.IsBenignPath));
            if (item.IsBenign && !reviewOverlap)
            {
                benignCount++;
                continue;
            }

            var subjectKey = ConflictSubjectKey.Resolve(item);
            if (!subjectBuckets.TryGetValue(subjectKey.Key, out var bucket))
            {
                bucket = (subjectKey, new List<ConflictItemViewModel>());
                subjectBuckets[subjectKey.Key] = bucket;
            }

            bucket.Items.Add(item);
        }

        BenignConflictCount = benignCount;

        var builtSubjects = new List<ConflictSubjectViewModel>(subjectBuckets.Count);
        foreach (var (_, (subjectKey, items)) in subjectBuckets)
        {
            // 汇总该对象下所有竞争提供者（保持稳定顺序：按参与类别数降序，再按名称排序）
            var providerMap = new Dictionary<string, (ConflictProviderViewModel Sample, int RowCount)>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                foreach (var provider in item.Providers)
                {
                    if (providerMap.TryGetValue(provider.StableKey, out var existing))
                    {
                        providerMap[provider.StableKey] = (existing.Sample, existing.RowCount + 1);
                    }
                    else
                    {
                        providerMap[provider.StableKey] = (provider, 1);
                    }
                }
            }

            var orderedProviders = providerMap.Values
                .OrderByDescending(v => v.RowCount)
                .ThenBy(v => v.Sample.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.Sample.StableKey, StringComparer.Ordinal)
                .Select(v => v.Sample)
                .ToList();

            var rows = new List<ConflictCategoryRowViewModel>(items.Count);
            ConflictSubjectViewModel? subjectRef = null;

            var columns = orderedProviders.Select(p =>
            {
                modsByKey.TryGetValue(p.StableKey, out var modVm);
                var key = p.StableKey;
                return new ConflictProviderColumnViewModel
                {
                    StableKey = key,
                    DisplayName = modVm?.DisplayName ?? p.DisplayName,
                    PreviewPath = modVm?.PreviewPath ?? p.PreviewPath,
                    EffectSubtitle = modVm?.EffectSubtitle ?? p.EffectSubtitle,
                    ScopeText = modVm?.ScopeText ?? p.ScopeText,
                    ModTotalSizeText = modVm?.SizeText ?? p.ModTotalSizeText,
                    IsDraftEnabled = modVm?.DraftEnabled ?? p.IsCurrentlyEnabled,
                    ToggleDraftCommand = new RelayCommand(() => ToggleConflictProviderDraft(key)),
                    KeepOnlyCommand = new RelayCommand(() =>
                    {
                        if (subjectRef is not null)
                        {
                            KeepOnlyForSubject(subjectRef, key);
                        }
                    }),
                };
            }).ToList();

            var orderedItems = items
                .OrderBy(i => CategorySortWeight(i.TopLevel))
                .ThenBy(i => i.EntryPath, StringComparer.Ordinal)
                .ToList();

            foreach (var item in orderedItems)
            {
                var capturedItem = item;
                var providerByKey = item.Providers.ToDictionary(p => p.StableKey, StringComparer.Ordinal);
                var hasMissingSource = item.IsOverridden
                    && item.EntryPaths.Any(p => missingSourcePaths.Contains(ConflictGrouping.NormalizeEntryPath(p)));
                var hasDisabledWinner = item.IsOverridden
                    && !string.IsNullOrWhiteSpace(item.OverrideWinnerStableKey)
                    && modsByKey.TryGetValue(item.OverrideWinnerStableKey, out var winMod)
                    && !winMod.DraftEnabled;

                var cells = new List<MixCellViewModel>(columns.Count);
                foreach (var col in columns)
                {
                    var hasProvider = providerByKey.TryGetValue(col.StableKey, out var pVm);
                    if (!hasProvider)
                    {
                        cells.Add(new MixCellViewModel
                        {
                            ProviderStableKey = col.StableKey,
                            ProviderDisplayName = col.DisplayName,
                            CategoryTopLevel = item.TopLevel,
                            CategoryLabel = item.CategoryLabel,
                            IsPlaceholder = true,
                            IsGameRunning = IsGameRunning,
                        });
                        continue;
                    }

                    var isWinner = item.IsOverridden
                        && !string.IsNullOrWhiteSpace(item.OverrideWinnerStableKey)
                        && string.Equals(col.StableKey, item.OverrideWinnerStableKey, StringComparison.OrdinalIgnoreCase);
                    var isProviderDisabled = !col.IsDraftEnabled;
                    var capturedKey = col.StableKey;

                    cells.Add(new MixCellViewModel
                    {
                        ProviderStableKey = capturedKey,
                        ProviderDisplayName = col.DisplayName,
                        CategoryTopLevel = item.TopLevel,
                        CategoryLabel = item.CategoryLabel,
                        IsPlaceholder = false,
                        IsWinner = isWinner,
                        IsBlockedLogic = item.IsBlockedLogic,
                        IsSourceDisabledDraft = isWinner && isProviderDisabled,
                        IsMissingSourceVpk = isWinner && hasMissingSource,
                        IsProviderDisabledDraft = isProviderDisabled,
                        IsGameRunning = IsGameRunning,
                        SelectCommand = new AsyncRelayCommand(
                            () => RequestOverridePatchForAsync(capturedItem, capturedKey),
                            () => !item.IsBlockedLogic && !IsGameRunning && !isProviderDisabled),
                    });
                }

                rows.Add(new ConflictCategoryRowViewModel
                {
                    Conflict = capturedItem,
                    Cells = cells,
                    IsGameRunning = IsGameRunning,
                    BlockReasonText = capturedItem.IsBlockedLogic ? "脚本或地图逻辑冲突，只能保留一项。" : null,
                    HasDisabledWinnerWarning = hasDisabledWinner,
                    HasMissingSourceWarning = hasMissingSource,
                    UndoRuleCommand = capturedItem.IsOverridden
                        ? new AsyncRelayCommand(() => RemoveOverrideRuleAsync(capturedItem), () => !IsGameRunning && !IsBusy)
                        : null,
                    ToggleIgnoreCommand = new AsyncRelayCommand(() => ToggleIgnoreConflictItemAsync(capturedItem)),
                });
            }

            subjectRef = new ConflictSubjectViewModel
            {
                SubjectKey = subjectKey,
                Columns = columns,
                Rows = rows,
            };
            builtSubjects.Add(subjectRef);
        }

        // 排序策略（§6.7）：允许重排时按待处理优先级排序并记入粘性顺序；停留在冲突页期间维持原相对顺序不跳动
        if (allowReorder || _stickySubjectOrder.Count == 0)
        {
            builtSubjects.Sort((a, b) =>
            {
                var byResolved = a.IsAllResolved.CompareTo(b.IsAllResolved);
                if (byResolved != 0) return byResolved;
                var byOther = a.SubjectKey.IsFallbackOther.CompareTo(b.SubjectKey.IsFallbackOther);
                if (byOther != 0) return byOther;
                var byActionable = b.ActionableRowCount.CompareTo(a.ActionableRowCount);
                if (byActionable != 0) return byActionable;
                return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });
            _stickySubjectOrder.Clear();
            _stickySubjectOrder.AddRange(builtSubjects.Select(s => s.Key));
        }
        else
        {
            var orderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < _stickySubjectOrder.Count; i++)
            {
                orderIndex[_stickySubjectOrder[i]] = i;
            }

            builtSubjects.Sort((a, b) =>
            {
                var ia = orderIndex.TryGetValue(a.Key, out var idxA) ? idxA : int.MaxValue;
                var ib = orderIndex.TryGetValue(b.Key, out var idxB) ? idxB : int.MaxValue;
                if (ia != ib) return ia.CompareTo(ib);
                return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            foreach (var s in builtSubjects)
            {
                if (!orderIndex.ContainsKey(s.Key))
                {
                    _stickySubjectOrder.Add(s.Key);
                }
            }
        }

        ConflictSubjects.SyncWith(builtSubjects);
        RefreshFilteredConflictSubjects(refreshSnapshot: allowReorder || _stickyFilteredSubjectKeys.Count == 0, preferredSubjectKey: prevSubjectKey);
    }

    private static string ClassifySubjectBucket(ConflictSubjectViewModel subject)
    {
        if (subject.Rows.Count > 0 && subject.Rows.All(r => r.IsIgnored))
        {
            return "Ignored";
        }

        return subject.IsAllResolved ? "Resolved" : "Open";
    }

    private void RefreshFilteredConflictSubjects(bool refreshSnapshot, string? preferredSubjectKey = null)
    {
        lock (_conflictUiSyncGate)
        {
            RefreshFilteredConflictSubjectsCore(refreshSnapshot, preferredSubjectKey);
        }
    }

    private void RefreshFilteredConflictSubjectsCore(bool refreshSnapshot, string? preferredSubjectKey = null)
    {
        var openCount = 0;
        var resolvedCount = 0;
        var ignoredCount = 0;

        foreach (var s in ConflictSubjects)
        {
            switch (ClassifySubjectBucket(s))
            {
                case "Ignored":
                    ignoredCount++;
                    break;
                case "Resolved":
                    resolvedCount++;
                    break;
                default:
                    openCount++;
                    break;
            }
        }

        OpenConflictSubjectCount = openCount;
        ResolvedConflictSubjectCount = resolvedCount;
        IgnoredConflictSubjectCount = ignoredCount;

        // 初次切入且待处理为 0 但存在已定/已忽略对象时，不强行卡在空列表（除非用户显式选了该分栏）
        var activeBucket = ConflictSubjectFilter;
        if (refreshSnapshot)
        {
            _stickyFilteredSubjectKeys.Clear();
            foreach (var s in ConflictSubjects)
            {
                if (string.Equals(ClassifySubjectBucket(s), activeBucket, StringComparison.OrdinalIgnoreCase))
                {
                    _stickyFilteredSubjectKeys.Add(s.Key);
                }
            }
        }

        var visible = new List<ConflictSubjectViewModel>();
        foreach (var s in ConflictSubjects)
        {
            var matchesNow = string.Equals(ClassifySubjectBucket(s), activeBucket, StringComparison.OrdinalIgnoreCase);
            if (matchesNow || (!refreshSnapshot && _stickyFilteredSubjectKeys.Contains(s.Key)))
            {
                visible.Add(s);
            }
        }

        FilteredConflictSubjects.SyncWith(visible);
        OnPropertyChanged(nameof(HasFilteredConflictSubjects));

        var keyToKeep = preferredSubjectKey ?? SelectedConflictSubject?.Key;
        SelectedConflictSubject = (keyToKeep is not null ? FilteredConflictSubjects.FirstOrDefault(s => s.Key == keyToKeep) : null)
                                  ?? FilteredConflictSubjects.FirstOrDefault();
        RefreshConflictBannerPresentation();
        OnPropertyChanged(nameof(IsSelectedSubjectAllIgnored));
        OnPropertyChanged(nameof(SelectedSubjectIgnoreButtonText));
    }
}
