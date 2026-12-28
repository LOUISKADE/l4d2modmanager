namespace L4D2Mods.Desktop.Views.Diagnostics;

public partial class DiagnosticsView : System.Windows.Controls.UserControl
{
    public DiagnosticsView()
    {
        InitializeComponent();
    }

    private void JumpToSection(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: System.Windows.FrameworkElement section }) return;
        Behaviors.WorkspaceNavigation.Jump(SettingsScroll, section);
    }

    internal void GoToPlugins() => Behaviors.WorkspaceNavigation.Jump(SettingsScroll, PluginSection);
    internal void GoToUpdates() => Behaviors.WorkspaceNavigation.Jump(SettingsScroll, UpdateSection);

    internal bool CyclePane() => Behaviors.WorkspaceNavigation.Cycle(SettingsScroll, QuickLinks, HealthSection);
}
