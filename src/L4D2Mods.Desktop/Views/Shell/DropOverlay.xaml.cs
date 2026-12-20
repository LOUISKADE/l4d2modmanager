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
        if (FileDetailText is not null)
        {
            FileDetailText.Text = string.IsNullOrWhiteSpace(fileName)
                ? "只检查并预检内容，不自动写入游戏目录"
                : string.IsNullOrWhiteSpace(sizeText)
                    ? $"{fileName} · 只检查，不写入"
                    : $"{fileName} · {sizeText} · 只检查，不写入";
        }

        Visibility = Visibility.Visible;
    }

    public void Hide()
    {
        Visibility = Visibility.Collapsed;
    }
}
