using System.Windows;
using WpfButton = System.Windows.Controls.Button;

namespace L4D2Mods.Desktop.Views.Home;

public partial class HomeView : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty LocalDateProperty =
        DependencyProperty.Register(nameof(LocalDate), typeof(DateTime), typeof(HomeView));
    public DateTime LocalDate => (DateTime)GetValue(LocalDateProperty);
    private readonly System.Windows.Threading.DispatcherTimer _midnight = new();

    public HomeView()
    {
        InitializeComponent();
        _midnight.Tick += (_, _) => RefreshDate();
        IsVisibleChanged += (_, _) => RefreshDate();
    }

    private void RefreshDate()
    {
        _midnight.Stop();
        if (!IsVisible) return;

        var now = DateTimeOffset.Now;
        SetValue(LocalDateProperty, now.Date);
        _midnight.Interval = new DateTimeOffset(now.Date.AddDays(1)) - now;
        _midnight.Start();
    }

    private void GoToPlugins(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm || Window.GetWindow(this) is not MainWindow host) return;
        vm.ActiveSection = "Diagnostics";
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (vm.ActiveSection == "Diagnostics") host.SettingsWorkspace.GoToPlugins();
        }));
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
