using System.Collections.ObjectModel;
using L4D2Mods.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class PendingChangeEntry
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public required string Subtitle { get; init; }
    public required bool DesiredEnabled { get; init; }
    public required IRelayCommand RevertCommand { get; init; }

    public string ActionLabel => DesiredEnabled ? Loc.Pick("待启用", "Enable") : Loc.Pick("待停用", "Disable");
    public Tone ActionTone => Tone.Pending;
}

/// <summary>
/// v3.0 悬浮 Pending Dock「查看变更」展开清单 ViewModel（挂载于 <c>MainViewModel.PendingChanges</c>）。
/// 仅承载未提交的启停草稿条目，支持逐项撤销回到磁盘基线状态。
/// </summary>
public sealed partial class PendingChangeListViewModel : ObservableObject
{
    public ObservableCollection<PendingChangeEntry> Items { get; } = new();

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _headerText = Loc.Pick("暂无待应用变更", "No pending changes");

    public int Count => Items.Count;
    public bool HasItems => Items.Count > 0;

    public void Refresh(
        IEnumerable<ModItemViewModel> allMods,
        Action<string> revertModDraft,
        string? pendingProfileTitle = null)
    {
        ArgumentNullException.ThrowIfNull(allMods);
        ArgumentNullException.ThrowIfNull(revertModDraft);

        Items.Clear();
        var enableCount = 0;
        var disableCount = 0;

        foreach (var mod in allMods)
        {
            if (!mod.IsModified)
            {
                continue;
            }

            if (mod.DraftEnabled)
            {
                enableCount++;
            }
            else
            {
                disableCount++;
            }

            var key = mod.StableKey;
            Items.Add(new PendingChangeEntry
            {
                StableKey = key,
                DisplayName = mod.DisplayName,
                Subtitle = mod.EffectSubtitle,
                DesiredEnabled = mod.DraftEnabled,
                RevertCommand = new RelayCommand(() => revertModDraft(key)),
            });
        }

        if (Items.Count == 0)
        {
            IsExpanded = false;
            HeaderText = Loc.Pick("暂无待应用变更", "No pending changes");
        }
        else
        {
            var profilePrefix = string.IsNullOrWhiteSpace(pendingProfileTitle)
                ? string.Empty
                : $"{pendingProfileTitle} · ";
            HeaderText = profilePrefix + Loc.Pick($"启用 +{enableCount} · 停用 −{disableCount}（共 {Items.Count} 项）",
                $"Enable {enableCount} · Disable {disableCount} · Total {Items.Count}");
        }

        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasItems));
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (!HasItems)
        {
            IsExpanded = false;
            return;
        }

        IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    public void Collapse() => IsExpanded = false;
}
