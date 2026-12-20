namespace L4D2Mods.Desktop.Coordinators;

/// <summary>
/// C3 搜索输入防抖与批量操作前同步刷新的纯逻辑协调器（零 WPF 依赖，可直接单测）。
/// 保证高频按键合并为一次筛选刷新，且在执行「筛选全开/筛选全关/全选可见」等批量操作前
/// 可通过 <see cref="FlushNow"/> 强制按最新查询同步刷新，绝不使用过期列表。
/// </summary>
public sealed class SearchDebounceCoordinator : IDisposable
{
    private readonly Action _onApply;
    private readonly TimeSpan _delay;
    private readonly Action<Action> _dispatchToUi;
    private readonly object _gate = new();

    private CancellationTokenSource? _pendingCts;
    private long _version;
    private bool _pending;
    private bool _disposed;
    private int _scheduledCount;
    private int _appliedCount;

    public SearchDebounceCoordinator(
        Action onApply,
        TimeSpan delay,
        Action<Action>? dispatchToUi = null)
    {
        _onApply = onApply ?? throw new ArgumentNullException(nameof(onApply));
        _delay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        _dispatchToUi = dispatchToUi ?? (action => action());
    }

    public TimeSpan Delay => _delay;

    public bool HasPendingApply
    {
        get
        {
            lock (_gate)
            {
                return _pending && !_disposed;
            }
        }
    }

    public int ScheduledCount
    {
        get
        {
            lock (_gate)
            {
                return _scheduledCount;
            }
        }
    }

    public int AppliedCount
    {
        get
        {
            lock (_gate)
            {
                return _appliedCount;
            }
        }
    }

    /// <summary>
    /// 登记一次新的搜索查询变化。若延迟为 0 则立即同步执行；否则在延迟窗口内合并后续变化。
    /// </summary>
    public void Schedule()
    {
        var hasTimer = false;
        CancellationToken token = default;
        long targetVersion;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _scheduledCount++;
            CancelTimerLocked();
            targetVersion = ++_version;
            _pending = true;

            if (_delay > TimeSpan.Zero)
            {
                var nextCts = new CancellationTokenSource();
                _pendingCts = nextCts;
                // 在锁内提取 Token，避免并发 CancelPending/FlushNow/Dispose 先释放 nextCts 后读 Token 抛 ObjectDisposedException
                token = nextCts.Token;
                hasTimer = true;
            }
        }

        if (!hasTimer)
        {
            ExecuteIfCurrent(targetVersion);
            return;
        }

        _ = RunTimerAsync(targetVersion, token);
    }

    /// <summary>
    /// 批量操作前调用：若存在尚未触发的防抖筛选，取消定时器并在当前线程立即同步应用最新查询。
    /// 返回 true 表示确实补做了一次待执行刷新；返回 false 表示当前列表已是最新。
    /// </summary>
    public bool FlushNow()
    {
        lock (_gate)
        {
            if (_disposed || !_pending)
            {
                return false;
            }

            CancelTimerLocked();
            _version++;
            _pending = false;
            _appliedCount++;
        }

        _onApply();
        return true;
    }

    /// <summary>
    /// 取消尚未触发的防抖筛选但不执行回调（例如 ClearFilters 合并为单次刷新，或切目录清空）。
    /// </summary>
    public void CancelPending()
    {
        lock (_gate)
        {
            CancelTimerLocked();
            _version++;
            _pending = false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelTimerLocked();
            _version++;
            _pending = false;
        }
    }

    private async Task RunTimerAsync(long version, CancellationToken token)
    {
        try
        {
            await Task.Delay(_delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || !_pending || _version != version)
            {
                return;
            }
        }

        try
        {
            _dispatchToUi(() => ExecuteIfCurrent(version));
        }
        catch
        {
            // UI 关闭或 Dispatcher 已终止时静默放弃过期回调
        }
    }

    private void ExecuteIfCurrent(long version)
    {
        lock (_gate)
        {
            if (_disposed || !_pending || _version != version)
            {
                return;
            }

            CancelTimerLocked();
            _pending = false;
            _appliedCount++;
        }

        _onApply();
    }

    private void CancelTimerLocked()
    {
        if (_pendingCts is null)
        {
            return;
        }

        try
        {
            _pendingCts.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            _pendingCts.Dispose();
        }
        catch
        {
            // ignore
        }

        _pendingCts = null;
    }
}
