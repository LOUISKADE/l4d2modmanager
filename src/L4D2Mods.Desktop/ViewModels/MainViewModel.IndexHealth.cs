namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // A snapshot from live enumeration has no authoritative catalog. Browsing works;
    // don't mutate the game or silently migrate an unassigned workspace in this state.
    private string? _indexFault;

    private static UiMessage DescribeIndexFallback(string? cause, bool available, string? owner)
    {
        if (cause is null)
            return available
                ? new($"索引库只读模式：另一个进程正在写索引库（{owner}），已按当前目录加载只读快照",
                    "Another process is updating the index. Showing a read-only snapshot of this library.")
                : new(Coordinators.OperationTargetGuard.ReadOnlyMissingIndexMessage,
                    "This folder has no usable index yet. Wait for indexing to finish and refresh.");

        var reason = cause switch
        {
            "native-missing" => new UiMessage("缺少 SQLite 组件。请重新解压完整程序包。", "SQLite is missing. Extract the full package again."),
            "native-incompatible" => new UiMessage("SQLite 组件与当前环境不兼容。请检查 x64 程序包。", "SQLite is incompatible. Check the x64 package."),
            "initialization" => new UiMessage("索引初始化失败。请检查数据目录或运行启动诊断。", "Index setup failed. Check the data folder or run startup diagnostics."),
            _ => new UiMessage("索引读写失败。请检查可用空间和数据目录权限。", "Index access failed. Check free space and data folder permissions.")
        };
        return available
            ? new("正在只读浏览当前目录。" + reason.Chinese + "修复后请刷新。", "Browsing live files in read-only mode. " + reason.English + " Refresh after repair.")
            : new("目录暂时不可用。" + reason.Chinese, "Library unavailable. " + reason.English);
    }
}
