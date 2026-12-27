namespace L4D2Mods.Desktop.Views.Modals;

public partial class StartupRecoveryDialog : System.Windows.Controls.UserControl
{
    public StartupRecoveryDialog()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (IsVisible) RecoveryScroller.ScrollToHome(); };
    }
}
