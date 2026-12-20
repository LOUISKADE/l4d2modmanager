using L4D2Mods.Desktop.ViewModels;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 应用内模态确认服务（ADR D9 / §6.6）：
/// 驱动 <see cref="ConfirmDialogViewModel"/> 在主窗口 <c>ModalHost</c> 内展示统一暗色确认框，
/// 全面替代系统原生 <c>MessageBox</c>（破坏性确认默认聚焦取消，非破坏性默认聚焦确认）。
/// </summary>
public sealed class ModalDialogService : IDialogService
{
    private readonly ConfirmDialogViewModel _confirmViewModel;
    private readonly Action<Action> _dispatchToUi;

    public ModalDialogService(ConfirmDialogViewModel confirmViewModel, Action<Action>? dispatchToUi = null)
    {
        _confirmViewModel = confirmViewModel ?? throw new ArgumentNullException(nameof(confirmViewModel));
        _dispatchToUi = dispatchToUi ?? DefaultDispatch;
    }

    public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(ConfirmResult.Cancel);
        }

        var bridge = new TaskCompletionSource<ConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatchToUi(() =>
        {
            try
            {
                var inner = _confirmViewModel.ShowAsync(request, cancellationToken);
                _ = inner.ContinueWith(
                    t =>
                    {
                        if (t.IsCanceled)
                        {
                            bridge.TrySetResult(ConfirmResult.Cancel);
                        }
                        else if (t.IsFaulted)
                        {
                            bridge.TrySetException(t.Exception!.InnerException ?? t.Exception);
                        }
                        else
                        {
                            bridge.TrySetResult(t.Result);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                bridge.TrySetException(ex);
            }
        });

        return bridge.Task;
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
