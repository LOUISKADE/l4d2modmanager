using System.IO;
using L4D2Mods.Infrastructure.Scanning;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class SimulatedIndexFailure(string reason) : ILibraryScanCoordinator
    {
        public bool Healthy { get; set; }
        public TaskCompletionSource FaultReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReturnFault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
        {
            var path = Path.Combine(request.Installation.InstallRoot, "test-catalog.db");
            var outcome = await new LibraryScanCoordinator().ScanAsync(request with { DatabasePath = path }, cancellationToken);
            if (Healthy) return outcome;
            if (request.VerifyDigests)
            {
                FaultReady.TrySetResult();
                await ReturnFault.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            return outcome with { IndexResult = null, IsIndexReadOnly = true, WriteLockOwner = null, IndexUnavailableReason = reason };
        }
    }

    [Fact]
    public void IndexHealth_cancellation_after_fault_cannot_reuse_the_last_writable_snapshot()
    {
        RunOnStaAndWait(async () =>
        {
            var scanner = new SimulatedIndexFailure("storage") { Healthy = true };
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var bytes = File.ReadAllBytes(env.Installation.AddonListPath);
                vm.FilteredMods[0].DraftEnabled = false;
                Assert.True(vm.HasPendingChanges);
                scanner.Healthy = false;
                var checking = vm.VerifyLibraryIndexCommand.ExecuteAsync(null);
                await scanner.FaultReady.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
                vm.VerifyLibraryIndexCancelCommand.Execute(null);
                scanner.ReturnFault.SetResult();
                await checking;
                Assert.True(vm.IsReadOnlyMode);
                Assert.False(vm.CanLaunchGame);
                Assert.False(vm.CanEditAccountDraft);
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.Equal(bytes, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.True(vm.HasPendingChanges);
                scanner.Healthy = true;
                await vm.RefreshAllAsync();
                Assert.True(vm.CanEditAccountDraft);
            }
            finally { scanner.ReturnFault.TrySetResult(); vm.ShutdownOnExit(); }
        });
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
