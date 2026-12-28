using System.IO;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Text_only_workshop_file_is_explained_in_both_languages_and_can_be_staged_off_safely()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                File.WriteAllText(env.ModAVpkPath, "此文件用来提示手动安装");
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var item = Assert.Single(vm.FilteredMods, m => m.WorkshopId == "8100001");
                Assert.True(item.IsTextOnly);
                Assert.False(item.IsNonVpkArchive);
                Assert.False(item.CanUnsubscribeDirectly);
                Assert.True(item.HasEffectiveProblem);
                await Language(vm, "zh-CN");
                Assert.Contains("纯文本", vm.LibraryIssueSummary);
                Assert.DoesNotContain("76561198000000088", vm.AccountText);
                Assert.Contains("7656***0088", vm.AccountText);
                Assert.Contains("纯文本", item.ProblemGuidance);
                Assert.DoesNotContain("损坏", item.CleanProblemText);
                await Language(vm, "en-US");
                Assert.Contains("Text-only", vm.LibraryIssueSummary);
                EnglishOnly(item.ProblemGuidance, item.CleanProblemText, item.EffectSubtitle, item.StatusLabel, item.FileIssueLabel);
                await vm.UnsubscribeWorkshopModCommand.ExecuteAsync(item);
                Assert.Equal(0, dialog.Count);
                vm.StageUnreadableModOffCommand.Execute(item);
                Assert.False(item.DraftEnabled);
                vm.EnableAllFilteredCommand.Execute(null);
                Assert.False(item.DraftEnabled);
                Assert.True(item.DiskEnabled);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Equal("此文件用来提示手动安装", File.ReadAllText(env.ModAVpkPath));
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
            }
        });
    }
}
