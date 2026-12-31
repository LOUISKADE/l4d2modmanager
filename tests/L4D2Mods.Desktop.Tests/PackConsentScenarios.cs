using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Pack356_explicit_null_title_is_searchable_and_export_controls_have_names()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                window.Show();
                var path = Path.Combine(env.RootDir, "null.l4d2mods.json");
                File.WriteAllText(path, """{"items":[{"key":"local:abc","title":null},{"key":"local:def"}]}""");
                await vm.LoadPackForImportAsync(path);
                Assert.False(vm.LoadedPackInspectionFailed);
                vm.ImportSearch = "ABC";
                Assert.Equal("local:abc", Assert.Single(vm.VisibleImportItems).Title);
                vm.ImportSearch = "def";
                Assert.Equal("local:def", Assert.Single(vm.VisibleImportItems).Title);
                vm.ResetImportFilterCommand.Execute(null);
                Assert.Equal(2, vm.VisibleImportItems.Count);

                vm.ShareSubTab = "Export";
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var input = Visuals<TextBox>(window).Single(t =>
                    t.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "ExportPackName");
                Assert.False(string.IsNullOrWhiteSpace(new TextBoxAutomationPeer(input).GetName()));
                var formats = Visuals<RadioButton>(window).Where(r => r.GroupName == "ExpMode")
                    .Select(r => new RadioButtonAutomationPeer(r).GetName()).ToList();
                Assert.All(formats, name => Assert.False(string.IsNullOrWhiteSpace(name)));
                Assert.Equal(2, formats.Distinct().Count());
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Pack356_latest_version_consent_is_cleared_even_when_replacing_a_pack_in_place()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var path = Path.Combine(env.RootDir, "missing.l4d2mods.json");
                async Task Load(string id)
                {
                    var pack = new ModPackManifest { Items = [new ModPackItem
                        { Key = "workshop:" + id, Source = "workshop", WorkshopId = id }] };
                    File.WriteAllText(path, JsonSerializer.Serialize(pack, ManifestJson));
                    await vm.LoadPackForImportAsync(path);
                    Assert.Equal(1, vm.MissingWorkshopCountInLoadedPack);
                }

                await Load("8100003");
                vm.AllowLatestWorkshopVersion = true;
                await Load("8100004");
                Assert.False(vm.AllowLatestWorkshopVersion);
                vm.AllowLatestWorkshopVersion = true;
                vm.ClearLoadedPackCommand.Execute(null);
                Assert.False(vm.AllowLatestWorkshopVersion);
                await Load("8100005");
                Assert.False(vm.AllowLatestWorkshopVersion);
                vm.AllowLatestWorkshopVersion = true;
                File.WriteAllText(path, "{");
                await vm.LoadPackForImportAsync(path);
                Assert.True(vm.LoadedPackInspectionFailed);
                Assert.False(vm.AllowLatestWorkshopVersion);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Pack356_two_downloads_keep_the_original_policy_then_allow_an_explicit_retry()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            var game = env.Installation;
            var bytes = File.ReadAllBytes(env.ModAVpkPath);
            var ids = new[] { "8100003", "8100004" };
            var pack = new ModPackManifest
            {
                Items = ids.Select(id => new ModPackItem
                {
                    Key = "workshop:" + id, Source = "workshop", WorkshopId = id,
                    Members = [new ModPackMember { Name = id + ".vpk", Bytes = bytes.Length, Sha256 = new string('a', 64) }],
                }).ToArray(),
            };
            var path = Path.Combine(env.RootDir, "batch.l4d2mods.json");
            File.WriteAllText(path, JsonSerializer.Serialize(pack, ManifestJson));
            var before = File.ReadAllBytes(game.AddonListPath);
            var handler = new OfflinePackHandler(bytes);
            using var http = new HttpClient(handler);
            try
            {
                await vm.LoadAndIndexAsync(game.InstallRoot);
                window.Show();
                await vm.LoadPackForImportAsync(path);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(2, vm.MissingWorkshopCountInLoadedPack);
                var box = Visuals<CheckBox>(window).Single(c =>
                    c.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == nameof(vm.AllowLatestWorkshopVersion));
                Assert.True(box.IsEnabled && box.IsVisible);
                // Keep the real batch, prefetcher, VPK validation, disk transaction and reload.
                // Substitute only external calls, with no production switch for bypassing the CDN.
                const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
                var service = typeof(MainViewModel).GetField("_prefetcher", fields)!.GetValue(vm);
                typeof(WorkshopPrefetcher).GetField("_http", fields)!.SetValue(service, http);
                Task<WorkshopSyncResult> Metadata(IReadOnlyList<string> requested, CancellationToken _) =>
                    Task.FromResult(new WorkshopSyncResult
                    {
                        NetworkSucceeded = true, Requested = requested.Count, UpdatedCount = requested.Count,
                        Items = requested.ToDictionary(id => id, id => new WorkshopItemMetadata
                        {
                            WorkshopId = id, Title = id, FileUrl = "https://fixture.steamusercontent.com/" + id,
                            FileSize = bytes.Length,
                        }),
                    });
                typeof(MainViewModel).GetField("_fetchWorkshopMetadata", fields)!.SetValue(vm,
                    (Func<IReadOnlyList<string>, CancellationToken, Task<WorkshopSyncResult>>)Metadata);

                var downloading = vm.DownloadMissingFromLoadedPackCommand.ExecuteAsync(null);
                await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                var disabled = !box.IsEnabled;
                vm.AllowLatestWorkshopVersion = true; // Even a late VM change cannot relax the second request.
                handler.Resume.SetResult();
                await downloading;
                Assert.Equal(2, handler.Calls);
                Assert.All(ids, id => Assert.False(File.Exists(Path.Combine(game.WorkshopAddonsRoot, id + ".vpk"))));
                Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
                Assert.True(disabled);
                Assert.False(vm.AllowLatestWorkshopVersion);
                Assert.True(box.IsEnabled);
                ((IToggleProvider)new CheckBoxAutomationPeer(box)).Toggle();
                Assert.True(vm.AllowLatestWorkshopVersion);
                await vm.DownloadMissingFromLoadedPackCommand.ExecuteAsync(null);
                Assert.Equal(4, handler.Calls);
                Assert.All(ids, id => Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.WorkshopAddonsRoot, id + ".vpk"))));
                Assert.False(vm.AllowLatestWorkshopVersion);
                Assert.Equal(0, vm.MissingWorkshopCountInLoadedPack);
            }
            finally { handler.Resume.TrySetResult(); window.Close(); }
        });
    }

    private sealed class OfflinePackHandler(byte[] data) : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage { Content = new ByteArrayContent(data) };
        }
    }
}
