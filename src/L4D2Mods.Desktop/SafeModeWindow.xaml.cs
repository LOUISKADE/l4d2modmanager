using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop;

// This window deliberately has no dependencies on user settings, game data or network services.
public partial class SafeModeWindow : Window
{
    private bool _english = !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    public SafeModeWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        RefreshText();
    }

    private void RefreshText()
    {
        DataContext = new SafeModeDetails(_english,
            System.Windows.Media.RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly);
        CopyStatus.Text = "";
    }

    private void SwitchLanguage(object sender, RoutedEventArgs e)
    {
        _english = !_english;
        RefreshText();
    }

    private void CopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(ReportText.Text);
            CopyStatus.Text = _english ? "Details copied." : "已复制诊断信息。";
        }
        catch (ExternalException)
        {
            ReportText.Focus();
            ReportText.SelectAll();
            CopyStatus.Text = _english ? "Clipboard busy. Press Ctrl+C to retry." : "剪贴板忙，请按 Ctrl+C 重试。";
        }
    }

    private void Exit(object sender, RoutedEventArgs e) => Close();
}

internal sealed class SafeModeDetails(bool english, bool softwareOnly)
{
    private string Pick(string zh, string en) => english ? en : zh;
    public string Heading => Pick("安全模式 · 只读诊断", "Safe mode · Read-only diagnostics");
    public string WindowTitle => $"L4D2 MOD Manager {AppVersionInfo.DisplayTag} · {Heading}";
    public string Attribution => AppAttributionGuard.VerifyRuntimeIntegrity()
        ? Pick(AppAttributionGuard.WatermarkStamp, AppAttributionGuard.WatermarkStampEn)
        : Pick(AppAttributionGuard.TamperAlertText, AppAttributionGuard.TamperAlertTextEn);
    public string LanguageLabel => Pick("English", "简体中文");
    public string Description => Pick(
        "本次使用默认主题和字体，跳过自定义背景、窗口布局、游戏扫描、工坊同步与更新检查。偏好和游戏文件保持原样。",
        "Default theme and fonts are in use. Custom backgrounds, saved window positions, game scanning, Workshop sync and update checks are skipped. Preferences and game files stay unchanged.");

    // Only include the public build and runtime facts shown on screen. Do not include paths,
    // environment variables, account data, command lines, saved preferences or exception text.
    public string Report => string.Join(Environment.NewLine,
        $"L4D2 MOD Manager {AppVersionInfo.DisplayTag}  ·  {UpdateTarget.Current.Id}",
        $"Windows {Environment.OSVersion.Version}  ·  {RuntimeInformation.OSArchitecture}",
        $"{RuntimeInformation.FrameworkDescription}  ·  {RuntimeInformation.ProcessArchitecture}",
        Pick("安全模式  ·  ", "Safe mode  ·  ") + (softwareOnly
            ? Pick("WPF 软件渲染", "WPF software rendering")
            : Pick("WPF 默认渲染", "WPF default rendering")));

    public string RestartLabel => Pick("恢复正常启动", "Start normally");
    public string RestartHint => Pick(
        "关闭此窗口即可退出。重新打开管理器时不要添加启动参数。若再次黑屏，可加 --software-rendering 启动完整界面，仅本次使用软件渲染。",
        "Close this window to quit. Reopen the manager without arguments. If the screen goes blank again, add --software-rendering to run the full app with software rendering for one session.");
    public string DiagnoseLabel => Pick("进一步检查启动问题", "Check startup problems");
    public string DiagnoseHint => Pick(
        "如需深度自检，请在管理器所在文件夹打开 PowerShell，运行同目录的启动器。",
        "For deeper checks, open PowerShell in the manager folder and run the launcher there.");
    public string CopyLabel => Pick("复制诊断信息", "Copy details");
    public string ExitLabel => Pick("退出", "Exit");
}
