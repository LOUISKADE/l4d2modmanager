using System.IO;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Rc6_R14_failed_downloads_keep_all_ids_and_reasons_after_rescan_and_pack_reload()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var game = env.Installation;
            var config = File.ReadAllBytes(game.AddonListPath);
            string[] ids = ["8100003", "8100004", "8100005"];
            var manifest = new ModPackManifest
            {
                SchemaVersion = 2, PackId = "offline", Name = "No download URL",
                Items = ids.Select(id =>
                {
                    var sample = Path.Combine(env.RootDir, id + ".vpk");
                    File.WriteAllText(sample, "missing workshop item " + id);
                    return MakeWorkshopItem(id, "Missing " + id, sample);
                }).ToArray(),
            };
            var file = Path.Combine(env.RootDir, "missing.l4d2mods.json");
            File.WriteAllText(file, JsonSerializer.Serialize(manifest, ManifestJson));
            var calls = 0;
            var vm = new MainViewModel(null,
                detectGame: _ => new GameDetectionResult
                {
                    Preferred = game, Candidates = [game], Diagnostics = [], Account = AccountScope.Unknown("fixture"),
                    GameRunState = GameRunState.NotRunning,
                },
                watchController: new NoOpWatchController(),
                workspaceStateStore: new WorkspaceStateStore(Path.Combine(env.RootDir, "workspace.json")),
                profileStore: new ProfileStore(Path.Combine(env.RootDir, "profiles.json")),
                scanCoordinator: new IsolatedScanCoordinator(Path.Combine(env.RootDir, "catalog.db")),
                activityLog: new InMemoryActivityLog(),
                shellService: env.Shell,
                workDirectory: Path.Combine(env.RootDir, "state"),
                fetchWorkshopMetadata: (requested, _) =>
                {
                    calls++;
                    Assert.Equal(ids, requested);
                    // An all-failed batch must also reload the import preview.
                    File.WriteAllText(file, JsonSerializer.Serialize(manifest with { Name = "Refreshed pack" }, ManifestJson));
                    return Task.FromResult(new WorkshopSyncResult
                    {
                        NetworkSucceeded = true, Requested = ids.Length, UpdatedCount = ids.Length,
                        Items = ids.ToDictionary(id => id,
                            id => new WorkshopItemMetadata { WorkshopId = id, Title = "Title " + id }),
                    });
                });
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "en-US");
                await vm.LoadAndIndexAsync(game.InstallRoot);
                await vm.LoadPackForImportAsync(file);
                Assert.Equal(ids.Length, vm.MissingWorkshopCountInLoadedPack);
                await vm.DownloadMissingFromLoadedPackCommand.ExecuteAsync(null);
                Assert.Equal(1, calls);
                Assert.Equal("Refreshed pack", vm.LoadedPackName);
                Assert.Equal(ids.Length, vm.MissingWorkshopCountInLoadedPack);
                Assert.Contains("Failed 3", vm.ToastMessage);
                Assert.Contains("diagnostic log", vm.ToastMessage);
                foreach (var id in ids)
                {
                    Assert.Contains(vm.DiagnosticLogs, line => line.StartsWith("[prefetch]", StringComparison.Ordinal) &&
                        line.Contains(id, StringComparison.Ordinal) && line.Contains("No official CDN link", StringComparison.Ordinal));
                }
                await Language(vm, "zh-CN");
                Assert.Contains("失败 3 项", vm.ToastMessage);
                Assert.Equal(config, File.ReadAllBytes(game.AddonListPath));
                Assert.Empty(env.Shell.Opened);
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }
}
