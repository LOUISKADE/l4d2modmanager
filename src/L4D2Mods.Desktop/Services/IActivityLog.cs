using System.Collections.ObjectModel;

namespace L4D2Mods.Desktop.Services;

/// <summary>首页「最近活动时间线」事件类别（v3.0 §6.10）。</summary>
public enum ActivityKind
{
    Apply = 0,
    Revert = 1,
    Patch = 2,
    PatchClear = 3,
    Import = 4,
    Export = 5,
    Unsubscribe = 6,
    Plugin = 7,
    Profile = 8,
}

/// <summary>单条最近活动记录（由 <c>ActivityLogService</c> 持久化至 <c>ui_activity.json</c>）。</summary>
public sealed record ActivityEntry
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public required ActivityKind Kind { get; init; }
    public required string Title { get; init; }
    public string? Detail { get; init; }

    /// <summary>点击活动项时可跳转的目标导航节（Home / Mods / Conflicts / Profiles / Diagnostics）。</summary>
    public string TargetSection => Kind switch
    {
        ActivityKind.Patch or ActivityKind.PatchClear => "Conflicts",
        ActivityKind.Import or ActivityKind.Export => "Profiles",
        ActivityKind.Plugin => "Diagnostics",
        ActivityKind.Profile => "Home",
        _ => "Mods",
    };
}

/// <summary>
/// 最近活动日志服务接缝（Phase 1 由 W3 提供接口与 <see cref="NullActivityLog"/>，
/// Phase 2b 由 W6 <c>ActivityLogService</c> 接管持久化实现）。
/// </summary>
public interface IActivityLog
{
    ReadOnlyObservableCollection<ActivityEntry> Items { get; }
    void Record(ActivityKind kind, string title, string? detail = null);
    void Clear();
}

public sealed class NullActivityLog : IActivityLog
{
    private readonly ObservableCollection<ActivityEntry> _items = new();

    public NullActivityLog()
    {
        Items = new ReadOnlyObservableCollection<ActivityEntry>(_items);
    }

    public ReadOnlyObservableCollection<ActivityEntry> Items { get; }

    public void Record(ActivityKind kind, string title, string? detail = null)
    {
        // 空实现：仅保留内存态零写入，供无持久化环境与单测使用
    }

    public void Clear()
    {
    }
}
