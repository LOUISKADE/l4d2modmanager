using System.Windows;
using System.Windows.Input;
using L4D2Mods.Desktop.ViewModels;

namespace L4D2Mods.Desktop.Views.Shell;

public partial class ModalHost : System.Windows.Controls.UserControl
{
    public ModalHost()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 按 Esc 优先级将键盘焦点移入当前最顶层可见模态（Confirm &gt; CommandPalette &gt; StartupRecovery &gt; OverrideConfirm &gt; ProfileEditor &gt; CrashReport）。
    /// 对 ConfirmDialog 严格按 <see cref="ConfirmDialogViewModel.DefaultFocus"/> 落焦（破坏性=取消，非破坏性=确认）。
    /// </summary>
    public void FocusTopMost(MainViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);

        if (vm.IsConfirmOpen)
        {
            ConfirmOverlay?.FocusDefaultButton(vm.Confirm.DefaultFocus);
            return;
        }

        if (vm.IsCommandPaletteOpen)
        {
            CommandPaletteOverlay?.FocusQueryBox();
            return;
        }

        FrameworkElement? overlay = vm.IsStartupRecoveryDialogOpen ? StartupRecoveryOverlay
            : vm.IsOverrideConfirmOpen ? OverrideConfirmOverlay
            : vm.IsProfileEditorOpen ? ProfileEditorOverlay
            : vm.IsCrashDialogOpen ? CrashReportOverlay
            : null;

        overlay?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }
}
