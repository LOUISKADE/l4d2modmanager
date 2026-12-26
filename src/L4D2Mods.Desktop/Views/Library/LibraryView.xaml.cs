namespace L4D2Mods.Desktop.Views.Library;

public partial class LibraryView : System.Windows.Controls.UserControl
{
    public LibraryView()
    {
        InitializeComponent();
    }

    public bool IsSearchBoxFocused => SearchBox is not null && SearchBox.IsKeyboardFocusWithin;

    public void FocusSearch()
    {
        if (SearchBox is null)
        {
            return;
        }

        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    internal bool CyclePane()
    {
        if (DataContext is not ViewModels.MainViewModel vm || !vm.HasSelectedMod) return false;
        if (vm.IsCompactWindow) vm.IsLibraryDrawerOpen = !vm.IsLibraryDrawerOpen;
        else if (!vm.IsLibraryDrawerOpen) vm.IsLibraryDrawerOpen = true;
        var focusList = !vm.IsLibraryDrawerOpen || InspectorPane.IsKeyboardFocusWithin;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (focusList) ModListBox.Focus();
            else InspectorPane.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        }));
        return true;
    }
}
