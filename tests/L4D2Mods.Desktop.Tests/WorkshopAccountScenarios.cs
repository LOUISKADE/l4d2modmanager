using System.Globalization;
using System.IO;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static AccountScope WorkshopTestAccount(uint id) => new()
    {
        SteamId64 = (AccountScope.IndividualIdBase + id).ToString(CultureInfo.InvariantCulture),
        Confidence = AccountConfidence.High, Evidence = "offline-workshop-fixture",
    };

    private static void WriteWorkshopSubscriptions(string root, string account, string item)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "userdata", account, "ugc"));
        File.WriteAllText(Path.Combine(dir.FullName, "550_subscriptions.vdf"),
            $"\"subscriptions\" {{ \"0\" {{ \"publishedfileid\" \"{item}\" }} }}");
    }

    [Theory]
    [InlineData("other-only")]
    [InlineData("switch")]
    [InlineData("late-response")]
    public void WorkshopAccount_pending_queue_only_uses_the_active_session_and_rejects_late_results(string scenario)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var game = env.Installation;
            var current = WorkshopTestAccount(101);
            if (scenario != "other-only") WriteWorkshopSubscriptions(env.RootDir, "101", "9100011");
            WriteWorkshopSubscriptions(env.RootDir, "202", "9100022");
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = new List<string>();
            async Task<WorkshopSyncResult> Fetch(IReadOnlyList<string> ids, CancellationToken _)
            {
                requested.AddRange(ids);
                if (scenario == "late-response" && ids.Contains("9100011"))
                {
                    held.TrySetResult();
                    await release.Task; // Deliberately ignore cancellation, like an already completed HTTP response.
                }
                return new WorkshopSyncResult
                {
                    NetworkSucceeded = true, Requested = ids.Count, UpdatedCount = ids.Count,
                    Items = ids.ToDictionary(id => id, id => new WorkshopItemMetadata
                    {
                        WorkshopId = id, Title = "Test " + id, FileSize = 256,
                        // Shared disk files can be outdated without being this user's subscriptions.
                        TimeUpdatedUnix = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds(),
                    }),
                };
            }
            var vm = new MainViewModel(null, detectGame: _ => new GameDetectionResult
                {
                    SteamRoot = env.RootDir, GameRunState = GameRunState.NotRunning, Preferred = game,
                    Candidates = [game], Diagnostics = [], Account = current,
                },
                readSessionAccount: _ => current,
                watchController: new NoOpWatchController(), dialogService: new AutoConfirmDialogService(),
                workspaceStateStore: new WorkspaceStateStore(Path.Combine(env.RootDir, "ws.json")),
                profileStore: new ProfileStore(Path.Combine(env.RootDir, "pf.json")),
                scanCoordinator: new IsolatedScanCoordinator(Path.Combine(env.RootDir, "account-catalog.db")),
                activityLog: new InMemoryActivityLog(), shellService: env.Shell,
                workDirectory: Path.Combine(env.RootDir, "account-state"), fetchWorkshopMetadata: Fetch);
            try
            {
                await vm.LoadAndIndexAsync(game.InstallRoot);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var sync = vm.SyncWorkshopMetadataCommand.ExecuteAsync(null);
                if (scenario == "late-response")
                    Assert.Same(held.Task, await Task.WhenAny(held.Task, sync));
                else await sync;
                Assert.DoesNotContain("9100022", requested);
                if (scenario == "other-only")
                {
                    Assert.Empty(vm.PendingSyncItems);
                    Assert.False(vm.HasPendingSync);
                    return;
                }
                if (scenario == "switch")
                    Assert.Equal("9100011", Assert.Single(vm.PendingSyncItems).WorkshopId);

                current = WorkshopTestAccount(202);
                await vm.LoadAndIndexAsync(game.InstallRoot);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                release.TrySetResult();
                await sync;
                Assert.Empty(vm.PendingSyncItems);
                Assert.Empty(vm.PendingSyncBannerText);
                Assert.False(vm.HasPendingSync);
                await vm.SyncWorkshopMetadataCommand.ExecuteAsync(null);
                Assert.Equal("9100022", Assert.Single(vm.PendingSyncItems).WorkshopId);
            }
            finally
            {
                release.TrySetResult();
                vm.ShutdownOnExit();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }

    private sealed class AccountWorkshopClient : ISteamUgcClient
    {
        public int Starts { get; private set; }
        public int Requests { get; private set; }
        public bool TryInit(uint appId, out string? error) { Starts++; error = null; return true; }
        public ulong? GetCurrentUserSteamId64() => AccountScope.IndividualIdBase + 202;
        public void PumpCallbacks() { }
        public uint GetItemState(ulong id) => 0;
        public void Shutdown() { }
        public Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = false });
        }
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct) =>
            SubscribeAndAwaitAsync(id, timeout, ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WorkshopAccount_switch_during_confirmation_or_live_session_mismatch_sends_no_request(
        bool unsubscribe, bool switchInDialog)
    {
        RunOnStaAndWait(async () =>
        {
            var service = new AccountWorkshopClient();
            var current = new AccountScope
            {
                SteamId64 = "76561198000000088", Confidence = AccountConfidence.High, Evidence = "r2-test",
            };
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(steamClient: service, dialogService: dialog,
                readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var file = Path.Combine(env.RootDir, "share.l4d2mods.json");
                var manifest = new ModPackManifest
                {
                    SchemaVersion = 2, PackId = "session-test", Name = "Missing item",
                    Items = [MakeWorkshopItem("8100003", "Missing item", env.ModAVpkPath) with
                    {
                        Members = [new ModPackMember
                        {
                            Name = "8100003.vpk", Role = "vpk", Bytes = 24681357, Sha256 = new string('e', 64),
                        }],
                    }],
                };
                File.WriteAllText(file, JsonSerializer.Serialize(manifest, ManifestJson));
                await vm.LoadPackForImportAsync(file);
                Assert.True(vm.HasSubscribableItems);
                var prompted = false;
                dialog.Respond = () =>
                {
                    prompted = true;
                    if (switchInDialog) current = WorkshopTestAccount(202);
                    return Task.FromResult(ConfirmResult.Primary);
                };
                var original = File.ReadAllBytes(env.Installation.AddonListPath);
                if (unsubscribe)
                    await vm.UnsubscribeWorkshopModCommand.ExecuteAsync(vm.FilteredMods.First(m => m.CanUnsubscribeDirectly));
                else
                    await vm.SubscribeMissingOnSteamCommand.ExecuteAsync(null);
                Assert.True(prompted);
                Assert.Equal(switchInDialog ? 0 : 1, service.Starts);
                Assert.Equal(0, service.Requests);
                Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.True(File.Exists(env.ModAVpkPath));
                Assert.Null(vm.SubscriptionNotice);
                Assert.False(vm.IsBusy);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
