using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop;

public partial class App : System.Windows.Application
{
    public App() : this(true, DesktopLaunch.Parse(System.Environment.GetCommandLineArgs()[1..])) { }

    // Leave StartupUri unset until storage is usable. A resource-only host has no window.
    private readonly bool _launchMainWindow;
    private readonly DesktopLaunchMode _mode;
    internal WindowStartup StartupState { get; }
    internal App(bool launchMainWindow) : this(launchMainWindow, DesktopLaunchMode.Normal) { }

    private App(bool launchMainWindow, DesktopLaunchMode mode)
    {
        _launchMainWindow = launchMainWindow;
        _mode = mode;
        StartupState = new(mode);
        if (launchMainWindow && mode is DesktopLaunchMode.Normal or DesktopLaunchMode.Safe or DesktopLaunchMode.Software or DesktopLaunchMode.StartupCheck)
            LaunchReadiness.NotifyManagedEntered();
        // Before InitializeComponent, resource loading, and the first WPF window.
        if (mode is DesktopLaunchMode.Safe or DesktopLaunchMode.Software)
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    public const int MetricsSlot = 0;
    internal const int ExitCodeUiBeforeFrame = 29;
    internal bool StartupFaulted { get; private set; }
    private const long MaxUnhandledLogBytes = 2L * 1024 * 1024;
    private static readonly object UnhandledLogLock = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Diagnostic launches load real WPF resources and native SQLite but no preferences,
        // game library, network, tray icon or window. Exit codes are documented in tools/.
        if (_mode == DesktopLaunchMode.Invalid)
        {
            System.Environment.ExitCode = 2;
            Shutdown(2);
            return;
        }
        if (_mode == DesktopLaunchMode.StartupCheck)
        {
            System.Environment.ExitCode = StartupDiagnostics.Check(e.Args);
            Shutdown(System.Environment.ExitCode);
            return;
        }
        if (_mode == DesktopLaunchMode.UpdateHelper)
        {
            System.Environment.ExitCode = AppUpdateInstaller.RunHelper(e.Args);
            Shutdown(System.Environment.ExitCode);
            return;
        }
        // Hook before either shell loads. Resource-only test hosts must surface exceptions.
        if (_launchMainWindow) DispatcherUnhandledException += HandleDispatcherFailure;
        if (_mode == DesktopLaunchMode.Safe)
        {
            // A separate shell can open even if the selected data folder is unavailable.
            // Do not instantiate MainViewModel, stores, watchers, updater or tray icon.
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            base.OnStartup(e);
            ApplyReducedMotion(Resources, animationsEnabled: false);
            MainWindow = new SafeModeWindow();
            ObserveFirstFrame(MainWindow);
            MainWindow.Show();
            return;
        }
        if (_launchMainWindow && !AppDataPaths.TryPrepareForStartup(out var error))
        {
            // The update helper waits for a health signal. Do not leave it waiting on a dialog.
            StartupFaulted = true;
            if (e.Args.FirstOrDefault() is not (AppUpdateInstaller.BootCommand or AppUpdateInstaller.RollbackCommand)
                && !LaunchReadiness.IsObserved())
                System.Windows.MessageBox.Show(error, "L4D2 MOD Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            System.Environment.ExitCode = 28;
            Shutdown(System.Environment.ExitCode);
            return;
        }
        if (_launchMainWindow) StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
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
    }

    private void HandleDispatcherFailure(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        StartupFaulted = true;
        var logPath = _mode == DesktopLaunchMode.Safe ? null : TryWriteUnhandledExceptionLog(args.Exception);
        var (showDialog, exitCode) = StartupState.HandleUiError(args);

        if (showDialog)
        {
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
        }

        if (exitCode is int code)
        {
            System.Environment.ExitCode = code;
            Shutdown(code);
        }
    }

    internal void ObserveFirstFrame(Window window)
    {
        if (!_launchMainWindow) return;
        StartupState.ObserveFirstFrame(window);
        if (_mode is DesktopLaunchMode.Normal or DesktopLaunchMode.Software)
            window.ContentRendered += CheckPreviousUpdate;

        static void CheckPreviousUpdate(object? sender, EventArgs e)
        {
            if (sender is not Window owner) return;
            owner.ContentRendered -= CheckPreviousUpdate;
            if (UpdateSwap.FindUnconfirmed(AppContext.BaseDirectory) is not { } folder) return;
            var message = Loc.Pick(
                "发现上次更新留下的程序备份。更新或清理可能中断，请核对当前版本，保留以下目录。请勿直接运行备份。",
                "An update or its cleanup may have been interrupted. Check the installed version and keep this folder. Do not run the backup.");
            System.Windows.MessageBox.Show(owner, $"{message}\n{folder}", "L4D2 MOD Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal sealed class WindowStartup(DesktopLaunchMode mode)
    {
        internal bool FirstFrameObserved { get; private set; }
        private System.Diagnostics.Process? _updateHelper;

        internal string? PendingUpdateSignal
        {
            get;
            set
            {
                _updateHelper?.Dispose();
                _updateHelper = null;
                field = value;
            }
        }

        internal void BeginUpdateWait(string signalName, int helperId)
        {
            PendingUpdateSignal = signalName;
            try
            {
                _updateHelper = System.Diagnostics.Process.GetProcessById(helperId);
                // Pin the process object. A reused PID cannot keep the original wait alive.
                _ = _updateHelper.Handle;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Security.SecurityException)
            {
                PendingUpdateSignal = null;
            }
        }

        internal bool IsPendingUpdateHelperAlive()
        {
            if (PendingUpdateSignal is not { } name) return false;
            try
            {
                using var signal = EventWaitHandle.OpenExisting(name);
                if (!signal.WaitOne(0) && _updateHelper is { HasExited: false }) return true;
            }
            catch (Exception error) when (error is WaitHandleCannotBeOpenedException or InvalidOperationException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
            }
            PendingUpdateSignal = null;
            return false;
        }

        internal void ObserveFirstFrame(Window window)
        {
            window.ContentRendered += OnRendered;
            void OnRendered(object? sender, EventArgs e)
            {
                window.ContentRendered -= OnRendered;
                FirstFrameObserved = true;
                // Update and rollback have separate health/restored signals.
                if (mode != DesktopLaunchMode.UpdateBoot) LaunchReadiness.Notify();
            }
        }

        internal (bool ShowDialog, int? ExitCode) HandleUiError(DispatcherUnhandledExceptionEventArgs args)
        {
            args.Handled = true;
            if (!FirstFrameObserved)
                return (mode != DesktopLaunchMode.UpdateBoot && !LaunchReadiness.IsObserved(), ExitCodeUiBeforeFrame);

            // A modal dialog here would stall a waiting helper. Do not suppress
            // ordinary errors after the helper has gone away or been signalled.
            return IsPendingUpdateHelperAlive() ? (false, 1) : (true, null);
        }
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
