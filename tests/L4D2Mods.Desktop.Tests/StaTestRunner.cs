using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Xunit;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// 专用单线程 WPF STA 测试宿主（v3.0 Phase 0）：
/// 1) 在模块初始化阶段即强制隔离 L4D2MODS_DATA_DIR 与 LOCALAPPDATA 到临时目录，绝不触碰真实用户数据；
/// 2) 维护单个后台 STA 线程 + Dispatcher 消息泵；
/// 3) 确保 <see cref="Application.Current"/> 单例为真实 <see cref="L4D2Mods.Desktop.App"/> 并完成 <c>App.xaml</c> 资源字典加载。
/// </summary>
internal static class StaTestRunner
{
    private static readonly object InitGate = new();
    private static readonly object RunGate = new();
    private static string? _isolatedRoot;
    private static Dispatcher? _dispatcher;
    private static bool _appLoaded;

    [ModuleInitializer]
    internal static void InitializeIsolatedEnvironment()
    {
        EnsureIsolatedEnvironment();
    }

    public static string IsolatedDataRoot => EnsureIsolatedEnvironment();

    private static string EnsureIsolatedEnvironment()
    {
        lock (InitGate)
        {
            if (_isolatedRoot is not null)
            {
                return _isolatedRoot;
            }

            // Never reuse an inherited data path, even if the user's portable copy
            // lives under TEMP. Workshop HTTP must also be inert in resource-only tests.
            // Injected handlers still work and no system or user proxy settings change.
            System.Net.Http.HttpClient.DefaultProxy = new System.Net.WebProxy("http://127.0.0.1:1");
            var tempRoot = Path.GetFullPath(Path.GetTempPath());
            var root = Path.Combine(tempRoot, $"l4d2mods-desktop-tests-{Guid.NewGuid():N}");
            var dataDir = Path.Combine(root, "data");
            var localAppData = Path.Combine(root, "local");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(localAppData);

            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", dataDir);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", localAppData);
            _isolatedRoot = dataDir;
            return _isolatedRoot;
        }
    }

    public static void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Run(() =>
        {
            action();
            return true;
        });
    }

    public static T Run<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureIsolatedEnvironment();
        var dispatcher = EnsureStaDispatcher();

        Exception? captured = null;
        T result = default!;

        // 防止并发调用在某测试内部 Pump DispatcherFrame 时重入交错污染 Application.Current 与工作集测量
        lock (RunGate)
        {
            dispatcher.Invoke(() =>
            {
                try
                {
                    EnsureApplicationLoadedOnSta();
                    result = func();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });
        }

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        return result;
    }

    private static Dispatcher EnsureStaDispatcher()
    {
        lock (InitGate)
        {
            if (_dispatcher is not null)
            {
                return _dispatcher;
            }

            var ready = new ManualResetEventSlim(false);
            Dispatcher? created = null;

            var thread = new Thread(() =>
            {
                created = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(created));
                ready.Set();
                Dispatcher.Run();
            })
            {
                Name = "L4D2Mods.Desktop.Tests.STA",
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            ready.Wait();
            _dispatcher = created ?? throw new InvalidOperationException("无法启动 WPF STA 测试 Dispatcher。");
            return _dispatcher;
        }
    }

    private static void EnsureApplicationLoadedOnSta()
    {
        if (_appLoaded && Application.Current is not null)
        {
            return;
        }

        if (Application.Current is null)
        {
            var app = new L4D2Mods.Desktop.App(launchMainWindow: false)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
            };
            app.InitializeComponent();
            Assert.Null(app.StartupUri);
            var workshop = new Uri("https://api.steampowered.com/");
            var proxy = System.Net.Http.HttpClient.DefaultProxy;
            Assert.False(proxy.IsBypassed(workshop));
            Assert.True(proxy.GetProxy(workshop)?.IsLoopback);
            Assert.Empty(app.Windows.Cast<Window>());
        }

        _appLoaded = true;
    }
}
