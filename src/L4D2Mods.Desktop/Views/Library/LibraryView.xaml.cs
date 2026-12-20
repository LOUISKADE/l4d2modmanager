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
}
