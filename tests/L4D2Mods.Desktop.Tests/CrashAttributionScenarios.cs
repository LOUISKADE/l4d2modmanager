using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Diagnostics352_english_advice_does_not_blame_the_first_package_in_the_report()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var language = vm.CurrentLanguage;
            try
            {
                await Language(vm, "en-US");
                var sample = SampleDiagnosticReport();
                foreach (var title in new[] { "贴图材质 / DX9 渲染崩溃", "玩法脚本 / 服务端逻辑报错",
                             "联机一致性校验未通过 (sv_consistency)", "游戏异常退出（原因未确定）" })
                {
                    vm.LatestCrashReport = sample with
                    {
                        PrimaryCauseTitle = title, IsAbnormalExit = true, ExitCode = -1,
                        KeyErrorLines = ["Server is enforcing consistency for this file: models/items/test.mdl"],
                    };
                    var displayed = vm.DisplayedCrashReport!;
                    Assert.NotEqual(title, displayed.PrimaryCauseTitle);
                    Assert.DoesNotContain("用户命名", displayed.SuggestedAction, StringComparison.Ordinal);
                    Assert.Equal("用户命名", Assert.Single(displayed.SuspectMods).DisplayName);
                }
            }
            finally { await Language(vm, language); vm.ShutdownOnExit(); }
        });
    }
}
