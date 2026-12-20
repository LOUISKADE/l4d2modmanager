using Microsoft.Win32;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// 系统原生文件/目录选择框接缝（ADR D9：文件选择框保持原生，但通过接口隔离便于单测注入）。
/// </summary>
public interface IFileDialogService
{
    string? PickOpenFile(string title, string filter);
    string? PickSaveFile(string title, string defaultFileName, string filter);
    string? PickFolder(string title);
}

public sealed class FileDialogService : IFileDialogService
{
    public string? PickOpenFile(string title, string filter)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = filter,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? PickSaveFile(string title, string defaultFileName, string filter)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = title,
            FileName = defaultFileName,
            Filter = filter,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dlg = new OpenFolderDialog
        {
            Title = title,
        };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }
}
