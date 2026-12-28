using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop;

public partial class App : System.Windows.Application
{
    private const string CheckStartup = "--safehouse-check-startup";

    public App() : this(launchMainWindow: System.Environment.GetCommandLineArgs().ElementAtOrDefault(1)
        is not (AppUpdateInstaller.ApplyCommand or CheckStartup)) { }

    // WPF queues the StartupUri as soon as the Application dispatcher starts pumping,
    // even when a host only needs the resource dictionaries and never calls Run().
    internal App(bool launchMainWindow)
    {
        if (launchMainWindow) StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
    }

    public const int MetricsSlot = 0;
    internal bool StartupFaulted { get; private set; }
    private const long MaxUnhandledLogBytes = 2L * 1024 * 1024;
    private static readonly object UnhandledLogLock = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Diagnostic launches load real WPF resources and native SQLite but no preferences,
        // game library, network, tray icon or window. Exit codes are documented in tools/.
        if (e.Args.FirstOrDefault() == CheckStartup)
        {
            System.Environment.ExitCode = StartupDiagnostics.Check(e.Args);
            Shutdown(System.Environment.ExitCode);
            return;
        }
        if (e.Args.FirstOrDefault() == AppUpdateInstaller.ApplyCommand)
        {
            Shutdown(AppUpdateInstaller.RunHelper(e.Args));
            return;
        }
        if (StartupUri is not null && !AppDataPaths.TryPrepareForStartup(out var error))
        {
            // The update helper waits for a health signal. Do not leave it waiting on a dialog.
            StartupFaulted = true;
            StartupUri = null;
            if (e.Args.FirstOrDefault() is not (AppUpdateInstaller.BootCommand or AppUpdateInstaller.RollbackCommand))
                System.Windows.MessageBox.Show(error, "L4D2 MOD Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            System.Environment.ExitCode = 28;
            Shutdown(System.Environment.ExitCode);
            return;
        }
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

        try
        {
            new FontScaleService().ApplySavedFontScale();
        }
        catch
        {
            // 字体缩放偏好异常时安全保持默认 100%
        }

        // A resource-only host must surface test failures, never open an interactive error dialog.
        if (StartupUri is null) return;
        AppUpdateInstaller.ObserveStart(e.Args, this);
        DispatcherUnhandledException += (_, args) =>
        {
            StartupFaulted = true;
            var logPath = TryWriteUnhandledExceptionLog(args.Exception);
            var body = Loc.Pick(
                $"程序遇到未预期错误：{args.Exception.Message}",
                $"Unexpected UI error: {args.Exception.Message}");
            if (!string.IsNullOrWhiteSpace(logPath))
            {
                body += Loc.Pick(
                    $"\n\n完整堆栈日志已保存至：\n{logPath}",
                    $"\n\nFull stack trace saved to:\n{logPath}");
            }

            System.Windows.MessageBox.Show(
                body,
                Loc.Pick("L4D2 MOD 管理器", "L4D2 Mod Manager"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };
    }

    /// <summary>
    /// 将未捕获 UI 异常的完整堆栈与当前主题/语言/背景槽位上下文落盘至 <c>&lt;DataRoot&gt;/logs/ui-unhandled.log</c>；
    /// 任何 I/O 失败均被吞掉并返回 null，确保异常处理器自身绝不二次崩溃。
    /// </summary>
    internal static string? TryWriteUnhandledExceptionLog(Exception exception, string? dataRootOverride = null)
    {
        if (exception is null)
        {
            return null;
        }

        try
        {
            var root = string.IsNullOrWhiteSpace(dataRootOverride)
                ? AppDataPaths.ResolveRoot().RootDirectory
                : Path.GetFullPath(dataRootOverride);
            var logsDir = Path.Combine(root, "logs");
            Directory.CreateDirectory(logsDir);

            var logPath = Path.Combine(logsDir, "ui-unhandled.log");
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            var language = Loc.CurrentLanguage;
            var themeSlot = "unavailable";
            var bgOverlayKeys = -1;

            try
            {
                var app = Current;
                if (app is not null && (app.Dispatcher is null || app.Dispatcher.CheckAccess()))
                {
                    var merged = app.Resources.MergedDictionaries;
                    if (merged.Count > ThemeService.TokenSlot)
                    {
                        themeSlot = merged[ThemeService.TokenSlot].Source?.OriginalString ?? "(inline)";
                    }

                    if (merged.Count > CustomBackgroundService.BackgroundSurfaceSlot)
                    {
                        bgOverlayKeys = merged[CustomBackgroundService.BackgroundSurfaceSlot].Count;
                    }
                }
            }
            catch
            {
                // 诊断上下文采集失败不影响堆栈落盘
            }

            var sb = new StringBuilder(1024);
            sb.AppendLine("============================================================");
            sb.AppendLine(CultureInfo.InvariantCulture, $"TimestampUtc : {DateTimeOffset.UtcNow:O}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"TimestampLoc : {DateTimeOffset.Now:O}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"AppVersion   : {version}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Language     : {language}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ThemeSlot    : {themeSlot}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"BgSlotKeys   : {bgOverlayKeys}");
            sb.AppendLine("Exception    :");
            sb.AppendLine(exception.ToString());
            sb.AppendLine();

            lock (UnhandledLogLock)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxUnhandledLogBytes)
                {
                    var rotated = Path.Combine(logsDir, "ui-unhandled.prev.log");
                    File.Move(logPath, rotated, overwrite: true);
                }

                File.AppendAllText(logPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return logPath;
        }
        catch
        {
            return null;
        }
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
