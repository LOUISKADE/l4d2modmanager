using System.Windows;

namespace L4D2Mods.Desktop.Views.Shell;

public partial class DropOverlay : System.Windows.Controls.UserControl
{
    public DropOverlay()
    {
        InitializeComponent();
    }

    public void Show(string? fileName, string? sizeText = null)
    {
        FileDetailText.Visibility = string.IsNullOrWhiteSpace(fileName) ? Visibility.Collapsed : Visibility.Visible;
        FileDetailText.Text = string.IsNullOrWhiteSpace(sizeText) ? fileName : $"{fileName} · {sizeText}";

        Visibility = Visibility.Visible;
    }

    public void Hide()
    {
        Visibility = Visibility.Collapsed;
    }
}
