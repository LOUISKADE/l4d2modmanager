namespace L4D2Mods.Desktop.Views.Share;

public partial class ShareView : System.Windows.Controls.UserControl
{
    public ShareView()
    {
        InitializeComponent();
    }

    internal bool CyclePane() => Behaviors.WorkspaceNavigation.Cycle(WorkspaceScroll, SelectionPane, ExportPane);

    private void GoToExport(object sender, System.Windows.RoutedEventArgs e) =>
        Behaviors.WorkspaceNavigation.Jump(WorkspaceScroll, ExportPane);
}
