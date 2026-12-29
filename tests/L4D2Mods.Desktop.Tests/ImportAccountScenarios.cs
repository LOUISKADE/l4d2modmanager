using System.IO;
using System.Text.Json;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Conflicts;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Account_switch_stops_filtered_pack_confirmation_and_v2_patch_write(bool filtered)
    {
        RunOnStaAndWait(async () =>
        {
            var current = WorkshopTestAccount(101);
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog, readSessionAccount: _ => current);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                Assert.False(vm.NeedsAccountReview);
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                var manifest = new ModPackManifest
                {
                    SchemaVersion = 2, PackId = "account", Name = "account test",
                    Items = [MakeWorkshopItem("8100001", "A", env.ModAVpkPath) with { Enabled = false },
                        MakeWorkshopItem("8100002", "B", env.ModBVpkPath)],
                    OverrideRules = [new ModPackOverrideRule
                    {
                        WinnerKey = "workshop:8100002", ConflictPaths = ["materials/weapons/skin.vmt"],
                    }],
                };
                if (filtered)
                {
                    var path = Path.Combine(env.RootDir, "test.l4d2mods.json");
                    File.WriteAllText(path, JsonSerializer.Serialize(manifest, ManifestJson));
                    await vm.LoadPackForImportAsync(path);
                    vm.ImportSearch = "8100002";
                    Assert.Single(vm.VisibleImportItems);
                    Assert.True(vm.CanCommitImport);
                    var prompted = false;
                    dialog.Respond = () =>
                    {
                        prompted = true;
                        current = WorkshopTestAccount(202);
                        return Task.FromResult(ConfirmResult.Primary);
                    };
                    await vm.CommitLoadedPackCommand.ExecuteAsync(null);
                    Assert.True(prompted);
                    Assert.True(vm.NeedsAccountReview);
                    Assert.Null(vm.LastImportReceipt);
                }
                else
                {
                    current = WorkshopTestAccount(202);
                    var outcome = vm.ApplyImportedV2OrderAndOverrides(env.Installation, manifest, false, false);
                    Assert.Equal(0, outcome.AppliedOverrideRuleCount);
                    Assert.NotEmpty(outcome.Errors);
                }
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.False(File.Exists(Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName)));
                Assert.False(vm.IsBusy);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }
}
