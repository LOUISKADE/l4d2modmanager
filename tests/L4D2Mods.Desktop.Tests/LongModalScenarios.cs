using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Desktop.Views.Modals;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Operations;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static void AssertInsideModal(FrameworkElement element, FrameworkElement viewport)
    {
        var pos = element.TranslatePoint(new Point(), viewport);
        Assert.True(element.IsVisible && element.ActualHeight > 0 && element.ActualWidth > 0 &&
            pos.X >= -1 && pos.Y >= -1 && pos.X + element.ActualWidth <= viewport.ActualWidth + 1 &&
            pos.Y + element.ActualHeight <= viewport.ActualHeight + 1,
            $"{element.GetType().Name} at {pos} size {element.ActualWidth}×{element.ActualHeight}, " +
            $"viewport {viewport.ActualWidth}×{viewport.ActualHeight}");
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Compact_override_long_review_keeps_cancel_visible_and_last_file_readable(string language)
    {
        WithCompactWindow(async (window, vm) =>
        {
            vm.SelectLanguageCommand.Execute(language);
            var names = Enumerable.Range(1, 8).Select(i => $"合作战役第 {i} 章 · Riverside Expedition").ToArray();
            var files = Enumerable.Range(1, 24)
                .Select(i => $"models/weapons/campaign/extended_survival_series/urban_tactical_rifle_pack/variant_{i}/viewmodel.mdl").ToArray();
            vm.PendingOverridePreview = new OverridePreview
            {
                Allowed = true, Tier = OverrideTier.ModelCaution, ConflictPath = files[0],
                WinnerStableKey = "demo", WinnerVpkPath = "demo.vpk", WinnerDisplayName = "Tactical AK-47",
                LoserDisplayNames = names, FilesToBundle = files,
                RiskBadgeText = "中等风险 · 3D 模型整套覆盖",
                FinalEffectHeadline = "保留全部模组，并优先显示「Tactical AK-47」的武器模型",
                CoveredDetail = $"以下模组的同名模型会被覆盖。{string.Join("、", names)}。",
                RiskWarning = "联机服务器可能进行模型一致性检查。请核对打包清单，必要时可清除补丁。",
            };
            vm.IsOverrideConfirmOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var modal = Visuals<OverrideConfirmDialog>(window).Single();
            var risk = language == "en-US" ? "Model · moderate risk" : "中风险 · 模型替换";
            Assert.Equal(risk, vm.LocalizedOverridePreview!.RiskBadgeText);
            Assert.Contains("Tactical AK-47", vm.LocalizedOverridePreview.FinalEffectHeadline);
            Assert.Contains(names[^1], vm.LocalizedOverridePreview.CoveredDetail);
            var expander = Visuals<Expander>(modal).Single();
            await CaptureCaseAsync(window, $"override-review-{language}");
            var cancel = Visuals<Button>(modal).Single(b => b.Command == vm.CancelOverridePatchCommand);
            var create = Visuals<Button>(modal).Single(b => b.Command == vm.ConfirmOverridePatchCommand);
            AssertInsideModal(cancel, modal);
            AssertInsideModal(create, modal);
            var scroll = Assert.Single(Visuals<ScrollViewer>(modal));
            expander.IsExpanded = true;
            await CaptureCaseAsync(window, $"override-expanded-{language}");
            Assert.True(scroll.ViewportHeight >= 155 && scroll.ScrollableHeight > 0);
            AssertInsideModal(Visuals<TextBlock>(modal).Single(t => t.Text == files[0]), scroll);
            AssertInsideModal(cancel, modal);
            AssertInsideModal(create, modal);
            scroll.ScrollToBottom();
            await CaptureCaseAsync(window, $"override-files-{language}");
            var last = Visuals<TextBlock>(modal).Single(t => t.Text == files[^1]);
            AssertInsideModal(last, scroll);
            Assert.True(last.ActualHeight > last.FontSize * 1.8);
            AssertInsideModal(cancel, modal);
            AssertInsideModal(create, modal);
            var previous = Assert.IsType<OverridePreview>(vm.PendingOverridePreview);
            ((IInvokeProvider)new ButtonAutomationPeer(cancel)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(vm.IsOverrideConfirmOpen);
            Assert.Null(vm.PendingOverridePreview);
            vm.PendingOverridePreview = previous with { WinnerDisplayName = "Field rifle" };
            vm.IsOverrideConfirmOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(expander.IsExpanded);
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Contains("Field rifle", vm.LocalizedOverridePreview!.FinalEffectHeadline);
            Assert.True(vm.CloseTopModal());
        });
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Compact_recovery_shows_identifiers_and_keeps_safe_actions_reachable(string language)
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, data) = MainViewModel.CreateDemoViewModel();
            using var scope = data;
            var window = NewHiddenWindow(vm);
            var previousLanguage = vm.CurrentLanguage;
            var previousFont = vm.FontScalePercent;
            try
            {
                window.Width = 780;
                window.Height = 520;
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                vm.SelectLanguageCommand.Execute(language);
                vm.FontScaleService.Apply(140, persist: false);

                // Simulate an interrupted write in the demo library so the real bulk action is visible.
                var path = data.Installation.AddonListPath;
                var edit = new AddonListEditor().Compute(new AddonListReader().Read(path),
                    new Dictionary<string, bool> { ["demo.vpk"] = true });
                var applied = new AddonListApplier(data.DataDirectory).Apply(data.Installation, edit,
                    requireGameStopped: false, TestContext.Current.CancellationToken);
                Assert.True(applied.Success, applied.Error);
                var journal = applied.JournalPath!;
                var entry = JsonNode.Parse(File.ReadAllText(journal))!.AsObject();
                entry["Stage"] = ApplyStage.ConfigWritten;
                File.WriteAllText(journal, entry.ToJsonString());
                var bytes = File.ReadAllBytes(path);
                await vm.InspectStartupRecoveryNowCommand.ExecuteAsync(null);
                Assert.True(vm.IsStartupRecoveryDialogOpen && vm.HasAutoRecoverableStartupItems);
                var manual = new RecoveryCandidateViewModel(StartupRecoveryCoordinator.DescribeCandidate(new RecoveryCandidate
                {
                    OperationId = "20261226-183241-library-0123456789abcdef0123456789abcdef",
                    Kind = RecoveryItemKind.LibraryPreparation, Status = RecoveryItemStatus.ExternalModified,
                    StartedUtc = new DateTimeOffset(2026, 12, 26, 10, 32, 41, TimeSpan.Zero),
                    JournalPath = "demo.prepare", Summary = language == "en-US" ? "A staging file changed. Review the file before continuing." : "准备文件已变化，请人工核对后再继续。",
                    Detail = language == "en-US"
                        ? "Preparation stopped. Another program may have changed this file. Review it in the folder and save any changes you need."
                        : "准备阶段中断，暂存文件可能包含其他程序写入的更改。请先在文件夹中核对并保留需要的文件。",
                    ReviewFile = "demo.vpk",
                }, language == "en-US"));
                vm.StartupRecoveryItems.Insert(0, manual);
                vm.StartupRecoverySummaryText = StartupRecoveryCoordinator.BuildSummaryHeadline(2, 1, 1, language == "en-US");
                Assert.Equal(language == "en-US" ? "Overwrite blocked" : "禁止自动覆盖", manual.ActionButtonText);
                await CaptureCaseAsync(window, $"recovery-review-{language}");
                var modal = Visuals<StartupRecoveryDialog>(window).Single();
                var scroll = Assert.Single(Visuals<ScrollViewer>(modal));
                var later = Visuals<Button>(modal).Single(b => b.Command == vm.DismissStartupRecoveryDialogCommand && b.Content is string);
                var bulk = Visuals<Button>(modal).Single(b => b.Command == vm.RecoverAllSafeStartupItemsCommand);
                AssertInsideModal(later, modal);
                AssertInsideModal(bulk, modal);
                AssertInsideModal(Visuals<TextBlock>(modal).Single(t => t.Text == manual.OperationId), scroll);
                AssertInsideModal(Visuals<TextBlock>(modal).Single(t => t.DataContext == manual && t.Text == manual.StartedText), scroll);
                Assert.True(scroll.ViewportHeight >= 150 && scroll.ScrollableWidth == 0, $"Recovery viewport {scroll.ViewportHeight}");
                var action = Visuals<Button>(modal).Single(b => b.CommandParameter == manual);
                Assert.False(action.IsEnabled);
                var locate = Visuals<Button>(modal).Single(b => b.Command == vm.OpenInExplorerCommand && b.IsVisible);
                locate.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertInsideModal(locate, scroll);
                scroll.ScrollToBottom();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var safe = Visuals<Button>(modal).Single(b => b.Command == vm.RecoverStartupCandidateCommand && b.IsEnabled);
                AssertInsideModal(safe, scroll);
                AssertInsideModal(later, modal);
                ((IInvokeProvider)new ButtonAutomationPeer(later)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(vm.IsStartupRecoveryDialogOpen);
                Assert.Equal(bytes, File.ReadAllBytes(path));
                vm.OpenStartupRecoveryDialogCommand.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(vm.IsStartupRecoveryDialogOpen);
                Assert.Equal(0, scroll.VerticalOffset);
                Assert.True(vm.CloseTopModal());
                Assert.Equal(bytes, File.ReadAllBytes(path));
            }
            finally
            {
                vm.FontScaleService.Apply(previousFont, persist: false);
                vm.SelectLanguageCommand.Execute(previousLanguage);
                window.Close();
            }
        });
    }
}
