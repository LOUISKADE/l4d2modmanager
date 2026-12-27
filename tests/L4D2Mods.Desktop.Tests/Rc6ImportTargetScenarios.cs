using System.IO;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Packing;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void R03_switching_proxy_rebuilds_the_preview_even_for_a_manifest_without_payloads() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var game = env.Installation;
            var before = File.ReadAllBytes(game.AddonListPath);
            var proxy = Path.Combine(game.AddonsRoot, "_share_8100001.vpk");
            File.Copy(env.ModBVpkPath, proxy);
            var path = Path.Combine(env.RootDir, "choose-target.l4d2mods.json");
            File.WriteAllText(path, ModPackExporter.SerializeManifest(new ModPackManifest
            {
                Items = [MakeWorkshopItem("8100001", "Different copy", proxy)],
            }));
            await vm.LoadPackForImportAsync(path);
            Assert.False(vm.CanCommitImport);
            Assert.True(vm.ShowImportActions);
            Assert.Equal(1, vm.ImportBlockedOrDiffCount);
            async Task SelectMode(bool proxyMode)
            {
                vm.ImportWorkshopAsLocalProxy = proxyMode;
                for (var i = 0; i < 500 && vm.IsBusy; i++)
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                Assert.False(vm.IsBusy);
            }
            await SelectMode(true);
            Assert.True(vm.CanCommitImport);
            Assert.Equal(1, vm.ImportReuseCount);
            Assert.Equal(0, vm.ImportBlockedOrDiffCount);
            await SelectMode(false);
            Assert.False(vm.CanCommitImport);
            Assert.Equal(1, vm.ImportBlockedOrDiffCount);
            Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        });
}
