using System.IO;
using System.Windows;
using L4D2Mods.Desktop.ViewModels;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// v3.0 Phase 0 WPF UI 冒烟与资源字典完整性测试（STA 线程 + 隔离临时目录）。
/// </summary>
public sealed class UiSmokeTests
{
    [Fact]
    public void App_loads_v3_resource_dictionaries_in_fixed_slot_order_and_ceda_tokens_resolve()
    {
        StaTestRunner.Run(() =>
        {
            var app = Application.Current;
            Assert.NotNull(app);

            var merged = app!.Resources.MergedDictionaries;
            Assert.Equal(7, merged.Count);

            Assert.EndsWith("Themes/Metrics.xaml", merged[0].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("Themes/Icons.xaml", merged[1].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("Themes/Tokens.Safehouse.xaml", merged[2].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("Themes/Dpi.xaml", merged[3].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("Themes/Controls/_All.xaml", merged[4].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            // Slot 5 为跨主题自定义背景半透明表面覆盖槽位（默认空字典，不覆盖默认主题画刷）
            Assert.Null(merged[5].Source);
            Assert.Empty(merged[5]);
            // Slot 6 为 v3.4 实时双语字符串词典槽位（默认简体中文，可零闪烁切换为 en-US）
            Assert.EndsWith("Themes/Strings.zh-CN.xaml", merged[6].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);

            // 验证 _All.xaml 已按 §4.1/§5 完整挂载全部 10 个控件空壳字典
            var controlDicts = merged[4].MergedDictionaries;
            Assert.Equal(10, controlDicts.Count);
            var expectedControls = new[]
            {
                "Buttons.xaml",
                "Inputs.xaml",
                "Segments.xaml",
                "Lists.xaml",
                "Surfaces.xaml",
                "Text.xaml",
                "ScrollBar.xaml",
                "Popups.xaml",
                "Badge.xaml",
                "ProgressBar.xaml",
            };
            for (var i = 0; i < expectedControls.Length; i++)
            {
                Assert.EndsWith(expectedControls[i], controlDicts[i].Source?.OriginalString, StringComparison.OrdinalIgnoreCase);
            }

            // 验证 CEDA 备用主题字典可通过带程序集名的 pack URI 独立解析
            var cedaDict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/L4D2Mods.Desktop;component/Themes/Tokens.Ceda.xaml", UriKind.Absolute),
            };
            Assert.NotNull(cedaDict);
        });
    }

    [Fact]
    public void MainWindow_loads_demo_data_and_measures_arranges_all_five_sections_without_exception()
    {
        StaTestRunner.Run(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 120);
            try
            {
                Assert.Equal(120, vm.FilteredMods.Count);
                Assert.True(vm.FilteredConflicts.Count >= 3);
                Assert.True(vm.ProfileCards.Count >= 2);
                Assert.True(vm.HasPendingChanges);

                // enableAutoLoad=false & enableTrayIcon=false 确保绝不触碰真实游戏探测与系统托盘
                var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
                {
                    Width = 1380,
                    Height = 820,
                };

                var rootContent = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                Assert.Same(vm, window.DataContext);

                var sections = new[] { "Home", "Mods", "Conflicts", "Profiles", "Diagnostics" };
                foreach (var section in sections)
                {
                    vm.ActiveSection = section;
                    Assert.Equal(section, vm.ActiveSection);

                    // 对窗口内容根直接执行离屏 Measure / Arrange / UpdateLayout（避免测试期弹出真实窗口同时完整触发可视树布局与绑定）
                    window.Measure(new Size(1380, 820));
                    window.Arrange(new Rect(0, 0, 1380, 820));
                    rootContent.Measure(new Size(1380, 820));
                    rootContent.Arrange(new Rect(0, 0, 1380, 820));
                    rootContent.UpdateLayout();

                    Assert.True(rootContent.DesiredSize.Width > 0, $"Section {section}: DesiredSize.Width == 0");
                    Assert.True(rootContent.DesiredSize.Height > 0, $"Section {section}: DesiredSize.Height == 0");
                    Assert.Equal(1380, rootContent.ActualWidth);
                    Assert.Equal(820, rootContent.ActualHeight);
                }

                vm.ShutdownOnExit();
            }
            finally
            {
                scope.Dispose();
            }
        });
    }

    [Fact]
    public void DemoData_generates_500_isolated_mods_with_real_png_previews_and_cleans_up()
    {
        var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 500);
        string rootPath = scope.RootDirectory;
        try
        {
            Assert.Equal(500, vm.FilteredMods.Count);
            Assert.Equal(12, scope.PreviewImagePaths.Count);
            foreach (var png in scope.PreviewImagePaths)
            {
                Assert.True(File.Exists(png));
                var header = File.ReadAllBytes(png);
                Assert.True(header.Length > 32);
                // PNG magic header: 89 50 4E 47
                Assert.Equal(0x89, header[0]);
                Assert.Equal(0x50, header[1]);
                Assert.Equal(0x4E, header[2]);
                Assert.Equal(0x47, header[3]);
            }

            Assert.True(vm.HasTrustedSnapshot);
            Assert.True(vm.BrokenModCount >= 1);
            Assert.True(vm.RemoteUpdateCount >= 1);
            Assert.True(vm.FilteredConflicts.Count >= 3);
            vm.ShutdownOnExit();
        }
        finally
        {
            scope.Dispose();
        }

        Assert.False(Directory.Exists(rootPath));
    }
}
