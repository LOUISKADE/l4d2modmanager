using System.IO;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Rc6_R15_failed_inspection_refreshes_summary_and_toast_without_changing_the_original_error() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var file = Path.Combine(env.RootDir, "原始文件.l4d2mods.json");
            File.WriteAllText(file, "{");
            await vm.LoadPackForImportAsync(file);
            Assert.True(vm.LoadedPackInspectionFailed);
            Assert.False(vm.CanCommitImport);
            EnglishOnly(vm.ToastMessage, vm.LoadedPackSummary);
            Assert.Contains("validation failed", vm.ToastMessage);
            var log = Assert.Single(vm.DiagnosticLogs, s => s.StartsWith("[operation]", StringComparison.Ordinal));
            Assert.Contains("JSON", log);
            await Language(vm, "zh-CN");
            Assert.Contains("联机包校验失败", vm.ToastMessage);
            Assert.Contains("安全校验未通过", vm.LoadedPackSummary);
            await Language(vm, "en-US");
            EnglishOnly(vm.ToastMessage, vm.LoadedPackSummary);
            Assert.Contains(log, vm.DiagnosticLogs);
            Assert.Equal(Path.GetFileName(file), vm.LoadedPackFileName);
            Assert.False(vm.CanCommitImport);
            vm.ClearLoadedPackCommand.Execute(null);
            await Language(vm, "zh-CN");
            Assert.Null(vm.LoadedPackSummary);
            Assert.False(vm.LoadedPackInspectionFailed);
        });

    [Fact]
    public void Rc6_R15_unassigned_legacy_draft_notice_updates_in_both_languages()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var root = env.Installation.InstallRoot;
            var store = new WorkspaceStateStore(Path.Combine(env.RootDir, "appdata", "workspace_state.json"));
            store.Save(new WorkspaceStateSnapshot { DraftOverrides = new() { ["workshop:8100001"] = false } });
            Assert.True(store.TrySaveForInstallation(root,
                new WorkspaceStateSnapshot { IgnoredConflictKeys = ["memo"] }, store.LoadForInstallation(root).Baseline).Succeeded);
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "zh-CN");
                await vm.LoadAndIndexAsync(root);
                Assert.Contains("旧版全局草稿", vm.ToastMessage);
                await Language(vm, "en-US");
                EnglishOnly(vm.ToastMessage);
                Assert.Contains("earlier draft", vm.ToastMessage);
                await Language(vm, "zh-CN");
                Assert.Contains("旧版全局草稿", vm.ToastMessage);
                Assert.True(vm.HasUnassignedLegacyWorkspace);
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
            }
        });
    }
}
