using System.IO;
using System.Text.Json;
using L4D2Mods.Core.Packing;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static async Task CaptureCaseAsync(Window window, string name)
    {
        var directory = Environment.GetEnvironmentVariable("L4D2_RC3_CASES_DIR");
        if (!string.IsNullOrEmpty(directory)) await Task.Delay(380);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var viewModel = (MainViewModel)window.DataContext;
        Assert.Equal((double)FontScaleService.ComputeMetrics(viewModel.FontScalePercent).Body,
            (double)Application.Current.Resources["FontSize.Body"]);
        if (string.IsNullOrEmpty(directory)) return;
        var root = (FrameworkElement)window.Content;
        Directory.CreateDirectory(directory);
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var sink = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(sink);
    }

    private static void WithCompactWindow(Func<MainWindow, MainViewModel, Task> inspect, bool queue = false)
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            using var data = scope;
            var window = NewHiddenWindow(vm);
            var previousFont = vm.FontScalePercent;
            var previousLanguage = vm.CurrentLanguage;
            try
            {
                if (queue)
                {
                    for (var i = 0; i < 18; i++)
                        vm.PendingSyncItems.Add(new PendingSyncItemViewModel
                        {
                            Title = $"Campaign chapter {i + 1} · 演示地图第 {i + 1} 章和多人协作配套资源包",
                            KindText = "Update", WorkshopId = (8800000 + i).ToString(), SizeBytes = 12222333,
                        });
                    vm.PendingSyncBannerText = "18 Workshop changes need review · 本地有 18 条待处理更新";
                    vm.ShowToast("A new library scan finished. Review the results before installing updates.", "info");
                }
                window.Width = 780;
                window.Height = 520;
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                vm.SelectLanguageCommand.Execute("en-US");
                vm.FontScaleService.Apply(140, persist: false);
                Assert.Equal(18d, (double)Application.Current.Resources["FontSize.Body"]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await inspect(window, vm);
            }
            finally
            {
                vm.FontScaleService.Apply(previousFont, persist: false);
                vm.SelectLanguageCommand.Execute(previousLanguage);
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Compact_library_keeps_real_rows_reachable_with_status_banners(bool queue)
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var list = Visuals<ListBox>(window).Single(b => b.Name == "ModListBox");
            await CaptureCaseAsync(window, queue ? "queue" : "library");
            Assert.True(list.IsVisible && list.ActualHeight > 86, $"List viewport {list.ActualHeight}");
            var first = Assert.IsAssignableFrom<FrameworkElement>(list.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.True(list.ActualHeight >= first.ActualHeight * (queue ? 1 : 2),
                $"List {list.ActualHeight}, first row {first.ActualHeight}");
            if (queue)
            {
                var toggle = Visuals<System.Windows.Controls.Primitives.ToggleButton>(window).Single(x => x.Name == "ReviewQueue");
                var scrollable = Visuals<ListBox>(window).Single(x => x.Name == "QueuedUpdates");
                toggle.IsChecked = true;
                await CaptureCaseAsync(window, "queue-open");
                Assert.True(scrollable.IsVisible && scrollable.ActualHeight >= 44);
                scrollable.ScrollIntoView(scrollable.Items[^1]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.NotNull(scrollable.ItemContainerGenerator.ContainerFromIndex(scrollable.Items.Count - 1));
                toggle.IsChecked = false;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(list.ActualHeight >= first.ActualHeight);
            }
        }, queue);
    }

    [Fact]
    public void Compact_drawer_uses_page_space_and_returns_to_selection()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var selected = vm.SelectedMod;
            Assert.NotNull(selected);
            Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.None));
            await CaptureCaseAsync(window, "inspector");
            var pane = Visuals<Border>(window).Single(b => b.Name == "InspectorPane");
            Assert.True(pane.IsVisible && pane.ActualHeight >= 295, $"Detail height {pane.ActualHeight}");
            Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.Shift));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(selected, vm.SelectedMod);
            Assert.True(Visuals<ListBox>(window).Single(b => b.Name == "ModListBox").IsVisible);
        });
    }

    [Fact]
    public void Compact_matrix_jump_reaches_the_actual_columns()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Conflicts");
            Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.None));
            await CaptureCaseAsync(window, "matrix");
            var matrix = Visuals<Grid>(window).Single(g => g.Name == "MatrixPane");
            Assert.True(vm.UseStackedMixChoices);
            var content = Visuals<ContentControl>(matrix).Single(x => x.Name == "StackedChoices" && x.IsVisible);
            var scroll = Visuals<ScrollViewer>(window).First(x => x.IsVisible && x.Name == "WorkspaceScroll");
            var pos = content.TranslatePoint(new Point(), scroll);
            Assert.True(pos.Y >= -2 && pos.Y < scroll.ViewportHeight - 150,
                $"Matrix y={pos.Y} viewport={scroll.ViewportHeight}");
            var choice = Visuals<RadioButton>(content).First(b => b.IsVisible && b.DataContext is MixCellViewModel { CanSelect: true });
            var button = choice.TranslatePoint(new Point(), scroll);
            Assert.True(button.Y >= 0 && button.Y + choice.ActualHeight <= scroll.ViewportHeight,
                $"First selectable provider y={button.Y} height={choice.ActualHeight}");
            Assert.InRange(button.X + choice.ActualWidth, 1, scroll.ViewportWidth + 1);
            Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.None));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(scroll.VerticalOffset <= 1);
        });
    }

    [Fact]
    public void Compact_destructive_prompt_keeps_cancel_and_primary_visible_for_long_messages()
    {
        WithCompactWindow(async (window, vm) =>
        {
            var task = vm.Confirm.ShowAsync(new ConfirmRequest
            {
                Title = "Review Workshop changes · 核对本地资源",
                Message = string.Concat(Enumerable.Repeat("Very long mod name · 城市战役地图与大型外观替换组件  ", 12)),
                DetailText = string.Join('\n', Enumerable.Range(1, 22).Select(n => $"Workshop entry {n} · 待处理条目")),
                CancelButtonText = "Cancel", SecondaryButtonText = "Keep local files",
                PrimaryButtonText = "Remove from Workshop", IsDestructive = true, Tone = Tone.Danger,
            }, TestContext.Current.CancellationToken);
            try
            {
                await CaptureCaseAsync(window, "confirmation");
                var root = (FrameworkElement)window.Content;
                foreach (var id in new[] { "CancelButton", "SecondaryButton", "DestructivePrimaryButton" })
                {
                    var b = Visuals<Button>(window).Single(x => x.IsVisible && x.Name == id);
                    var pos = b.TranslatePoint(new Point(), root);
                    Assert.True(pos.X >= 0 && pos.Y >= 0 && pos.X + b.ActualWidth <= root.ActualWidth &&
                        pos.Y + b.ActualHeight <= root.ActualHeight, $"{id} {pos}, size {b.ActualWidth} × {b.ActualHeight}");
                }
                var cancel = Visuals<Button>(window).Single(x => x.IsVisible && x.Name == "CancelButton");
                ((IInvokeProvider)new ButtonAutomationPeer(cancel)).Invoke();
                Assert.Equal(ConfirmResult.Cancel, await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }
            finally { if (vm.Confirm.IsOpen) vm.Confirm.CancelCommand.Execute(null); }
        });
    }

    [Fact]
    public void Home_metrics_open_the_counted_items_and_problem_actions_stay_in_the_draft()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            using var data = scope;
            var w = NewHiddenWindow(vm);
            try
            {
                w.Show();
                await SelectPage(w, "Home");
                await CaptureCaseAsync(w, "dashboard");
                var before = File.ReadAllBytes(scope.Installation.AddonListPath);
                var bad = vm.FilteredMods.First(m => m.ShowDangerProblemBanner);
                vm.SearchText = "no result";
                vm.OnlyModified = true;
                vm.ViewEnabledModsCommand.Execute(null);
                Assert.Equal(vm.EnabledModCount, vm.FilteredModCount);
                vm.ViewLobbyModsCommand.Execute(null);
                Assert.Equal(vm.LobbyAllModCount, vm.FilteredModCount);
                Assert.All(vm.FilteredMods, m => Assert.True(m.DraftEnabled && m.ScopeCode == "all"));
                await SelectPage(w, "Home");
                var review = Visuals<Button>(w).Single(b => b.Command == vm.ViewProblemModsCommand && b.IsVisible);
                ((IInvokeProvider)new ButtonAutomationPeer(review)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(bad, vm.SelectedMod);
                Assert.Equal(vm.BrokenModCount, vm.FilteredModCount);
                Assert.True(bad.DraftEnabled);
                await CaptureCaseAsync(w, "review-files");
                var stage = Visuals<Button>(w).Single(b => b.Command == vm.StageUnreadableModOffCommand && b.IsVisible);
                ((IInvokeProvider)new ButtonAutomationPeer(stage)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(bad.DraftEnabled);
                Assert.Equal(before, File.ReadAllBytes(scope.Installation.AddonListPath));
                vm.SearchText = "zz-no-such-asset";
                vm.OnlyConflicts = true;
                await CaptureCaseAsync(w, "empty-filter");
                var empty = Visuals<L4D2Mods.Desktop.Controls.EmptyState>(w).Single(x => x.Name == "EmptyLibrary");
                Assert.True(empty.IsVisible);
                Assert.False(vm.ShowLibraryInspector);
                Assert.False(vm.CanChangeVisibleMods);
                Assert.Same(vm.ClearFiltersCommand, empty.ActionCommand);
                vm.ClearFiltersCommand.Execute(null);
                Assert.Equal(vm.TotalModCount, vm.FilteredModCount);
            }
            finally { w.Close(); }
        });
    }

    [Fact]
    public void First_use_offer_changes_between_missing_folder_and_loaded_library()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                window.Show();
                await SelectPage(window, "Home");
                Assert.False(vm.HasInstallation);
                var locate = Visuals<StackPanel>(window).Single(p => p.Name == "LocateGamePane");
                Assert.True(locate.IsVisible);
                Assert.Contains(Visuals<Button>(locate), b => b.IsVisible && b.Command == vm.ChooseGameFolderCommand);
                await CaptureCaseAsync(window, "first-folder");
                await SelectPage(window, "Mods");
                Assert.Same(vm.ChooseGameFolderCommand, vm.LibraryEmptyAction);
                await SelectPage(window, "Home");
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                Assert.True(vm.ShowFirstLoadout);
                Assert.False(locate.IsVisible);
                Assert.Same(vm.QuickSnapshotCurrentProfileCommand, vm.FirstLoadoutAction);
                await CaptureCaseAsync(window, "first-loadout");
                vm.FirstLoadoutAction.Execute(null);
                Assert.Single(vm.Profiles);
                Assert.False(vm.ShowFirstLoadout);
            }
            finally { window.Close(); }
        });
    }

    private sealed class ReviewImportDecision : IDialogService
    {
        public bool Approve { get; set; }
        public int Prompts { get; private set; }
        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
        {
            Prompts++;
            Assert.Equal(ConfirmDefaultFocus.Cancel, request.EffectiveDefaultFocus);
            Assert.Contains("1", request.Message);
            Assert.Contains("2", request.Message);
            return Task.FromResult(Approve ? ConfirmResult.Primary : ConfirmResult.Cancel);
        }
    }

    [Fact]
    public void Search_scope_follows_the_active_page_and_hidden_pack_items_require_confirmation()
    {
        RunOnStaAndWait(async () =>
        {
            var choice = new ReviewImportDecision();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: choice);
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                window.Show();
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await SelectPage(window, "Conflicts");
                Assert.Equal("ConflictSearchInput", window.ResolveWorkspaceSearch().Name);
                Assert.Equal("Conflicts", vm.ActiveSection);
                await SelectPage(window, "Profiles");
                vm.ShareSubTab = "Export";
                Assert.Equal("ExportSearchBox", window.ResolveWorkspaceSearch().Name);
                vm.ShareSubTab = "Import";
                Assert.Equal("QuickImportInput", window.ResolveWorkspaceSearch().Name);
                var config = env.Installation.AddonListPath;
                var bytes = File.ReadAllBytes(config);
                var pack = Path.Combine(env.RootDir, "filtered.l4d2mods.json");
                var manifest = new ModPackManifest
                {
                    Name = "合作战役 · 两项联机示例", SchemaVersion = 2, PackId = "test-review-filter",
                    Items = [
                        MakeWorkshopItem("8100001", "已安装的外观替换", env.ModAVpkPath) with { Enabled = false },
                        MakeWorkshopItem("8100003", "缺少的战役地图", env.ModBVpkPath) with
                        {
                            Members = [new ModPackMember
                            {
                                Name = "8100003.vpk", Role = "vpk", Bytes = 31832784, Sha256 = new string('5', 64)
                            }]
                        }
                    ],
                };
                File.WriteAllText(pack, JsonSerializer.Serialize(manifest, ManifestJson));
                await vm.LoadPackForImportAsync(pack);
                vm.DismissToastCommand.Execute(null);
                Assert.Equal("ImportSearchBox", window.ResolveWorkspaceSearch().Name);
                Assert.Equal(2, vm.VisibleImportItems.Count);
                vm.OnlyImportIssues = true;
                Assert.Equal("8100003", Assert.Single(vm.VisibleImportItems).WorkshopId);
                vm.ImportSearch = "8100001";
                Assert.Empty(vm.VisibleImportItems);
                vm.ImportSearch = "战役";
                Assert.Single(vm.VisibleImportItems);
                Assert.Equal(2, vm.ImportItems.Count);
                await CaptureCaseAsync(window, "filtered-pack");
                await vm.CommitLoadedPackCommand.ExecuteAsync(null);
                Assert.Equal(1, choice.Prompts);
                Assert.Equal(bytes, File.ReadAllBytes(config));
                choice.Approve = true;
                await vm.CommitLoadedPackCommand.ExecuteAsync(null);
                Assert.Equal(2, choice.Prompts);
                Assert.Equal(1, vm.LastImportReceipt!.UnresolvedItems);
                Assert.True(vm.LastImportReceipt.RequiresAttention);
                Assert.NotEqual(bytes, File.ReadAllBytes(config));
                Assert.False(vm.HasImportFilter);
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(bytes, File.ReadAllBytes(config));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Inspector_returns_to_top_and_missing_covers_do_not_leave_empty_frames()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            vm.IsLibraryDrawerOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = Visuals<ScrollViewer>(window).Single(s => s.Name == "InspectorScroller");
            scroll.ScrollToBottom();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(scroll.VerticalOffset > 10);
            vm.SelectedMod = vm.FilteredMods.First(m => m.ShowDangerProblemBanner);
            await CaptureCaseAsync(window, "missing-cover");
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.False(Visuals<L4D2Mods.Desktop.Controls.Thumbnail>(window).Single(t => t.Name == "InspectorCover").IsVisible);
            Assert.True(window.LibraryViewHost.CloseInspector());
            Assert.False(vm.IsLibraryDrawerOpen);
        });
    }

    [Fact]
    public void Workbench_home_keeps_numbers_aligned_and_illustration_visible_on_laptops()
    {
        WithCompactWindow(async (window, vm) =>
        {
            window.Width = 1024;
            window.Height = 640;
            vm.FontScaleService.Apply(125, persist: false);
            await SelectPage(window, "Home");
            await CaptureCaseAsync(window, "laptop-home");
            Assert.Contains(Visuals<Viewbox>(window), view => view.IsVisible && view.Child is Canvas { Width: 512 });
            window.Width = 1360;
            window.Height = 820;
            vm.FontScaleService.Apply(100, persist: false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var metrics = Visuals<System.Windows.Controls.Primitives.UniformGrid>(window)
                .Single(grid => grid.IsVisible && grid.Columns == 4 && Visuals<Button>(grid)
                    .Any(b => b.Command == vm.ViewEnabledModsCommand));
            var offsets = Visuals<Button>(metrics).Select(b => Visuals<TextBlock>(b)
                .First(text => text.IsVisible).TranslatePoint(new Point(), metrics).Y).ToList();
            Assert.Equal(4, offsets.Count);
            Assert.InRange(offsets.Max() - offsets.Min(), 0, 1);
        });
    }

    [Fact]
    public void Workbench_library_keeps_switch_in_place_and_space_only_changes_focused_rows()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var list = Visuals<ListBox>(window).Single(b => b.Name == "ModListBox");
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var mod = Assert.IsType<ModItemViewModel>(row.DataContext);
            vm.SelectedMod = mod;
            var toggle = Visuals<CheckBox>(row).Single();
            var initial = mod.DraftEnabled;
            var x = toggle.TranslatePoint(new Point(), row).X;
            void Space(UIElement target) => target.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Space(row);
            Assert.NotEqual(initial, mod.DraftEnabled);
            window.UpdateLayout();
            Assert.Equal(x, toggle.TranslatePoint(new Point(), row).X);
            Space(toggle);
            Assert.NotEqual(initial, mod.DraftEnabled);
            Space(window);
            Assert.NotEqual(initial, mod.DraftEnabled);
            Space(row);
            Assert.Equal(initial, mod.DraftEnabled);
            vm.OnlyConflicts = true;
            vm.SourceFilter = "Workshop";
            Assert.Equal(2, vm.ExtraFilterCount);
            Assert.Contains("Workshop", vm.ExtraFilterSummary);
            await CaptureCaseAsync(window, "active-filters");
            vm.ClearFiltersCommand.Execute(null);
            Assert.False(vm.HasActiveExtraFilters);
            Assert.Equal(vm.TotalModCount, vm.FilteredModCount);
            var popup = Visuals<System.Windows.Controls.Primitives.Popup>(window)
                .Single(p => p.PlacementTarget is FrameworkElement { Name: "FilterPopupToggle" });
            var content = (FrameworkElement)popup.Child;
            content.DataContext = vm;
            // The popup is not shown on the user's desktop. Materialize its templates off screen.
            content.Measure(new Size(380, 420));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var choices = Visuals<RadioButton>(content).Where(b => b.GroupName == "LibScopePopup").ToArray();
            Assert.Equal(5, choices.Length);
            foreach (var key in new[] { "all", "host", "personal", "review", "Any" })
            {
                var radio = choices.Single(b => (string?)b.GetBindingExpression(RadioButton.IsCheckedProperty)?.ParentBinding.ConverterParameter == key);
                radio.SetCurrentValue(RadioButton.IsCheckedProperty, true);
                radio.GetBindingExpression(RadioButton.IsCheckedProperty)!.UpdateSource();
                Assert.Equal(key, vm.LibraryScopeChoice);
                if (key != "Any") Assert.All(vm.FilteredMods, item => Assert.Equal(key, item.ScopeCode));
                else Assert.Equal(vm.TotalModCount, vm.FilteredModCount);
            }
        });
    }

    [Fact]
    public void Deferred_pages_load_once_and_retain_query_and_focus_targets()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Home");
            Assert.Null(window.LibraryViewHostSlot.Child);
            Assert.Null(window.ConflictWorkspaceSlot.Child);
            Assert.Null(window.SettingsWorkspaceSlot.Child);
            Assert.Null(window.ShareWorkspaceSlot.Child);
            Assert.Null(window.ModalHostViewSlot.Child);

            await SelectPage(window, "Mods");
            var initial = window.LibraryViewHostSlot.Child;
            Assert.NotNull(initial);
            vm.SearchText = "AK-47";
            await SelectPage(window, "Home");
            await SelectPage(window, "Mods");
            Assert.Same(initial, window.LibraryViewHostSlot.Child);
            Assert.Equal("AK-47", window.LibraryViewHost.SearchBox.Text);
            Assert.Null(window.SettingsWorkspaceSlot.Child);
            vm.ToggleCommandPaletteCommand.Execute(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(window.ModalHostViewSlot.Child);
            Assert.True(vm.IsCommandPaletteOpen);
            vm.CloseTopModal();
            Assert.False(vm.IsAnyModalOpen);
        });
    }
}
