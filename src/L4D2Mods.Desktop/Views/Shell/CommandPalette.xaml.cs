using System.Windows.Input;
using L4D2Mods.Desktop.ViewModels;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace L4D2Mods.Desktop.Views.Shell;

public partial class CommandPalette : System.Windows.Controls.UserControl
{
    public CommandPalette()
    {
        InitializeComponent();
    }

    public void FocusQueryBox()
    {
        if (PaletteQueryBox is null)
        {
            return;
        }

        PaletteQueryBox.Focus();
        Keyboard.Focus(PaletteQueryBox);
        PaletteQueryBox.SelectAll();
    }

    private CommandPaletteViewModel? PaletteVm => (DataContext as MainViewModel)?.Palette;

    private void OnPalettePreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        var palette = PaletteVm;
        if (palette is null || !palette.IsOpen)
        {
            return;
        }

        if (e.Key == Key.Down)
        {
            palette.MoveSelection(+1);
            if (palette.SelectedEntry is not null)
            {
                PaletteResultsList?.ScrollIntoView(palette.SelectedEntry);
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            palette.MoveSelection(-1);
            if (palette.SelectedEntry is not null)
            {
                PaletteResultsList?.ScrollIntoView(palette.SelectedEntry);
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            palette.ExecuteEntryCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnResultsListMouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        var palette = PaletteVm;
        if (palette?.SelectedEntry is not null)
        {
            palette.ExecuteEntryCommand.Execute(palette.SelectedEntry);
        }
    }

    private void OnScrimMouseDown(object sender, WpfMouseButtonEventArgs e)
    {
        PaletteVm?.Close();
    }

    private void OnCardMouseDown(object sender, WpfMouseButtonEventArgs e)
    {
        e.Handled = true;
    }
}
