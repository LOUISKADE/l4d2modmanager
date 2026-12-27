using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rc6_R13_empty_header_tracks_both_resize_and_search_orders(bool searchFirst) =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            var font = vm.FontScalePercent;
            try
            {
                vm.FontScaleService.Apply(140, persist: false);
                window.Width = 1620;
                window.Height = 820;
                window.Show();
                await SelectPage(window, "Mods");
                var list = window.LibraryViewHost.ModListBox;
                var header = Visuals<TextBlock>(window).Single(t => t.Name == "ModSizeHeader");
                if (searchFirst) vm.SearchText = "nomatchzz";
                else window.Width = 780;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (searchFirst) window.Width = 780;
                else vm.SearchText = "nomatchzz";
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.Empty(vm.FilteredMods);
                Assert.False(list.IsVisible);
                Assert.True(header.IsVisible);
                var right = header.TranslatePoint(new Point(header.ActualWidth, 0), window).X;
                Assert.InRange(right, window.ActualWidth - 90, window.ActualWidth);
                vm.SearchText = "";
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(list.IsVisible);
                AssertListRowEdges(list, "empty-to-visible", checkSizes: true);
            }
            finally
            {
                vm.FontScaleService.Apply(font, persist: false);
                window.Close();
            }
        });
}
