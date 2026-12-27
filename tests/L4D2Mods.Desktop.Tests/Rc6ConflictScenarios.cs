using System.Windows.Threading;
using L4D2Mods.Desktop.ViewModels;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Rc6_R05_filtered_empty_unselected_and_clean_reports_have_distinct_states() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            vm.ActiveSection = "Conflicts";
            await vm.PreviewDraftConflictsCommand.ExecuteAsync(null);
            Assert.True(vm.HasOpenConflicts);
            Assert.Single(vm.FilteredConflictSubjects);
            vm.SelectedConflictSubject = null;
            Assert.Equal(Tone.Neutral, vm.ConflictEmptyStateTone);
            Assert.Contains("Select a conflict", vm.ConflictEmptyStateText);

            vm.ConflictSearchText = "nomatchzz";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(vm.HasOpenConflicts);
            Assert.Empty(vm.FilteredConflictSubjects);
            Assert.False(vm.HasSelectedConflictSubject);
            Assert.Contains("No matching", vm.ConflictEmptyStateText);
            Assert.Equal(Tone.Neutral, vm.ConflictEmptyStateTone);
            await Language(vm, "zh-CN");
            Assert.Contains("没有匹配", vm.ConflictEmptyStateText);
            Assert.DoesNotContain("未发现", vm.ConflictEmptyStateText);
            await Language(vm, "en-US");
            Assert.Contains("No matching", vm.ConflictEmptyStateText);
            vm.ConflictSearchText = "";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Single(vm.FilteredConflictSubjects);
            vm.ConflictSubjectFilter = "Resolved";
            Assert.False(vm.HasSelectedConflictSubject);
            Assert.Equal(Tone.Neutral, vm.ConflictEmptyStateTone);
            Assert.Contains("No targets", vm.ConflictEmptyStateText);

            vm.ConflictSubjectFilter = "Open";
            vm.FilteredMods[0].DraftEnabled = false;
            Assert.Equal(Tone.Pending, vm.ConflictEmptyStateTone);
            await vm.PreviewDraftConflictsCommand.ExecuteAsync(null);
            Assert.False(vm.HasOpenConflicts);
            Assert.Equal(Tone.Ok, vm.ConflictEmptyStateTone);
            Assert.Contains("No unresolved", vm.ConflictEmptyStateText);
        });
}
