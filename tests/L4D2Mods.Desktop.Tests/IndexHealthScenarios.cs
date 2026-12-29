using System.IO;
using L4D2Mods.Infrastructure.Scanning;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class SimulatedIndexFailure(string reason) : ILibraryScanCoordinator
    {
        public bool Healthy { get; set; }

        public async Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
        {
            var path = Path.Combine(request.Installation.InstallRoot, "test-catalog.db");
            var outcome = await new LibraryScanCoordinator().ScanAsync(request with { DatabasePath = path }, cancellationToken);
            if (Healthy) return outcome;
            return outcome with { IndexResult = null, IsIndexReadOnly = true, WriteLockOwner = null, IndexUnavailableReason = reason };
        }
    }

    [Theory]
    [InlineData("native-missing", "缺少 SQLite", "SQLite is missing")]
    [InlineData("native-incompatible", "不兼容", "incompatible")]
    [InlineData("initialization", "初始化失败", "Index setup failed")]
    [InlineData("storage", "索引读写失败", "Index access failed")]
    public void IndexHealth_live_snapshot_is_browsable_and_guarded_until_refresh(string code, string zh, string en)
    {
        RunOnStaAndWait(async () =>
        {
            var scanner = new SimulatedIndexFailure(code);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner: scanner);
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "zh-CN");
                var original = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.True(vm.IsReadOnlyMode);
                Assert.True(vm.HasTrustedSnapshot);
                Assert.Equal(2, vm.FilteredMods.Count);
                Assert.Contains(zh, vm.StatusLine);
                Assert.DoesNotContain("另一个进程", vm.StatusLine);
                Assert.False(vm.CanLaunchGame);
                Assert.False(vm.CanEditAccountDraft);
                vm.FilteredMods[0].DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Empty(env.Shell.Opened);
                await Language(vm, "en-US");
                await vm.RefreshAllAsync();
                Assert.Contains(en, vm.StatusLine);
                Assert.DoesNotContain("Another process", vm.StatusLine);
                scanner.Healthy = true;
                await vm.RefreshAllAsync();
                Assert.False(vm.IsReadOnlyMode);
                Assert.True(vm.CanEditAccountDraft);
                Assert.Equal(2, vm.FilteredMods.Count);
                Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }
}
