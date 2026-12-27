using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>
/// v3.0 应用内确认对话框 ViewModel（挂载于 <c>MainViewModel.Confirm</c>）。
/// 遵循默认焦点规则（§6.6）：破坏性确认默认聚焦「取消」，非破坏性默认聚焦「确认」；
/// 支持二选项与三选项（如启动游戏前「应用并启动 / 直接启动 / 取消」）。
/// </summary>
public sealed partial class ConfirmDialogViewModel : ObservableObject
{
    private TaskCompletionSource<ConfirmResult>? _pendingTcs;
    private CancellationTokenRegistration _cancelRegistration;

    public event Action? OpenStateChanged;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _message = string.Empty;
    [ObservableProperty] private string? _detailText;
    [ObservableProperty] private string _primaryButtonText = "确认";
    [ObservableProperty] private string? _secondaryButtonText;
    [ObservableProperty] private string _cancelButtonText = "取消";
    [ObservableProperty] private Tone _tone = Tone.Neutral;
    [ObservableProperty] private bool _isDestructive;
    [ObservableProperty] private ConfirmDefaultFocus _defaultFocus = ConfirmDefaultFocus.Cancel;

    public bool HasDetailText => !string.IsNullOrWhiteSpace(DetailText);
    public bool HasSecondaryButton => !string.IsNullOrWhiteSpace(SecondaryButtonText);

    partial void OnIsOpenChanged(bool value) => OpenStateChanged?.Invoke();
    partial void OnDetailTextChanged(string? value) => OnPropertyChanged(nameof(HasDetailText));
    partial void OnSecondaryButtonTextChanged(string? value) => OnPropertyChanged(nameof(HasSecondaryButton));

    internal void RefreshLabels(ConfirmRequest request)
    {
        Title = request.Title;
        Message = request.Message;
        DetailText = request.DetailText;
        PrimaryButtonText = string.IsNullOrWhiteSpace(request.PrimaryButtonText) ? Loc.Pick("确认", "Confirm") : request.PrimaryButtonText;
        SecondaryButtonText = request.SecondaryButtonText;
        CancelButtonText = string.IsNullOrWhiteSpace(request.CancelButtonText) ? Loc.Pick("取消", "Cancel") : request.CancelButtonText;
    }

    public Task<ConfirmResult> ShowAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 若前一次确认尚未结束，按取消安全收口，避免悬空 Task
        ResolvePending(ConfirmResult.Cancel);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(ConfirmResult.Cancel);
        }

        RefreshLabels(request);
        Tone = request.IsDestructive ? Tone.Danger : request.Tone;
        IsDestructive = request.IsDestructive;
        DefaultFocus = request.EffectiveDefaultFocus;

        var tcs = new TaskCompletionSource<ConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingTcs = tcs;
        IsOpen = true;
        if (cancellationToken.CanBeCanceled)
        {
            var context = SynchronizationContext.Current;
            void CancelCurrent()
            {
                if (ReferenceEquals(_pendingTcs, tcs)) ResolvePending(ConfirmResult.Cancel);
            }
            var registration = cancellationToken.Register(() =>
            {
                if (context is not null && context != SynchronizationContext.Current)
                    context.Post(_ => CancelCurrent(), null);
                else
                    CancelCurrent();
            });
            if (ReferenceEquals(_pendingTcs, tcs)) _cancelRegistration = registration;
            else registration.Dispose();
        }
        return tcs.Task;
    }

    [RelayCommand]
    private void ConfirmPrimary() => ResolvePending(ConfirmResult.Primary);

    [RelayCommand]
    private void ConfirmSecondary()
    {
        if (!HasSecondaryButton)
        {
            ResolvePending(ConfirmResult.Cancel);
            return;
        }

        ResolvePending(ConfirmResult.Secondary);
    }

    [RelayCommand]
    private void Cancel() => ResolvePending(ConfirmResult.Cancel);

    private void ResolvePending(ConfirmResult result)
    {
        _cancelRegistration.Dispose();
        _cancelRegistration = default;

        var tcs = _pendingTcs;
        _pendingTcs = null;

        if (IsOpen)
        {
            IsOpen = false;
        }

        tcs?.TrySetResult(result);
    }
}
