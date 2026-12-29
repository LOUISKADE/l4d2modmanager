using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Desktop.Views.Shell;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Watching;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static AddonWatchBatch ListChange(DesktopTestEnv env) => new()
    {
        NormalizedInstallRoot = env.RootDir,
        Sequence = 1,
        DetectedUtc = DateTimeOffset.UtcNow,
        HasAddonListChange = true,
        HasVpkChanges = false,
        HasOverflowRescan = false,
        HasSourceWarning = false,
        OnlySelfManagedPatch = false
    };

    // Exercise both real XAML buttons without presenting a window. IsVisible is
    // always false off-screen, so inspect Visibility up to the host instead.
    private static async Task AssertRefreshButtons(ToastHost host, int expected)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        host.Measure(new Size(800, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        var vm = (MainViewModel)host.DataContext;
        var buttons = Visuals<Button>(host).Where(b => b.Command == vm.RefreshAllCommand).ToList();
        Assert.Equal(2, buttons.Count);
        Assert.Equal(expected, buttons.Count(Displayed));

        static bool Displayed(DependencyObject? visual)
        {
            for (; visual is not null; visual = VisualTreeHelper.GetParent(visual))
                if (visual is UIElement element && element.Visibility != Visibility.Visible) return false;
            return true;
        }
    }

    [Fact]
    public void Notice352_keep_rejects_concurrent_changes_without_reporting_success()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var path = env.Installation.AddonListPath;
            var active = File.ReadAllText(path);
            try
            {
                File.WriteAllText(path, active.Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, active);
                await vm.RefreshAllAsync();
                dialog.Respond = () =>
                {
                    File.AppendAllText(path, "// external change");
                    return Task.FromResult(ConfirmResult.Secondary);
                };
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal(1, dialog.Count);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.Equal(active + "// external change", File.ReadAllText(path));
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Notice352_review_reactivation_and_missing_override_in_separate_steps(bool keep)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            var path = env.Installation.AddonListPath;
            var active = File.ReadAllText(path);
            var disabled = active.Replace("\"1\"", "\"0\"", StringComparison.Ordinal);
            const string patch = ConflictOverrideService.PatchFileName;
            try
            {
                File.Copy(env.ModAVpkPath, PatchFile(env));
                File.WriteAllText(path, disabled.Replace("{", $"{{\r\n\t\"{patch}\"\t\t\"1\"", StringComparison.Ordinal));
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, active);
                await vm.RefreshAllAsync();
                await Language(vm, "zh-CN");
                Assert.Contains("覆盖包未登记", vm.WorkshopListNotice);
                Assert.Contains("重新启用", vm.WorkshopListNotice);
                await Language(vm, "en-US");
                EnglishOnly(vm.WorkshopListNotice);
                dialog.Respond = () => Task.FromResult(keep ? ConfirmResult.Secondary : ConfirmResult.Primary);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal("Review re-enabled mods", dialog.Last?.Title);
                Assert.Contains("separate review", dialog.Last!.Message);
                Assert.NotNull(dialog.Last.SecondaryButtonText);
                Assert.Equal(keep ? active : disabled, File.ReadAllText(path));
                Assert.True(vm.CanReviewWorkshopRepair, vm.ToastMessage);
                Assert.Contains("override", vm.WorkshopListNotice);
                Assert.DoesNotContain("turned back on", vm.WorkshopListNotice);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                Assert.Contains("override", vm.WorkshopListNotice);
                Assert.DoesNotContain("turned back on", vm.WorkshopListNotice);
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.ReviewWorkshopRepairCommand.ExecuteAsync(null);
                Assert.Equal("Review local override", dialog.Last?.Title);
                Assert.Null(dialog.Last!.SecondaryButtonText);
                var restored = new AddonListReader().Read(path);
                Assert.True(restored.Find(patch)!.Enabled);
                Assert.Equal(keep, restored.Find("workshop/8100001.vpk")!.Enabled);
                Assert.Equal(keep, restored.Find("workshop/8100002.vpk")!.Enabled);
                Assert.False(vm.HasWorkshopListNotice);
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Notice352_dismissing_a_vpk_warning_in_game_keeps_the_deferred_list_change()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var host = new ToastHost { DataContext = vm };
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                vm.IsGameRunning = true;
                env.Watcher.Publish(ListChange(env) with { HasVpkChanges = true });
                await AssertRefreshButtons(host, 0);
                Assert.Contains("VPK", vm.ExternalFileChangeBannerText);
                Assert.DoesNotContain("addonlist.txt", vm.ExternalFileChangeBannerText);
                vm.DismissExternalChangeBannerCommand.Execute(null);
                Assert.False(vm.HasExternalFileChanges);
                vm.IsGameRunning = false;
                await AssertRefreshButtons(host, 1);
                Assert.Contains("addonlist.txt", vm.ExternalFileChangeBannerText);
                Assert.DoesNotContain("VPK", vm.ExternalFileChangeBannerText);
                await vm.RefreshAllAsync();
                await AssertRefreshButtons(host, 0);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Notice352_live_changes_report_every_risk_even_while_entries_are_missing()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            var path = env.Installation.AddonListPath;
            try
            {
                var old = File.ReadAllText(path).Replace("\"1\"", "\"0\"", StringComparison.Ordinal);
                File.WriteAllText(path, old);
                var baseline = new AddonListReader().Read(path);
                File.WriteAllText(path, "\"AddonList\"\n{\n\"workshop\\8100001.vpk\" \"1\"\n}\n");
                var live = Assert.IsType<WorkshopListReview>(WorkshopListContinuity.SampleRunning(baseline));
                await Language(vm, "zh-CN");
                var zh = MainViewModel.DescribeListChanges(live, gameActive: true);
                Assert.Contains("还缺 1", zh);
                Assert.Contains("重新启用", zh);
                await Language(vm, "en-US");
                var en = MainViewModel.DescribeListChanges(live, gameActive: true);
                EnglishOnly(en);
                Assert.Contains("missing", en);
                Assert.Contains("turned back on", en);
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Notice352_only_one_list_prompt_and_no_refresh_until_exit()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            var host = new ToastHost { DataContext = vm };
            var path = env.Installation.AddonListPath;
            try
            {
                await Language(vm, "zh-CN");
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(path, EmptyList352);
                env.Watcher.Publish(ListChange(env));
                await AssertRefreshButtons(host, 1);
                vm.IsLaunchPending = true;
                await AssertRefreshButtons(host, 0);
                vm.IsGameRunning = true;
                await AssertRefreshButtons(host, 0);
                vm.IsGameRunning = false;
                Assert.False(vm.IsLaunchPending);
                Assert.NotEqual(Tone.Ok, vm.ToastTone);
                await vm.ReviewWorkshopListAfterExitAsync(CancellationToken.None);
                Assert.True(vm.HasWorkshopListNotice);
                Assert.False(vm.HasExternalFileChanges);
                await AssertRefreshButtons(host, 1);
                await vm.RefreshAllAsync();
                Assert.True(vm.CanReviewWorkshopRepair);
                vm.IsGameRunning = true;
                env.Watcher.Publish(ListChange(env));
                await AssertRefreshButtons(host, 0);
                Assert.Contains("等待", vm.WorkshopListNotice);
                Assert.Contains("可能自行恢复", vm.WorkshopListNotice);
                Assert.DoesNotContain("退出", vm.WorkshopListNotice);
                Assert.False(vm.CanReviewWorkshopRepair);
                Assert.False(vm.HasExternalFileChanges);
                await Language(vm, "en-US");
                EnglishOnly(vm.WorkshopListNotice);
                Assert.Contains("Wait", vm.WorkshopListNotice);
                Assert.Contains("may return", vm.WorkshopListNotice);
                Assert.DoesNotContain("exit", vm.WorkshopListNotice, StringComparison.OrdinalIgnoreCase);
                Assert.False(vm.CanReviewWorkshopRepair);
                vm.IsGameRunning = false;
                await AssertRefreshButtons(host, 1);
                Assert.False(vm.CanReviewWorkshopRepair);
                vm.DismissWorkshopListNoticeCommand.Execute(null);
                await AssertRefreshButtons(host, 0);
                env.Watcher.Publish(ListChange(env) with { Sequence = 2 });
                await AssertRefreshButtons(host, 1);
                Assert.Contains("addonlist.txt", vm.ExternalFileChangeBannerText);
                EnglishOnly(vm.ExternalFileChangeBannerText);
                Assert.Equal(EmptyList352, File.ReadAllText(path));
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("VPK", "VPK")]
    [InlineData("重扫", "rescan")]
    [InlineData("未视为卸载", "uninstall")]
    public void Notice352_distinct_risks_survive_mixed_batches_and_language_changes(string zh, string en)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            var host = new ToastHost { DataContext = vm };
            try
            {
                await Language(vm, "zh-CN");
                await vm.LoadAndIndexAsync(env.RootDir);
                File.WriteAllText(env.Installation.AddonListPath, EmptyList352);
                await vm.ReviewWorkshopListAfterExitAsync(CancellationToken.None);
                vm.IsGameRunning = true;
                env.Watcher.Publish(ListChange(env) with
                {
                    HasVpkChanges = en == "VPK",
                    HasOverflowRescan = en == "rescan",
                    HasSourceWarning = en == "uninstall"
                });
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(vm.HasExternalFileChanges);
                Assert.Equal(en == "uninstall" ? Tone.Danger : Tone.Pending, vm.ExternalFileChangeTone);
                Assert.Contains(zh, vm.ExternalFileChangeBannerText);
                Assert.DoesNotContain("addonlist.txt", vm.ExternalFileChangeBannerText);
                Assert.DoesNotContain("点击刷新", vm.ExternalFileChangeBannerText);
                await AssertRefreshButtons(host, 0);
                await Language(vm, "en-US");
                EnglishOnly(vm.ExternalFileChangeBannerText, vm.WorkshopListNotice);
                Assert.Contains(en, vm.ExternalFileChangeBannerText);
                vm.IsGameRunning = false;
                await AssertRefreshButtons(host, 1);
                vm.DismissWorkshopListNoticeCommand.Execute(null);
                await AssertRefreshButtons(host, 1);
                Assert.Contains(en, vm.ExternalFileChangeBannerText);
                Assert.DoesNotContain("addonlist.txt", vm.ExternalFileChangeBannerText);
                vm.DismissExternalChangeBannerCommand.Execute(null);
                await AssertRefreshButtons(host, 0);
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }
}
