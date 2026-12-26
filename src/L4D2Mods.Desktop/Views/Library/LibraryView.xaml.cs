namespace L4D2Mods.Desktop.Views.Library;

public partial class LibraryView : System.Windows.Controls.UserControl
{
    public LibraryView()
    {
        InitializeComponent();
    }

    private void OnInspectedModChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs args)
    {
        InspectorScroller?.ScrollToTop();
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

    private void ClearSearchClick(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm) vm.SearchText = string.Empty;
        FocusSearch();
    }

    private void CloseInspectorClick(object sender, System.Windows.RoutedEventArgs e) => CloseInspector();

    internal bool CloseInspector()
    {
        if (DataContext is not ViewModels.MainViewModel { IsLibraryDrawerOpen: true } vm) return false;
        vm.IsLibraryDrawerOpen = false;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (!ModListBox.IsVisible) return;
            ModListBox.Focus();
            if (ModListBox.SelectedItem is { } selected) ModListBox.ScrollIntoView(selected);
        }));
        return true;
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
