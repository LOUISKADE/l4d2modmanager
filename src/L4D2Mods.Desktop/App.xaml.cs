using System.Windows;
using L4D2Mods.Desktop.Services;

namespace L4D2Mods.Desktop;

public partial class App : System.Windows.Application
{
    public const int MetricsSlot = 0;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ApplyReducedMotion(Resources, SystemParameters.ClientAreaAnimation);

        try
        {
            new ThemeService().ApplySavedTheme();
        }
        catch
        {
            // 主题偏好异常时安全保持默认 Safehouse 主题
        }

        DispatcherUnhandledException += (_, args) =>
        {
            System.Windows.MessageBox.Show(
                $"程序遇到未预期错误：{args.Exception.Message}",
                "L4D2 MOD 管理器",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };
    }

    /// <summary>
    /// 响应系统「关闭动画」辅助功能设置（§4.3 / ADR D6）：
    /// 当 <paramref name="animationsEnabled"/> 为 false 时将 Motion.Fast / Motion.Base / Motion.Slow 全部置零。
    /// </summary>
    internal static void ApplyReducedMotion(ResourceDictionary resources, bool animationsEnabled)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (animationsEnabled)
        {
            return;
        }

        var zero = new Duration(TimeSpan.Zero);
        var target = resources.MergedDictionaries.Count > MetricsSlot
            ? resources.MergedDictionaries[MetricsSlot]
            : resources;

        target["Motion.Fast"] = zero;
        target["Motion.Base"] = zero;
        target["Motion.Slow"] = zero;
    }
}
