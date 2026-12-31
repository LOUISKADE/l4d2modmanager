using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

public enum PaletteItemKind
{
    Page = 0,
    Action = 1,
    Mod = 2,
}

public sealed record PaletteEntry
{
    public required string Id { get; init; }
    public required PaletteItemKind Kind { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public string? ShortcutHint { get; init; }
    public string SearchKeywords { get; init; } = string.Empty;
    public Tone Tone { get; init; } = Tone.Neutral;
    public required Action Execute { get; init; }

    public string KindLabel => Kind switch
    {
        PaletteItemKind.Page => Loc.Pick("页面", "Page"),
        PaletteItemKind.Action => Loc.Pick("操作", "Action"),
        _ => "MOD",
    };

    public bool HasShortcutHint => !string.IsNullOrWhiteSpace(ShortcutHint);
}

/// <summary>
/// v3.0 全局命令面板（<c>Ctrl+K</c>）ViewModel（挂载于 <c>MainViewModel.Palette</c>）。
/// 支持页面直达、常用动作与本地 MOD 瞬时检索；参与 <c>MainViewModel.IsAnyModalOpen</c> 与 Esc 链。
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private const int MaxDisplayedEntries = 40;
    private readonly List<PaletteEntry> _allEntries = new();

    public event Action? OpenStateChanged;

    public ObservableCollection<PaletteEntry> FilteredEntries { get; } = new();

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _query = string.Empty;
    [ObservableProperty] private PaletteEntry? _selectedEntry;

    public bool HasResults => FilteredEntries.Count > 0;

    partial void OnIsOpenChanged(bool value) => OpenStateChanged?.Invoke();

    partial void OnQueryChanged(string value) => ApplyFilter();

    public void Open(IEnumerable<PaletteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _allEntries.Clear();
        _allEntries.AddRange(entries);
        if (IsOpen)
        {
            // A language switch refreshes the entries while the user is still typing.
            var selected = SelectedEntry?.Id;
            ApplyFilter();
            SelectedEntry = FilteredEntries.FirstOrDefault(entry => entry.Id == selected) ?? SelectedEntry;
            return;
        }

        if (string.IsNullOrEmpty(Query))
        {
            ApplyFilter();
        }
        else
        {
            Query = string.Empty;
        }

        IsOpen = true;
    }

    [RelayCommand]
    public void Close()
    {
        if (IsOpen)
        {
            IsOpen = false;
            _allEntries.Clear();
            FilteredEntries.Clear();
            SelectedEntry = null;
            OnPropertyChanged(nameof(HasResults));
        }
    }

    [RelayCommand]
    public void ExecuteEntry(PaletteEntry? entry)
    {
        var target = entry ?? SelectedEntry;
        if (!IsOpen || target is null || !FilteredEntries.Contains(target))
        {
            return;
        }

        Close();
        target.Execute();
    }

    public void MoveSelection(int delta)
    {
        if (FilteredEntries.Count == 0)
        {
            SelectedEntry = null;
            return;
        }

        var idx = SelectedEntry is null ? -1 : FilteredEntries.IndexOf(SelectedEntry);
        var next = idx < 0
            ? (delta >= 0 ? 0 : FilteredEntries.Count - 1)
            : (idx + delta + FilteredEntries.Count) % FilteredEntries.Count;
        SelectedEntry = FilteredEntries[next];
    }

    private void ApplyFilter()
    {
        var q = Query.Trim();
        FilteredEntries.Clear();

        IEnumerable<PaletteEntry> matches;
        if (string.IsNullOrEmpty(q))
        {
            // 空查询优先展示页面与常用动作，再展示前若干项 MOD，保持首屏精炼
            matches = _allEntries
                .OrderBy(e => e.Kind == PaletteItemKind.Page ? 0 : (e.Kind == PaletteItemKind.Action ? 1 : 2))
                .Take(MaxDisplayedEntries);
        }
        else
        {
            matches = _allEntries
                .Where(e =>
                    e.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || e.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || e.SearchKeywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(e => (int)e.Kind)
                .Take(MaxDisplayedEntries);
        }

        foreach (var item in matches)
        {
            FilteredEntries.Add(item);
        }

        SelectedEntry = FilteredEntries.FirstOrDefault();
        OnPropertyChanged(nameof(HasResults));
    }
}
