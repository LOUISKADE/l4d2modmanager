using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// v3.0 Phase 1 W1 主题引擎、DPI 发丝线、偏好持久化与零泄漏自动化测试（STA 线程 + 隔离临时目录）。
/// </summary>
public sealed class ThemeAndDpiTests
{
    [Fact]
    public void TokenParityTest_safehouse_and_ceda_have_identical_keys_types_frozen_brushes_and_matching_colors()
    {
        StaTestRunner.Run(() =>
        {
            var safehouse = new ResourceDictionary
            {
                Source = ThemeService.BuildTokenDictionaryUri(ThemeService.SafehouseTheme),
            };
            var ceda = new ResourceDictionary
            {
                Source = ThemeService.BuildTokenDictionaryUri(ThemeService.CedaTheme),
            };

            var safehouseKeys = safehouse.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);
            var cedaKeys = ceda.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);

            Assert.True(safehouseKeys.Count >= 90, $"Expected >= 90 token keys, got {safehouseKeys.Count}");
            Assert.True(safehouseKeys.SetEquals(cedaKeys), "Safehouse and Ceda token key sets diverged.");

            foreach (var key in safehouseKeys)
            {
                var sVal = safehouse[key];
                var cVal = ceda[key];
                Assert.NotNull(sVal);
                Assert.NotNull(cVal);
                Assert.Equal(sVal!.GetType(), cVal!.GetType());

                if (sVal is Freezable sFreezable)
                {
                    Assert.True(sFreezable.IsFrozen, $"Safehouse token '{key}' must be frozen.");
                }

                if (cVal is Freezable cFreezable)
                {
                    Assert.True(cFreezable.IsFrozen, $"Ceda token '{key}' must be frozen.");
                }

                if (key.StartsWith("Brush.", StringComparison.Ordinal))
                {
                    if (sVal is SolidColorBrush sBrush)
                    {
                        var colorKey = "Color." + key["Brush.".Length..];
                        Assert.True(safehouse.Contains(colorKey), $"Missing matching '{colorKey}' in Safehouse.");
                        Assert.Equal((Color)safehouse[colorKey]!, sBrush.Color);
                    }

                    if (cVal is SolidColorBrush cBrush)
                    {
                        var colorKey = "Color." + key["Brush.".Length..];
                        Assert.True(ceda.Contains(colorKey), $"Missing matching '{colorKey}' in Ceda.");
                        Assert.Equal((Color)ceda[colorKey]!, cBrush.Color);
                    }
                }
            }

            // 验证两套主题在品牌色、底色与补丁信号色上存在实际差异
            Assert.NotEqual((Color)safehouse["Color.Brand"]!, (Color)ceda["Color.Brand"]!);
            Assert.NotEqual((Color)safehouse["Color.Surface.Base"]!, (Color)ceda["Color.Surface.Base"]!);
            Assert.NotEqual((Color)safehouse["Color.Signal.Patched"]!, (Color)ceda["Color.Signal.Patched"]!);
        });
    }

    [Fact]
    public void Icons_all_36_geometries_resolve_frozen_and_non_empty()
    {
        StaTestRunner.Run(() =>
        {
            var expectedIcons = new[]
            {
                // Navigation (5)
                "Icon.Nav.Loadouts", "Icon.Nav.Library", "Icon.Nav.Conflicts", "Icon.Nav.Share", "Icon.Nav.Diagnostics",
                // Core Actions (24)
                "Icon.Play", "Icon.Refresh", "Icon.Search", "Icon.Filter", "Icon.Close",
                "Icon.Check", "Icon.Chevron.Down", "Icon.Chevron.Right", "Icon.More", "Icon.Warning",
                "Icon.Info", "Icon.Plug", "Icon.Package", "Icon.Download", "Icon.Send",
                "Icon.Cloud", "Icon.Folder", "Icon.Trash", "Icon.Undo", "Icon.Lock",
                "Icon.Eye", "Icon.EyeOff", "Icon.Command", "Icon.Pin",
                // Conflict Categories & Utility (7)
                "Icon.Cat.Model", "Icon.Cat.Texture", "Icon.Cat.Sound", "Icon.Cat.Script",
                "Icon.Patched", "Icon.External", "Icon.Copy",
            };

            Assert.Equal(36, expectedIcons.Length);

            var resources = Application.Current!.Resources;
            foreach (var key in expectedIcons)
            {
                var raw = resources[key];
                var geometry = Assert.IsAssignableFrom<Geometry>(raw);
                Assert.True(geometry.IsFrozen, $"Icon '{key}' must be frozen.");
                Assert.False(geometry.IsEmpty(), $"Icon '{key}' geometry must not be empty.");
            }
        });
    }

    [Fact]
    public void ControlStyles_all_v3_styles_and_implicit_styles_resolve_and_apply_templates_cleanly()
    {
        StaTestRunner.Run(() =>
        {
            var resources = Application.Current!.Resources;
            var requiredStyleKeys = new[]
            {
                "Style.FocusVisual.Ring",
                "Style.Button", "Style.Button.Primary", "Style.Button.Launch", "Style.Button.Danger",
                "Style.Button.Ghost", "Style.Button.Icon", "Style.Button.WindowCaption", "Style.Button.WindowClose",
                "Style.TextBox", "Style.TextBox.Search", "Style.CheckBox.Box", "Style.CheckBox.Switch",
                "Style.Radio.Segment", "Style.Radio.Chip", "Style.Radio.Nav", "Style.Radio.MixCell",
                "Style.ListBoxItem.Row", "Style.ListBox.Flat",
                "Style.Border.Card", "Style.Border.Sunken",
                "Style.Border.Elevation1", "Style.Border.Elevation2", "Style.Border.Elevation3",
                "Style.Elevation1", "Style.Elevation2", "Style.Elevation3",
                "Style.Text.Base", "Style.Text.Display", "Style.Text.Title", "Style.Text.TitleS",
                "Style.Text.Body", "Style.Text.BodyS", "Style.Text.Muted", "Style.Text.Caption",
                "Style.Text.SectionLabel", "Style.Text.Mono",
                "Style.ProgressBar.BusyStrip",
            };

            foreach (var key in requiredStyleKeys)
            {
                Assert.IsType<Style>(resources[key]);
            }

            Assert.IsType<Style>(resources[typeof(ScrollBar)]);
            Assert.IsType<Style>(resources[typeof(ToolTip)]);
            Assert.IsType<Style>(resources[typeof(ContextMenu)]);
            Assert.IsType<Style>(resources[typeof(MenuItem)]);
            Assert.IsType<Style>(resources[typeof(Separator)]);
            Assert.IsType<Style>(resources[MenuItem.SeparatorStyleKey]);
            Assert.IsType<Style>(resources[typeof(ProgressBar)]);

            // 实例化代表性控件并完成离屏 Measure / Arrange，验证所有 ControlTemplate / Trigger / Storyboard 无运行时解析异常
            var host = new StackPanel();
            host.Children.Add(new Button { Content = "Secondary", Style = (Style)resources["Style.Button"]! });
            host.Children.Add(new Button { Content = "Primary", Style = (Style)resources["Style.Button.Primary"]! });
            host.Children.Add(new Button { Content = "Launch", Style = (Style)resources["Style.Button.Launch"]! });
            host.Children.Add(new Button { Content = "Danger", Style = (Style)resources["Style.Button.Danger"]! });
            host.Children.Add(new Button { Content = "Ghost", Style = (Style)resources["Style.Button.Ghost"]! });
            host.Children.Add(new Button { Content = "X", Style = (Style)resources["Style.Button.Icon"]! });
            host.Children.Add(new Button { Content = "X", Style = (Style)resources["Style.Button.WindowClose"]! });
            host.Children.Add(new TextBox { Text = "ak47", Style = (Style)resources["Style.TextBox.Search"]! });
            host.Children.Add(new CheckBox { Content = "Box", IsChecked = true, Style = (Style)resources["Style.CheckBox.Box"]! });
            host.Children.Add(new CheckBox { Content = "SwitchOn", IsChecked = true, Style = (Style)resources["Style.CheckBox.Switch"]! });
            host.Children.Add(new CheckBox { Content = "SwitchOff", IsChecked = false, Style = (Style)resources["Style.CheckBox.Switch"]! });
            host.Children.Add(new RadioButton { Content = "Seg", IsChecked = true, Style = (Style)resources["Style.Radio.Segment"]! });
            host.Children.Add(new RadioButton { Content = "Chip", IsChecked = true, Style = (Style)resources["Style.Radio.Chip"]! });
            host.Children.Add(new RadioButton { Content = "Nav", IsChecked = true, Style = (Style)resources["Style.Radio.Nav"]! });
            host.Children.Add(new RadioButton { Content = "Mix", IsChecked = true, Style = (Style)resources["Style.Radio.MixCell"]! });

            var list = new ListBox { Style = (Style)resources["Style.ListBox.Flat"]! };
            list.Items.Add(new ListBoxItem { Content = "Row 1", Style = (Style)resources["Style.ListBoxItem.Row"]! });
            host.Children.Add(list);

            host.Children.Add(new ContentControl { Content = "Elev1", Style = (Style)resources["Style.Elevation1"]! });
            host.Children.Add(new ContentControl { Content = "Elev2", Style = (Style)resources["Style.Elevation2"]! });
            host.Children.Add(new ContentControl { Content = "Elev3", Style = (Style)resources["Style.Elevation3"]! });
            host.Children.Add(new TextBlock { Text = "Title", Style = (Style)resources["Style.Text.Title"]! });
            host.Children.Add(new TextBlock { Text = "Mono", Style = (Style)resources["Style.Text.Mono"]! });
            host.Children.Add(new ScrollBar { Orientation = Orientation.Vertical, Height = 80 });
            host.Children.Add(new ScrollBar { Orientation = Orientation.Horizontal, Width = 80 });
            host.Children.Add(new ProgressBar { Value = 50, Maximum = 100 });
            host.Children.Add(new ProgressBar { IsIndeterminate = true, Style = (Style)resources["Style.ProgressBar.BusyStrip"]! });
            host.Children.Add(new Separator());

            var menuItemCopy = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
            var menuSeparator = new Separator();
            var menuItemCheck = new MenuItem { Header = "Checkable", IsCheckable = true, IsChecked = true };
            var menu = new ContextMenu();
            menu.Items.Add(menuItemCopy);
            menu.Items.Add(menuSeparator);
            menu.Items.Add(menuItemCheck);
            var toolTip = new ToolTip { Content = "Tooltip preview" };
            host.ContextMenu = menu;
            host.ToolTip = toolTip;

            Assert.True(toolTip.ApplyTemplate());
            Assert.True(menu.ApplyTemplate());
            Assert.True(menuItemCopy.ApplyTemplate());
            Assert.True(menuSeparator.ApplyTemplate());
            Assert.True(menuItemCheck.ApplyTemplate());

            host.Measure(new Size(640, 2000));
            host.Arrange(new Rect(0, 0, 640, 2000));
            host.UpdateLayout();

            Assert.True(host.DesiredSize.Height > 0);
        });
    }

    [Fact]
    public void ThemeService_50_roundtrip_swaps_have_zero_dictionary_leak_and_bounded_working_set()
    {
        StaTestRunner.Run(() =>
        {
            var appResources = Application.Current!.Resources;
            var tempPrefsPath = Path.Combine(Path.GetTempPath(), $"l4d2mods-theme-leak-{Guid.NewGuid():N}.json");
            var themeService = new ThemeService(new UiPreferencesStore(tempPrefsPath));

            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 120);
            try
            {
                var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
                {
                    Width = 1380,
                    Height = 820,
                };
                var rootContent = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                rootContent.Measure(new Size(1380, 820));
                rootContent.Arrange(new Rect(0, 0, 1380, 820));
                rootContent.UpdateLayout();

                // 用挂入真实 Window 树的 DynamicResource 元素验证热切换立即生效（游离控件不在 Application.Current.Windows 广播树中）
                var probeBorder = new Border();
                probeBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Base");
                var probeWindow = new Window { Content = probeBorder };
                try
                {
                    var expectedSafehouseBase = Color.FromRgb(0x0F, 0x0F, 0x11);
                    var expectedCedaBase = Color.FromRgb(0x0D, 0x10, 0x14);
                    Assert.Equal(expectedSafehouseBase, ((SolidColorBrush)probeBorder.Background).Color);

                    // 第 1 次切换并捕获被替换字典的 WeakReference（放进独立 NoInlining 帧防止栈槽残留强引用）
                    var firstReplacedDictRef = CaptureFirstReplacedTokenDictionary(themeService, appResources);

                    // 预热 1 轮 + 排空初始化 Dispatcher 队列后记录基线工作集
                    themeService.Apply(ThemeService.CedaTheme, persist: false);
                    Assert.Equal(expectedCedaBase, ((SolidColorBrush)probeBorder.Background).Color);
                    themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                    Assert.Equal(expectedSafehouseBase, ((SolidColorBrush)probeBorder.Background).Color);
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

                    ForceFullGarbageCollection();
                    long workingSetBefore;
                    using (var procBefore = Process.GetCurrentProcess())
                    {
                        workingSetBefore = procBefore.WorkingSet64;
                    }

                    // 连续 50 次 Ceda <-> Safehouse 往返热切换
                    for (var i = 0; i < 50; i++)
                    {
                        themeService.Apply(ThemeService.CedaTheme, persist: false);
                        themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                    }

                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    Assert.Equal(expectedSafehouseBase, ((SolidColorBrush)probeBorder.Background).Color);

                    ForceFullGarbageCollection();

                    Assert.False(firstReplacedDictRef.IsAlive, "Replaced token ResourceDictionary leaked and was not garbage collected.");

                    long workingSetAfter;
                    using (var procAfter = Process.GetCurrentProcess())
                    {
                        workingSetAfter = procAfter.WorkingSet64;
                    }

                    var deltaBytes = workingSetAfter - workingSetBefore;
                    Assert.True(
                        deltaBytes < 15L * 1024 * 1024,
                        $"WorkingSet64 grew by {deltaBytes / (1024.0 * 1024.0):F2} MB across 50 theme roundtrips (limit < 15 MB).");
                }
                finally
                {
                    probeWindow.Content = null;
                    probeWindow.Close();
                    window.Close();
                }
            }
            finally
            {
                themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                vm.ShutdownOnExit();
                scope.Dispose();
                if (File.Exists(tempPrefsPath))
                {
                    File.Delete(tempPrefsPath);
                }
            }
        });
    }

    [Fact]
    public void DpiService_computes_exact_physical_1px_hairline_at_100_125_150_percent()
    {
        StaTestRunner.Run(() =>
        {
            Assert.Equal(1.0, DpiService.ComputeHairlineDip(0.0), precision: 6);
            Assert.Equal(1.0, DpiService.ComputeHairlineDip(-1.5), precision: 6);
            Assert.Equal(1.0, DpiService.ComputeHairlineDip(double.NaN), precision: 6);
            Assert.Equal(1.0, DpiService.ComputeHairlineDip(double.PositiveInfinity), precision: 6);

            var resources = Application.Current!.Resources;
            var dpiService = new DpiService();
            var probeBorder = new Border();
            probeBorder.SetResourceReference(Border.BorderThicknessProperty, "Dpi.Hairline");
            var probeWindow = new Window { Content = probeBorder };

            try
            {
                foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                {
                    dpiService.ApplyScale(scale);

                    var expectedDip = 1.0 / scale;
                    var actualValue = Assert.IsType<double>(resources["Dpi.HairlineValue"]);
                    Assert.Equal(expectedDip, actualValue, precision: 9);
                    Assert.Equal(1.0, actualValue * scale, precision: 9);

                    var all = Assert.IsType<Thickness>(resources["Dpi.Hairline"]);
                    Assert.Equal(expectedDip, all.Left, precision: 9);
                    Assert.Equal(expectedDip, all.Top, precision: 9);
                    Assert.Equal(expectedDip, all.Right, precision: 9);
                    Assert.Equal(expectedDip, all.Bottom, precision: 9);
                    Assert.Equal(expectedDip, probeBorder.BorderThickness.Top, precision: 9);

                    var top = Assert.IsType<Thickness>(resources["Dpi.Hairline.Top"]);
                    Assert.Equal(new Thickness(0, expectedDip, 0, 0), top);

                    var bottom = Assert.IsType<Thickness>(resources["Dpi.Hairline.Bottom"]);
                    Assert.Equal(new Thickness(0, 0, 0, expectedDip), bottom);

                    var left = Assert.IsType<Thickness>(resources["Dpi.Hairline.Left"]);
                    Assert.Equal(new Thickness(expectedDip, 0, 0, 0), left);

                    var right = Assert.IsType<Thickness>(resources["Dpi.Hairline.Right"]);
                    Assert.Equal(new Thickness(0, 0, expectedDip, 0), right);

                    // 验证就地刷新保留 Dpi.xaml 槽位 Source，不破坏 App 槽位不变量
                    Assert.EndsWith(
                        "Themes/Dpi.xaml",
                        resources.MergedDictionaries[DpiService.DpiSlot].Source?.OriginalString,
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                probeWindow.Content = null;
                probeWindow.Close();
                dpiService.ApplyScale(1.0);
            }
        });
    }

    [Fact]
    public void UiPreferencesStore_persists_normalizes_recovers_backup_and_preserves_preview_mode()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-uiprefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prefsPath = Path.Combine(tempDir, UiPreferencesStore.FileName);
            var store = new UiPreferencesStore(prefsPath);

            // 缺失文件返回默认值
            var defaults = store.Load();
            Assert.Equal(new UiPreferences("Safehouse", "Soft"), defaults);

            // 正常落盘与读取
            Assert.True(store.Save(new UiPreferences("Ceda", "Privacy")));
            Assert.Equal(new UiPreferences("Ceda", "Privacy"), store.Load());

            // 大小写与非法值归一化
            Assert.True(store.Save(new UiPreferences("  ceda  ", "COLOR")));
            Assert.Equal(new UiPreferences("Ceda", "Color"), store.Load());

            Assert.True(store.Save(new UiPreferences("InvalidTheme", "InvalidMode")));
            Assert.Equal(new UiPreferences("Safehouse", "Soft"), store.Load());

            // 破坏主文件后自动回退到 .bak
            Assert.True(store.Save(new UiPreferences("Ceda", "Privacy")));
            Assert.True(store.Save(new UiPreferences("Ceda", "Privacy")));
            File.WriteAllText(prefsPath, "{ broken json");
            Assert.Equal(new UiPreferences("Ceda", "Privacy"), store.Load());

            // ThemeService 持久化主题时不覆盖已保存的 PreviewMode
            StaTestRunner.Run(() =>
            {
                var themeService = new ThemeService(store);
                try
                {
                    themeService.Apply(ThemeService.SafehouseTheme, persist: true);
                    Assert.Equal(new UiPreferences("Safehouse", "Privacy"), store.Load());
                }
                finally
                {
                    themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                }
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void App_ApplyReducedMotion_zeroes_motion_durations_when_animations_disabled()
    {
        StaTestRunner.Run(() =>
        {
            var container = new ResourceDictionary();
            container.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/L4D2Mods.Desktop;component/Themes/Metrics.xaml", UriKind.Absolute),
            });

            App.ApplyReducedMotion(container, animationsEnabled: true);
            Assert.Equal(new Duration(TimeSpan.FromMilliseconds(120)), (Duration)container["Motion.Fast"]!);
            Assert.Equal(new Duration(TimeSpan.FromMilliseconds(160)), (Duration)container["Motion.Base"]!);
            Assert.Equal(new Duration(TimeSpan.FromMilliseconds(220)), (Duration)container["Motion.Slow"]!);

            App.ApplyReducedMotion(container, animationsEnabled: false);
            Assert.Equal(new Duration(TimeSpan.Zero), (Duration)container["Motion.Fast"]!);
            Assert.Equal(new Duration(TimeSpan.Zero), (Duration)container["Motion.Base"]!);
            Assert.Equal(new Duration(TimeSpan.Zero), (Duration)container["Motion.Slow"]!);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureFirstReplacedTokenDictionary(
        ThemeService themeService,
        ResourceDictionary appResources)
    {
        themeService.Apply(ThemeService.CedaTheme, persist: false);
        var weakRef = new WeakReference(appResources.MergedDictionaries[ThemeService.TokenSlot]);
        themeService.Apply(ThemeService.SafehouseTheme, persist: false);
        return weakRef;
    }

    private static void ForceFullGarbageCollection()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
