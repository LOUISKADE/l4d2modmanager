using System.IO;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void R10_plugin_never_silently_installs_a_draft_selection() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var original = File.ReadAllBytes(env.Installation.AddonListPath);
            vm.FilteredMods[0].DraftEnabled = false;
            await vm.InstallVmtFixPluginCommand.ExecuteAsync(null);
            Assert.Contains("draft", vm.ToastMessage, StringComparison.OrdinalIgnoreCase);
            Assert.True(vm.HasPendingChanges);
            Assert.False(vm.IsVmtFixInstalled);
            Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            await Language(vm, "zh-CN");
            Assert.Contains("草稿", vm.ToastMessage, StringComparison.Ordinal);
        });
}
