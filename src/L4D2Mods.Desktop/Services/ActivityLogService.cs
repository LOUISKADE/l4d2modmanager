using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 首页「最近活动时间线」持久化服务（§6.10）：
/// - 经由 <see cref="AppDataPaths.FilePath"/> 落盘至 <c>ui_activity.json</c>（便携模式自动随 <c>portable_data</c>）；
/// - 最多保留 50 条（最新在前，超出丢弃最旧）；
/// - 250 ms 防抖合并写入并复用 <see cref="AppDataPaths.AtomicWriteWithBackup"/>；
/// - 读写失败静默降级，绝不弹窗或阻断主流程。
/// </summary>
public sealed class ActivityLogService : IActivityLog, IDisposable
{
    public const string FileName = "ui_activity.json";
    public const int MaxEntries = 50;
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string? _explicitFilePath;
    private readonly Action<Action> _dispatchToUi;
    private readonly TimeSpan _debounceDelay;
    private readonly ObservableCollection<ActivityEntry> _items = new();
    private readonly object _persistGate = new();
    private readonly object _writeGate = new();
    private readonly System.Threading.Timer _debounceTimer;
    private List<ActivityEntry> _pendingSnapshot = new();
    private bool _hasPendingWrite;
    private bool _disposed;

    public ActivityLogService(
        string? filePath = null,
        Action<Action>? dispatchToUi = null,
        TimeSpan? debounceDelay = null)
    {
        _explicitFilePath = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
        _dispatchToUi = dispatchToUi ?? DefaultDispatch;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        Items = new ReadOnlyObservableCollection<ActivityEntry>(_items);
        _debounceTimer = new System.Threading.Timer(OnDebounceTimerElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        LoadFromDiskSilent();
    }

    public string ResolvedFilePath => _explicitFilePath ?? AppDataPaths.FilePath(FileName);

    public ReadOnlyObservableCollection<ActivityEntry> Items { get; }

    public void Record(ActivityKind kind, string title, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var entry = new ActivityEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = kind,
            Title = title.Trim(),
            Detail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
        };

        _dispatchToUi(() =>
        {
            _items.Insert(0, entry);
            while (_items.Count > MaxEntries)
            {
                _items.RemoveAt(_items.Count - 1);
            }

            SchedulePersist(_items.ToList());
        });
    }

    public void Clear()
    {
        _dispatchToUi(() =>
        {
            if (_items.Count == 0)
            {
                return;
            }

            _items.Clear();
            SchedulePersist(new List<ActivityEntry>());
        });
    }

    /// <summary>立即落盘任何防抖挂起的活动记录（供窗口退出与单测调用）。</summary>
    public void FlushNow()
    {
        // 先后到达的定时保存与退出保存不能倒序覆盖。
        lock (_writeGate) FlushCore();
    }

    private void FlushCore()
    {
        List<ActivityEntry>? toWrite = null;
        lock (_persistGate)
        {
            if (!_hasPendingWrite)
            {
                return;
            }

            _hasPendingWrite = false;
            toWrite = _pendingSnapshot;
            if (!_disposed)
            {
                _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        WriteSnapshotSilent(toWrite);
    }

    public void Dispose()
    {
        lock (_persistGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _debounceTimer.Dispose();
        FlushNow();
    }

    private static List<ActivityEntry>? ParseEntries(string json)
    {
        var entries = JsonSerializer.Deserialize<List<ActivityEntry>>(json, JsonOptions);
        return entries is not null && entries.All(e => e is not null && !string.IsNullOrWhiteSpace(e.Title))
            ? entries : null;
    }

    private void LoadFromDiskSilent()
    {
        try
        {
            var result = AppDataPaths.LoadJsonWithBackupFallback(ResolvedFilePath, ParseEntries);

            if (result.Value is null || result.Value.Count == 0)
            {
                return;
            }

            var ordered = result.Value
                .OrderByDescending(e => e.TimestampUtc)
                .Take(MaxEntries);

            foreach (var entry in ordered)
            {
                _items.Add(entry);
            }
        }
        catch
        {
            // 启动阶段活动记录损坏或不可读时静默降级为空列表，绝不阻塞启动
        }
    }

    private void SchedulePersist(List<ActivityEntry> snapshot)
    {
        lock (_persistGate)
        {
            if (_disposed)
            {
                return;
            }

            _pendingSnapshot = snapshot;
            _hasPendingWrite = true;
            if (_debounceDelay <= TimeSpan.Zero)
            {
                _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
            }
        }

        if (_debounceDelay <= TimeSpan.Zero)
        {
            FlushNow();
        }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        FlushNow();
    }

    private void WriteSnapshotSilent(List<ActivityEntry> snapshot)
    {
        try
        {
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            AppDataPaths.AtomicWriteWithBackup(ResolvedFilePath, json, maxRollingBackups: 3,
                validateExisting: text => ParseEntries(text) is not null);
        }
        catch
        {
            // 活动日志持久化失败静默降级，不弹窗不阻断主流程
        }
    }

    private static void DefaultDispatch(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
            return;
        }

        action();
    }
}
