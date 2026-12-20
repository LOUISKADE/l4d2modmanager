using L4D2Mods.Core.Environment;

namespace L4D2Mods.Infrastructure.Watching;

/// <summary>
/// C4 单安装单实例文件监听生命周期控制器接口，供桌面端与单元测试注入。
/// 保证同一安装只运行一个监听实例；切安装时取消并等待旧任务结束释放全部 OS 句柄。
/// </summary>
public interface IAddonWatchController : IAsyncDisposable
{
    string? ActiveNormalizedInstallRoot { get; }
    bool IsWatching { get; }

    /// <summary>检测到稳定的外部变化批次时触发（在后台线程触发，UI 订阅方需自行切回 UI 线程）。</summary>
    event Action<AddonWatchBatch>? BatchReady;

    /// <summary>切换当前监听的游戏安装；若与当前正在监听的安装相同则幂等保持不重复创建；传 null 则停止监听。</summary>
    Task SwitchInstallationAsync(GameInstallation? installation, CancellationToken cancellationToken = default);

    /// <summary>停止当前监听并等待后台任务与文件系统句柄完全释放。</summary>
    Task StopAsync();

    /// <summary>
    /// 同步管理器已完成加载的 addonlist.txt 基线摘要，消除自写配置刷新后因监听轮询延迟引发的假阳性横幅；
    /// 若后续外部工具将其改写（包括回退到旧内容），监听仍能准确识别。
    /// </summary>
    void AcknowledgeLoadedAddonListSha256(string? installRoot, string? sha256)
    {
    }
}

public sealed class AddonWatchController : IAddonWatchController
{
    private readonly TimeSpan _reconcileInterval;
    private readonly TimeSpan _pollInterval;
    private readonly int _stableRoundsRequired;
    // SemaphoreSlim 在未访问 AvailableWaitHandle 时纯托管实现，不持有 OS 句柄；
    // 故意不调用 _lifecycleGate.Dispose()，以保证二次 DisposeAsync 及退出阶段并发 Switch/Stop 严格幂等且永不抛 ObjectDisposedException。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _activeSnapshotGate = new();

    private long _generation;
    private string? _activeRoot;
    private CancellationTokenSource? _activeCts;
    private AddonWatcher? _activeWatcher;
    private Task? _activeTask;
    private volatile bool _disposed;

    public AddonWatchController(
        TimeSpan? reconcileInterval = null,
        TimeSpan? pollInterval = null,
        int stableRoundsRequired = 2)
    {
        _reconcileInterval = reconcileInterval ?? TimeSpan.FromSeconds(10);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _stableRoundsRequired = Math.Max(1, stableRoundsRequired);
    }

    public string? ActiveNormalizedInstallRoot => Volatile.Read(ref _activeRoot);

    public bool IsWatching => ActiveNormalizedInstallRoot is not null;

    public event Action<AddonWatchBatch>? BatchReady;

    public async Task SwitchInstallationAsync(GameInstallation? installation, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            var targetRoot = installation is null
                ? null
                : GameInstallation.NormalizeInstallRoot(installation.InstallRoot);

            // 同一安装且监听仍在运行：幂等保持单实例，绝不重复创建（适配托盘最小化/恢复与普通刷新）
            if (targetRoot is not null
                && string.Equals(_activeRoot, targetRoot, StringComparison.OrdinalIgnoreCase)
                && _activeTask is { IsCompleted: false })
            {
                return;
            }

            await StopLockedAsync().ConfigureAwait(false);

            if (installation is null || targetRoot is null)
            {
                return;
            }

            var myGen = Interlocked.Increment(ref _generation);
            var cts = new CancellationTokenSource();
            var watcher = new AddonWatcher(
                installation,
                outputPath: null,
                reconcileInterval: _reconcileInterval,
                pollInterval: _pollInterval,
                stableRoundsRequired: _stableRoundsRequired)
            {
                OnBatchReady = (batch, _) =>
                {
                    if (Interlocked.Read(ref _generation) == myGen && !_disposed)
                    {
                        BatchReady?.Invoke(batch);
                    }

                    return Task.CompletedTask;
                },
            };

            lock (_activeSnapshotGate)
            {
                _activeRoot = targetRoot;
                _activeCts = cts;
                _activeWatcher = watcher;
                _activeTask = Task.Run(() => watcher.RunAsync(cts.Token));
            }

            try
            {
                await watcher.ReadyTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await StopLockedAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void AcknowledgeLoadedAddonListSha256(string? installRoot, string? sha256)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            return;
        }

        var normalizedRoot = GameInstallation.NormalizeInstallRoot(installRoot);
        AddonWatcher? watcher;
        lock (_activeSnapshotGate)
        {
            if (_disposed
                || _activeWatcher is null
                || !string.Equals(_activeRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            watcher = _activeWatcher;
        }

        watcher.AcknowledgeLoadedAddonListSha256(sha256);
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            lock (_activeSnapshotGate)
            {
                _disposed = true;
            }

            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopLockedAsync()
    {
        Interlocked.Increment(ref _generation);
        CancellationTokenSource? cts;
        Task? task;
        AddonWatcher? watcher;
        lock (_activeSnapshotGate)
        {
            cts = _activeCts;
            task = _activeTask;
            watcher = _activeWatcher;

            _activeRoot = null;
            _activeCts = null;
            _activeTask = null;
            _activeWatcher = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        if (watcher is not null)
        {
            try
            {
                await watcher.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        cts?.Dispose();
    }
}
