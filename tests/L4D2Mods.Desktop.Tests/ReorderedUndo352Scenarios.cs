using System.IO;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData("accept")]
    [InlineData("cancel")]
    [InlineData("content-changed")]
    public void Workshop352_single_row_only_offers_a_draft_for_an_identical_rewrite(string route)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                File.Delete(env.ModBVpkPath);
                File.WriteAllText(path, "\"AddonList\"\n{\n\"workshop\\8100001.vpk\" \"1\"\n}\n");
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.Single(vm.FilteredMods).DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply);
                var reader = new AddonListReader();
                var applied = reader.Read(path);
                Assert.False(Assert.Single(applied.Entries).Enabled);
                var mod = Assert.Single(vm.FilteredMods).Mod;
                var proof = ReorderedSwitchUndo.Capture(applied, [mod],
                    new Dictionary<string, bool> { ["workshop/8100001.vpk"] = true });
                Assert.NotNull(proof);
                Assert.Null(proof.Preview(env.Installation, applied));
                if (route == "content-changed") File.AppendAllText(path, "// external");
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddHours(-2));
                var stamp = File.GetLastWriteTimeUtc(path);
                var before = File.ReadAllBytes(path);
                dialog.Respond = () => Task.FromResult(route == "cancel" ? ConfirmResult.Cancel : ConfirmResult.Primary);
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(route == "content-changed" ? 0 : 1, dialog.Count);
                if (dialog.Last is { } request)
                {
                    Assert.Equal(ConfirmDefaultFocus.Cancel, request.EffectiveDefaultFocus);
                    Assert.DoesNotContain("重排", request.Message, StringComparison.Ordinal);
                    Assert.DoesNotContain("order changed", request.Message, StringComparison.OrdinalIgnoreCase);
                }
                Assert.Equal(route == "accept" ? 1 : 0, vm.PendingChangeCount);
                Assert.Equal(route == "accept", Assert.Single(vm.FilteredMods).DraftEnabled);
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("cancel")]
    [InlineData("package-changed")]
    [InlineData("changed-during-review")]
    public void Workshop352_external_rewrite_with_identical_content_requires_a_reviewed_draft(string route)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = false;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                var saved = File.ReadAllBytes(path);
                var stamp = File.GetLastWriteTimeUtc(path).AddHours(-2);
                File.SetLastWriteTimeUtc(path, stamp);
                if (route == "package-changed") File.AppendAllText(env.ModAVpkPath, "other");
                dialog.Respond = () =>
                {
                    if (route == "changed-during-review") File.AppendAllText(path, "// other");
                    return Task.FromResult(route == "cancel" ? ConfirmResult.Cancel : ConfirmResult.Primary);
                };
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(route == "package-changed" ? 0 : 1, dialog.Count);
                if (dialog.Last is { } review)
                    Assert.Equal(ConfirmDefaultFocus.Cancel, review.EffectiveDefaultFocus);
                Assert.Equal(route == "accept", vm.HasPendingChanges);
                if (route == "changed-during-review")
                    Assert.Equal(saved.Concat("// other"u8.ToArray()).ToArray(), File.ReadAllBytes(path));
                else
                {
                    Assert.Equal(saved, File.ReadAllBytes(path));
                    Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
                }
                if (route == "accept")
                {
                    Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                    Assert.Equal(1, vm.PendingChangeCount);
                }
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("stage-off")]
    [InlineData("stage-on")]
    [InlineData("cancel")]
    [InlineData("external-switch")]
    [InlineData("comment")]
    [InlineData("package")]
    [InlineData("new-draft")]
    [InlineData("game")]
    [InlineData("external-after-preview")]
    [InlineData("package-after-preview")]
    [InlineData("draft-after-preview")]
    public void Workshop352_reordered_list_can_only_offer_a_verified_inverse_draft(string route)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var originallyOn = route != "stage-off";
            try
            {
                if (!originallyOn)
                    File.WriteAllText(path, File.ReadAllText(path).Replace("8100001.vpk\"\t\t\"1\"", "8100001.vpk\"\t\t\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled = !originallyOn;
                await vm.ApplyDraftCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply);
                var reader = new AddonListReader();
                var editor = new AddonListEditor();
                var saved = reader.Read(path);
                var reorder = editor.ComputeReorder(saved, saved.Entries.Reverse().Select(e => e.Key).ToArray());
                Assert.True(reorder.Changed);
                File.WriteAllBytes(path, reorder.Bytes);
                void NewDraft() => vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled = false;
                switch (route)
                {
                    case "external-switch":
                        File.WriteAllBytes(path, editor.Compute(reader.Read(path), new Dictionary<string, bool>
                            { ["workshop/8100002.vpk"] = false }).Bytes);
                        break;
                    case "comment": File.AppendAllText(path, "// keep"); break;
                    case "package": File.AppendAllText(env.ModAVpkPath, "changed"); break;
                    case "new-draft": NewDraft(); break;
                    case "game": vm.IsGameRunning = true; break;
                }
                var beforeUndo = File.ReadAllBytes(path);
                dialog.Respond = () =>
                {
                    switch (route)
                    {
                        case "external-after-preview": File.AppendAllText(path, "// other"); break;
                        case "package-after-preview": File.AppendAllText(env.ModAVpkPath, "replacement"); break;
                        case "draft-after-preview": NewDraft(); break;
                    }
                    return Task.FromResult(route == "cancel" ? ConfirmResult.Cancel : ConfirmResult.Primary);
                };
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                var eligible = route is "stage-off" or "stage-on" or "cancel" || route.EndsWith("-after-preview", StringComparison.Ordinal);
                Assert.Equal(eligible ? 1 : 0, dialog.Count);
                if (route == "external-after-preview")
                    Assert.Equal(beforeUndo.Concat("// other"u8.ToArray()).ToArray(), File.ReadAllBytes(path));
                else Assert.Equal(beforeUndo, File.ReadAllBytes(path));
                if (route is "stage-off" or "stage-on")
                {
                    Assert.Equal(1, vm.PendingChangeCount);
                    Assert.Equal(originallyOn, vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                    Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                    await vm.ApplyDraftCommand.ExecuteAsync(null);
                    var applied = reader.Read(path);
                    Assert.Equal(originallyOn, applied.Find("workshop/8100001.vpk")!.Enabled);
                    Assert.True(applied.Find("workshop/8100002.vpk")!.Enabled);
                    Assert.Equal("workshop/8100002.vpk", applied.Entries.First().NormalizedKey);
                    await vm.RevertLastApplyCommand.ExecuteAsync(null);
                    Assert.Equal(beforeUndo, File.ReadAllBytes(path));
                }
                else
                {
                    Assert.Equal(route is "new-draft" or "draft-after-preview", vm.HasPendingChanges);
                    if (vm.HasPendingChanges)
                        Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                }
            }
            finally { vm.IsGameRunning = false; vm.ShutdownOnExit(); }
        });
    }
}
