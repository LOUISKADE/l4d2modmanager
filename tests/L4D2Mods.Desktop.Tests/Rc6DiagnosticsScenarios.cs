using System.Globalization;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Diagnostics;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void R09_old_memory_diagnosis_projects_a_bilingual_warning_without_mutating_the_report()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Diagnostics");
            var original = SampleDiagnosticReport() with
            {
                ExitCode = 0, PeakVirtualMemoryMb = 2860, KeyErrorLines = [], SuspectMods = [],
                PrimaryCauseTitle = "32 位进程内存耗尽闪退 (OOM)",
            };
            vm.LatestCrashReport = original;
            foreach (var language in new[] { "zh-CN", "en-US", "zh-CN" })
            {
                vm.SelectLanguageCommand.Execute(language);
                Assert.Equal(Tone.Pending, vm.LatestCrashTone);
                var expected = language == "en-US" ? "Memory warning" : CrashAnalyzer.MemoryWarningTitle;
                Assert.Equal(expected, vm.LatestCrashBadgeText);
                Assert.Equal(expected, vm.DisplayedCrashReport!.PrimaryCauseTitle);
                Assert.False(vm.DisplayedCrashReport.IsAbnormalExit);
                Assert.Same(original, vm.LatestCrashReport);
            }
            vm.LatestCrashReport = original with
            {
                IsAbnormalExit = true, PeakVirtualMemoryMb = 100,
                PrimaryCauseTitle = "游戏引擎报错，异常退出", KeyErrorLines = ["no engine error detected"],
            };
            Assert.NotEqual(Tone.Danger, vm.LatestCrashTone);
            Assert.False(vm.DisplayedCrashReport!.IsAbnormalExit);
        });
    }

    [Fact]
    public void R16_diagnostics_keep_ascii_exit_code_in_both_languages()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Diagnostics");
            var previous = CultureInfo.CurrentCulture;
            var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            custom.NumberFormat.NegativeSign = "CUSTOM-";
            try
            {
                CultureInfo.CurrentCulture = custom;
                vm.LatestCrashReport = SampleDiagnosticReport() with
                {
                    ExitCode = -42, KeyErrorLines = [], SuspectMods = [], IsAbnormalExit = true,
                };
                foreach (var language in new[] { "zh-CN", "en-US" })
                {
                    vm.SelectLanguageCommand.Execute(language);
                    var text = vm.DisplayedCrashReport!.PrimaryCauseExplanation;
                    Assert.Contains("-42", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("CUSTOM-", text, StringComparison.Ordinal);
                }
            }
            finally { CultureInfo.CurrentCulture = previous; }
        });
    }
}
