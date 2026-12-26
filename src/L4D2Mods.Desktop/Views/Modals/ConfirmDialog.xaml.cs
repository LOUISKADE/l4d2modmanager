using System.Windows;
using System.Windows.Input;
using L4D2Mods.Desktop.Services;
using WpfButton = System.Windows.Controls.Button;

namespace L4D2Mods.Desktop.Views.Modals;

public partial class ConfirmDialog : System.Windows.Controls.UserControl
{
    public ConfirmDialog()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (IsVisible) MessageScroller.ScrollToHome(); };
    }

    /// <summary>
    /// 按 §6.6 默认焦点规则显式落焦（破坏性操作聚焦「取消」，非破坏性操作聚焦「确认」）。
    /// </summary>
    public void FocusDefaultButton(ConfirmDefaultFocus target)
    {
        WpfButton? primaryTarget = DestructivePrimaryButton?.Visibility == Visibility.Visible
            ? DestructivePrimaryButton
            : PrimaryButton;

        WpfButton? button = target switch
        {
            ConfirmDefaultFocus.Primary => primaryTarget,
            ConfirmDefaultFocus.Secondary when SecondaryButton?.Visibility == Visibility.Visible => SecondaryButton,
            _ => CancelButton,
        };

        if (button is null)
        {
            return;
        }

        FocusManager.SetFocusedElement(this, button);
        Keyboard.Focus(button);
    }
}
