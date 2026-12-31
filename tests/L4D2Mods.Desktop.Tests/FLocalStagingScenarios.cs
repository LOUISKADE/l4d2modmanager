using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class LocalStagingClient : ISteamUgcClient
    {
        public string SubscriptionsPath { get; set; } = "";
        public int Requests { get; private set; }
        public bool TryInit(uint appId, out string? error) { error = null; return appId == 550; }
        public ulong? GetCurrentUserSteamId64() => AccountScope.IndividualIdBase + 101;
        public void PumpCallbacks() { }
        public uint GetItemState(ulong id) => 0;
        public void Shutdown() { }
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct)
        {
            Assert.Equal(8100001UL, id);
            Requests++;
            File.WriteAllText(SubscriptionsPath, "\"UGC\" { \"subscriptions\" { } }");
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        }
    }

    [Fact]
    public void Workshop_cleanup_keeps_a_numeric_sibling_enabled_after_desktop_rescan()
    {
        RunOnStaAndWait(async () =>
        {
            var client = new LocalStagingClient();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: new PatchDialog(),
                steamClient: client, readSessionAccount: _ => WorkshopTestAccount(101), defaultOverrides: true);
            WriteWorkshopSubscriptions(env.RootDir, "101", "8100001");
            client.SubscriptionsPath = Path.Combine(env.RootDir, "userdata", "101", "ugc", "550_subscriptions.vdf");
            var vm = env.ViewModel;
            var game = env.Installation;
            var sibling = Path.Combine(game.WorkshopAddonsRoot, "8100001_001.vpk");
            File.Move(env.ModBVpkPath, sibling);
            var original = File.ReadAllBytes(sibling);
            File.WriteAllText(game.AddonListPath, """
                "AddonList"
                {
                    "workshop\8100001.vpk" "0"
                    "workshop\8100001_001.vpk" "1"
                }
                """);
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var target = Assert.Single(vm.FilteredMods, m => m.StableKey == "workshop:8100001");
                var other = Assert.Single(vm.FilteredMods, m => m.WorkshopId is null);
                Assert.True(other.DraftEnabled);
                Assert.False(other.CanUnsubscribeDirectly);
                Assert.Contains(Path.GetFileName(sibling), other.SubtitleText);
                await vm.UnsubscribeWorkshopModCommand.ExecuteAsync(target);
                Assert.Equal(1, client.Requests);
                Assert.False(File.Exists(env.ModAVpkPath), vm.ToastMessage);
                Assert.Equal(original, File.ReadAllBytes(sibling));
                Assert.True(new AddonListReader().Read(game.AddonListPath).Find(@"workshop\8100001_001.vpk")!.Enabled);
                var remaining = Assert.Single(vm.FilteredMods);
                Assert.Equal(other.StableKey, remaining.StableKey);
                Assert.True(remaining.DraftEnabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void FLocalStaging_retained_proxy_exposes_a_real_restore_button_before_and_after_redownload()
    {
        RunOnStaAndWait(async () =>
        {
            var client = new LocalStagingClient();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: new PatchDialog(),
                steamClient: client, readSessionAccount: _ => WorkshopTestAccount(101), defaultOverrides: true);
            WriteWorkshopSubscriptions(env.RootDir, "101", "8100001");
            client.SubscriptionsPath = Path.Combine(env.RootDir, "userdata", "101", "ugc", "550_subscriptions.vdf");
            var vm = env.ViewModel;
            var game = env.Installation;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                await vm.SyncLocalStagingPluginCommand.ExecuteAsync(null);
                Assert.True(vm.IsLocalStagingActive, vm.ToastMessage);
                var original = File.ReadAllBytes(env.ModAVpkPath);
                File.Delete(env.ModAVpkPath);
                await vm.DisableLocalStagingPluginCommand.ExecuteAsync(null);
                var proxyPath = Path.Combine(game.AddonsRoot, "_lm_8100001.vpk");
                Assert.False(vm.IsLocalStagingActive, vm.ToastMessage);
                Assert.Equal(original, File.ReadAllBytes(proxyPath));
                Assert.True(vm.HasLocalStagingRecords);
                Assert.False(new AddonListReader().Read(game.AddonListPath).Find("_lm_8100001.vpk")!.Enabled);
                var window = NewHiddenWindow(vm);
                try
                {
                    vm.ActiveSection = "Diagnostics";
                    var page = Assert.IsType<Grid>(window.FindName("PageHost"));
                    var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    async Task<Button> RestoreButton()
                    {
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        root.Measure(new Size(1280, 840));
                        root.Arrange(new Rect(0, 0, 1280, 840));
                        root.UpdateLayout();
                        return Assert.Single(Visuals<Button>(page), b => b.Command == vm.DisableLocalStagingPluginCommand);
                    }

                    Assert.Equal(Visibility.Visible, (await RestoreButton()).Visibility);
                    File.WriteAllBytes(env.ModAVpkPath, original);
                    await vm.RefreshAllAsync();
                    async Task Unsubscribe()
                    {
                        var mod = vm.FilteredMods.Single(m => m.StableKey == "workshop:8100001");
                        await vm.UnsubscribeWorkshopModCommand.ExecuteAsync(mod);
                    }
                    await Unsubscribe();
                    Assert.Equal(0, client.Requests);
                    Assert.Equal(original, File.ReadAllBytes(env.ModAVpkPath));

                    var restored = await RestoreButton();
                    Assert.Equal(Visibility.Visible, restored.Visibility);
                    Assert.True(restored.IsEnabled);
                    var command = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(restored.Command);
                    await command.ExecuteAsync(null);
                    Assert.False(vm.HasLocalStagingRecords, vm.ToastMessage);
                    Assert.False(File.Exists(proxyPath), vm.ToastMessage);
                    Assert.Equal(original, File.ReadAllBytes(env.ModAVpkPath));
                    Assert.Equal(Visibility.Collapsed, (await RestoreButton()).Visibility);
                    await Unsubscribe();
                    Assert.Equal(1, client.Requests);
                    Assert.False(File.Exists(env.ModAVpkPath), vm.ToastMessage);
                    Assert.True(File.Exists(env.ModBVpkPath));
                }
                finally { window.Close(); }
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
