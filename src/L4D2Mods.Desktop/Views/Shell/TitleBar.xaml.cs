using System.Windows;

namespace L4D2Mods.Desktop.Views.Shell;

public partial class TitleBar : System.Windows.Controls.UserControl
{
    public TitleBar()
    {
        InitializeComponent();
    }

    public event RoutedEventHandler? MinimizeRequested;
    public event RoutedEventHandler? MaximizeRestoreRequested;
    public event RoutedEventHandler? CloseRequested;

    public void UpdateMaximizedState(bool isMaximized)
    {
        if (MaxRestoreGlyph is null)
        {
            return;
        }

        MaxRestoreGlyph.Text = isMaximized ? "\uE923" : "\uE922";
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke(this, e);
    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) => MaximizeRestoreRequested?.Invoke(this, e);
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, e);
}
