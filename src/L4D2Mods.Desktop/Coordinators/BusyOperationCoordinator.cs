namespace L4D2Mods.Desktop.Coordinators;

public readonly record struct BusyLease(long Token, string Category);

/// <summary>
/// 单调令牌忙碌状态协调器：
/// 每个异步操作持有独立 BusyLease；取消或丢弃旧任务时，旧任务 finally 仅释放自己的令牌，
/// 绝不会清除已接管的新任务的 IsBusy 与 BusyMessage。
/// </summary>
public sealed class BusyOperationCoordinator
{
    private readonly object _gate = new();
    private readonly Dictionary<long, (string Category, string Message)> _active = new();
    private readonly Action<bool, string>? _onStateChanged;
    private long _nextToken;

    public BusyOperationCoordinator(Action<bool, string>? onStateChanged = null)
    {
        _onStateChanged = onStateChanged;
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _active.Count > 0;
            }
        }
    }

    public string BusyMessage
    {
        get
        {
            lock (_gate)
            {
                return GetLatestMessageLocked();
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active.Count;
            }
        }
    }

    public bool HasActiveCategory(string category)
    {
        lock (_gate)
        {
            foreach (var entry in _active.Values)
            {
                if (string.Equals(entry.Category, category, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public bool HasOtherActiveCategory(string excludedCategory)
    {
        lock (_gate)
        {
            foreach (var entry in _active.Values)
            {
                if (!string.Equals(entry.Category, excludedCategory, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public BusyLease Acquire(string category, string message)
    {
        BusyLease lease;
        bool isBusy;
        string currentMessage;

        lock (_gate)
        {
            var token = ++_nextToken;
            lease = new BusyLease(token, category);
            _active[token] = (category, message);
            isBusy = true;
            currentMessage = GetLatestMessageLocked();
        }

        _onStateChanged?.Invoke(isBusy, currentMessage);
        return lease;
    }

    public void UpdateMessage(BusyLease lease, string message)
    {
        bool notify;
        bool isBusy;
        string currentMessage;

        lock (_gate)
        {
            if (!_active.TryGetValue(lease.Token, out var entry))
            {
                return;
            }

            _active[lease.Token] = (entry.Category, message);
            isBusy = _active.Count > 0;
            currentMessage = GetLatestMessageLocked();
            notify = true;
        }

        if (notify)
        {
            _onStateChanged?.Invoke(isBusy, currentMessage);
        }
    }

    public bool Release(BusyLease lease)
    {
        if (lease.Token <= 0)
        {
            return false;
        }

        bool removed;
        bool isBusy;
        string currentMessage;

        lock (_gate)
        {
            removed = _active.Remove(lease.Token);
            isBusy = _active.Count > 0;
            currentMessage = GetLatestMessageLocked();
        }

        if (removed)
        {
            _onStateChanged?.Invoke(isBusy, currentMessage);
        }

        return removed;
    }

    private string GetLatestMessageLocked()
    {
        if (_active.Count == 0)
        {
            return string.Empty;
        }

        long maxToken = -1;
        var message = string.Empty;
        foreach (var (token, entry) in _active)
        {
            if (token > maxToken)
            {
                maxToken = token;
                message = entry.Message;
            }
        }

        return message;
    }
}
