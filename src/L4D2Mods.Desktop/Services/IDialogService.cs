using System.Windows;
using L4D2Mods.Desktop.ViewModels;

namespace L4D2Mods.Desktop.Services;

/// <summary>确认框打开时的默认键盘焦点目标（非破坏性=确认，破坏性=取消）。</summary>
public enum ConfirmDefaultFocus
{
    Cancel = 0,
    Primary = 1,
    Secondary = 2,
}

/// <summary>三态确认结果（支持单确认与三选项对话）。</summary>
public enum ConfirmResult
{
    Cancel = 0,
    Primary = 1,
    Secondary = 2,
}

/// <summary>
/// 应用内确认对话框请求（供 <see cref="IDialogService"/> 与 <see cref="ConfirmDialogViewModel"/> 共用）。
/// </summary>
public sealed record ConfirmRequest
{
    public required string Title { get; init; }
    public required string Message { get; init; }
    public string? DetailText { get; init; }
    public string PrimaryButtonText { get; init; } = "确认";
    public string? SecondaryButtonText { get; init; }
    public string CancelButtonText { get; init; } = "取消";
    public Tone Tone { get; init; } = Tone.Neutral;
    public bool IsDestructive { get; init; }

    /// <summary>
    /// 默认焦点按钮；若未显式指定则按 v3.0 规范：破坏性操作默认聚焦「取消」，非破坏性默认聚焦「确认」。
    /// </summary>
    public ConfirmDefaultFocus? DefaultFocus { get; init; }

    public ConfirmDefaultFocus EffectiveDefaultFocus =>
        DefaultFocus ?? (IsDestructive ? ConfirmDefaultFocus.Cancel : ConfirmDefaultFocus.Primary);
}

/// <summary>
/// 确认框抽象接缝（Phase 1 默认走 <see cref="MessageBoxDialogService"/> 保持原行为；
/// Phase 2b Shell 接管后切换为应用内 ModalHost <c>ConfirmDialog</c>，零 VM 改动）。
/// </summary>
public interface IDialogService
{
    Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Phase 1 过渡默认实现：保持与原有系统 <see cref="MessageBox"/> 等价的交互语义，
/// 待 Phase 2b Shell 接入应用内 <see cref="ConfirmDialogViewModel"/> 覆盖层后无缝替换。
/// </summary>
public sealed class MessageBoxDialogService : IDialogService
{
    public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(ConfirmResult.Cancel);
        }

        var body = string.IsNullOrWhiteSpace(request.DetailText)
            ? request.Message
            : $"{request.Message}\n\n{request.DetailText}";

        var hasSecondary = !string.IsNullOrWhiteSpace(request.SecondaryButtonText);
        var buttons = hasSecondary ? MessageBoxButton.YesNoCancel : MessageBoxButton.YesNo;
        var icon = request.IsDestructive || request.Tone == Tone.Danger
            ? MessageBoxImage.Warning
            : MessageBoxImage.Question;
        var defaultResult = request.EffectiveDefaultFocus switch
        {
            ConfirmDefaultFocus.Primary => MessageBoxResult.Yes,
            ConfirmDefaultFocus.Secondary when hasSecondary => MessageBoxResult.No,
            _ => hasSecondary ? MessageBoxResult.Cancel : MessageBoxResult.No,
        };

        var answer = System.Windows.MessageBox.Show(body, request.Title, buttons, icon, defaultResult);
        var mapped = answer switch
        {
            MessageBoxResult.Yes => ConfirmResult.Primary,
            MessageBoxResult.No when hasSecondary => ConfirmResult.Secondary,
            _ => ConfirmResult.Cancel,
        };
        return Task.FromResult(mapped);
    }
}
