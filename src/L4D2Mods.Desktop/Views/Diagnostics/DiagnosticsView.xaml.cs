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
        var top = section.TranslatePoint(new System.Windows.Point(), SettingsScroll).Y;
        SettingsScroll.ScrollToVerticalOffset(SettingsScroll.VerticalOffset + top - 12);
        section.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
    }
}
