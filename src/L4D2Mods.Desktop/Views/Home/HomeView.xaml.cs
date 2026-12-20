using System.Windows;
using WpfButton = System.Windows.Controls.Button;

namespace L4D2Mods.Desktop.Views.Home;

public partial class HomeView : System.Windows.Controls.UserControl
{
    public HomeView()
    {
        InitializeComponent();
    }

    private void OnCardMoreButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }
}
