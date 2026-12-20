using System.Diagnostics;
using System.IO;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// 外部进程启动与剪贴板服务接缝（替代 VM 内直接调用 <see cref="Process.Start"/> 与 <see cref="System.Windows.Clipboard"/>）。
/// </summary>
public interface IShellService
{
    void OpenUri(string uri);
    void RevealInExplorer(string path);
    void SetClipboardText(string text);
}

public sealed class ShellService : IShellService
{
    public void OpenUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    public void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        else if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
    }

    public void SetClipboardText(string text)
    {
        System.Windows.Clipboard.SetText(text ?? string.Empty);
    }
}
