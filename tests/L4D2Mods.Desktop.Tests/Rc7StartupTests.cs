using System.IO;
using System.Windows;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rc7_startup_does_not_confirm_until_initial_detection_finishes(bool fail)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            using var gate = new ManualResetEventSlim(false);
            var token = TestContext.Current.CancellationToken;
            var vm = new MainViewModel(null, detectGame: _ =>
            {
                if (!gate.Wait(TimeSpan.FromSeconds(15), token)) throw new TimeoutException();
                if (fail) throw new IOException("delayed detection failure");
                return new GameDetectionResult { Preferred = null, Candidates = [], Diagnostics = [],
                    Account = AccountScope.Unknown("fixture") };
            }, watchController: new NoOpWatchController(),
                workspaceStateStore: new WorkspaceStateStore(Path.Combine(env.RootDir, "workspace.json")),
                profileStore: new ProfileStore(Path.Combine(env.RootDir, "profiles.json")),
                activityLog: new InMemoryActivityLog(), workDirectory: Path.Combine(env.RootDir, "state"));
            var window = new MainWindow(vm, enableAutoLoad: true, enableTrayIcon: false)
            {
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(vm.IsBusy);
                Assert.Null(window.InitialLoadSucceeded);
                gate.Set();
                for (int i = 0; i < 400 && window.InitialLoadSucceeded is null; i++) await Task.Delay(10, token);
                Assert.Equal(!fail, window.InitialLoadSucceeded);
            }
            finally
            {
                gate.Set();
                window.Close();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }
}
