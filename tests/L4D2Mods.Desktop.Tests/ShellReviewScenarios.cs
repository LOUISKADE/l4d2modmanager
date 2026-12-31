using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Desktop.Views.Home;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Fact]
    public void Shell356_compact_queue_keeps_room_for_one_row_plus_rounding()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var list = Visuals<ListBox>(window).Single(box => box.Name == "ModListBox");
            var dpi = new DpiService();
            foreach (var scale in new[] { 1.0, 1.25, 1.5 })
            {
                dpi.ApplyScale(scale, window.Resources);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.True(vm.HasToast && vm.HasPendingSync && list.IsVisible);
                Assert.True(list.ActualHeight >= row.ActualHeight + 8,
                    $"Scale {scale}, viewport {list.ActualHeight}, first row {row.ActualHeight}");
            }
        }, queue: true);
    }

    [Fact]
    public void Shell356_live_popup_inherits_filters_and_handles_clear_and_escape()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var popup = Visuals<Popup>(window).Single(p => p.PlacementTarget is FrameworkElement { Name: "FilterPopupToggle" });
            var toggle = Assert.IsType<ToggleButton>(popup.PlacementTarget);
            var content = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
            content.Opacity = 0; // Windows may reposition an off-screen popup onto a monitor.
            var trigger = (IToggleProvider)new ToggleButtonAutomationPeer(toggle);
            try
            {
                trigger.Toggle();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(popup.IsOpen && content.IsVisible);
                Assert.Same(vm, content.DataContext);
                Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(content));
                var host = Visuals<RadioButton>(content).Single(r => r.GroupName == "LibScopePopup"
                    && r.GetBindingExpression(RadioButton.IsCheckedProperty)?.ParentBinding.ConverterParameter as string == "host");
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(host)).Select();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("host", vm.LibraryScopeChoice);
                Assert.All(vm.FilteredMods, item => Assert.Equal("host", item.ScopeCode));
                var clear = Visuals<Button>(content).Single(b => b.Command == vm.ClearFiltersCommand);
                ((IInvokeProvider)new ButtonAutomationPeer(clear)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("Any", vm.LibraryScopeChoice);
                Assert.Equal(vm.TotalModCount, vm.FilteredModCount);

                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(host)!, Environment.TickCount, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                host.RaiseEvent(escape);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(escape.Handled);
                Assert.False(popup.IsOpen);
                Assert.False(toggle.IsChecked);
                trigger.Toggle();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(popup.IsOpen);
                Assert.False(popup.StaysOpen);
                trigger.Toggle();
                Assert.False(popup.IsOpen);
            }
            finally { popup.IsOpen = false; }
        });
    }

    [Fact]
    public void Shell356_palette_badges_and_titles_switch_in_place_without_resetting_the_query()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await Language(vm, "zh-CN");
            vm.OpenCommandPaletteCommand.Execute(null);
            vm.Palette.Query = "mods";
            await Language(vm, "en-US");
            Assert.True(vm.Palette.IsOpen);
            Assert.Equal("mods", vm.Palette.Query);
            var page = vm.Palette.FilteredEntries.Single(entry => entry.Id == "nav:mods");
            Assert.Equal("Page", page.KindLabel);
            EnglishOnly(page.Title, page.Subtitle);
            vm.Palette.Query = "";
            var action = vm.Palette.FilteredEntries.Single(entry => entry.Id == "act:refresh");
            Assert.Equal("Action", action.KindLabel);
            EnglishOnly(action.Title);
            await Language(vm, "zh-CN");
            Assert.Contains(vm.Palette.FilteredEntries, item => item.KindLabel == "操作");
            vm.Palette.Close();
        });
    }

    [Fact]
    public void Shell356_home_timeline_updates_after_midnight_and_language_switch()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Home");
            var home = Visuals<HomeView>(window).Single();
            vm.Activity.Record(ActivityKind.Profile, "Timeline");
            var item = vm.Activity.Items.First(entry => entry.Title == "Timeline");
            var local = item.TimestampUtc.ToLocalTime();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var stamp = Visuals<TextBlock>(home).Single(t => ReferenceEquals(t.DataContext, item) && t.Text == $"{local:HH:mm}");
            home.SetValue(HomeView.LocalDateProperty, local.Date.AddDays(1));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal($"Yesterday {local:HH:mm}", stamp.Text);
            await Language(vm, "zh-CN");
            Assert.Equal($"昨天 {local:HH:mm}", stamp.Text);
            home.SetValue(HomeView.LocalDateProperty, local.Date.AddDays(2));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), stamp.Text);
        });
    }

    [Fact]
    public void Shell356_drag_hint_stays_localized_and_separate_from_a_long_filename()
    {
        WithCompactWindow(async (window, vm) =>
        {
            var overlay = window.DropOverlayView;
            foreach (var size in new[] { null, "1.25 MB" })
            {
                var name = new string('x', 100) + ".l4d2pack";
                overlay.Show(name, size);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var details = overlay.FileDetailText;
                EnglishOnly(details.Text);
                Assert.Contains(name, details.Text);
                if (size is not null) Assert.Contains(size, details.Text);
                var hint = Assert.Single(Visuals<TextBlock>(overlay), t => t.Text == Loc.Get("Str.Action.NoWrite"));
                Assert.True(hint.IsVisible && hint.ActualHeight > 0);
                Assert.NotSame(hint, details);
                await Language(vm, "zh-CN");
                Assert.Contains("不自动", hint.Text);
                await Language(vm, "en-US");
                Assert.Contains("automatically", hint.Text);
                overlay.Hide();
            }
            Assert.Contains("review", Loc.Get("Str.Action.ImportHint"), StringComparison.OrdinalIgnoreCase);
        });
    }
}
