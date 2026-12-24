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
                    var managedBefore = GC.GetTotalMemory(true);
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
                    var managedAfter = GC.GetTotalMemory(true);

                    Assert.False(firstReplacedDictRef.IsAlive, "Replaced token ResourceDictionary leaked and was not garbage collected.");

                    long workingSetAfter;
                    using (var procAfter = Process.GetCurrentProcess())
                    {
                        workingSetAfter = procAfter.WorkingSet64;
                    }

                    var deltaBytes = workingSetAfter - workingSetBefore;
                    var managedDeltaBytes = managedAfter - managedBefore;
                    Assert.True(
                        deltaBytes < 15L * 1024 * 1024,
                        $"WorkingSet64 grew by {deltaBytes / (1024.0 * 1024.0):F2} MB (managed delta {managedDeltaBytes / (1024.0 * 1024.0):F2} MB, before={workingSetBefore / (1024.0 * 1024.0):F1} MB, after={workingSetAfter / (1024.0 * 1024.0):F1} MB) across 50 theme roundtrips (limit < 15 MB).");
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

    [Fact]
    public void All16VibeHubThemes_have_strict_token_parity_frozen_brushes_and_hot_swap_cleanly()
    {
        StaTestRunner.Run(() =>
        {
            Assert.Equal(16, ThemeService.AllPresets.Count);

            var baseline = new ResourceDictionary
            {
                Source = ThemeService.BuildTokenDictionaryUri(ThemeService.SafehouseTheme),
            };
            var baselineKeys = baseline.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);

            var tempPrefsPath = Path.Combine(Path.GetTempPath(), $"l4d2mods-all16-{Guid.NewGuid():N}.json");
            var store = new UiPreferencesStore(tempPrefsPath);
            var themeService = new ThemeService(store);
            var probeBorder = new Border();
            probeBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Base");
            var probeWindow = new Window { Content = probeBorder };

            try
            {
                var seenBaseColors = new HashSet<Color>();

                foreach (var preset in ThemeService.AllPresets)
                {
                    Assert.Equal(preset.Id, ThemeService.NormalizeThemeName(preset.Id.ToLowerInvariant()));

                    var dict = new ResourceDictionary
                    {
                        Source = ThemeService.BuildTokenDictionaryUri(preset.Id),
                    };
                    var keys = dict.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);
                    Assert.True(baselineKeys.SetEquals(keys), $"Theme '{preset.Id}' token key set diverged from Safehouse.");

                    foreach (var key in baselineKeys)
                    {
                        var val = dict[key];
                        Assert.NotNull(val);
                        Assert.Equal(baseline[key]!.GetType(), val!.GetType());
                        if (val is Freezable freezable)
                        {
                            Assert.True(freezable.IsFrozen, $"Theme '{preset.Id}' token '{key}' must be frozen.");
                        }

                        if (key.StartsWith("Brush.", StringComparison.Ordinal) && val is SolidColorBrush brush)
                        {
                            var colorKey = "Color." + key["Brush.".Length..];
                            Assert.True(dict.Contains(colorKey), $"Missing '{colorKey}' in theme '{preset.Id}'.");
                            Assert.Equal((Color)dict[colorKey]!, brush.Color);
                        }
                    }

                    // 热切换并验证窗口内 DynamicResource 与持久化均生效
                    themeService.Apply(preset.Id, persist: true);
                    Assert.Equal(preset.Id, themeService.CurrentTheme);
                    Assert.Equal(preset.Id, store.Load().Theme);

                    var expectedBase = (Color)dict["Color.Surface.Base"]!;
                    Assert.Equal(expectedBase, ((SolidColorBrush)probeBorder.Background).Color);
                    seenBaseColors.Add(expectedBase);
                }

                // 确认所有 16 套预设主题底色各具辨识度
                Assert.True(seenBaseColors.Count >= 14, $"Expected distinct base palettes across themes, got {seenBaseColors.Count}.");
            }
            finally
            {
                themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                probeWindow.Content = null;
                probeWindow.Close();
                if (File.Exists(tempPrefsPath))
                {
                    File.Delete(tempPrefsPath);
                }
            }
        });
    }

    [Fact]
    public void CustomBackgroundService_adapts_across_dark_and_light_themes_blurs_persists_and_clears_cleanly()
    {
        StaTestRunner.Run(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-bgtest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var prefsPath = Path.Combine(tempDir, UiPreferencesStore.FileName);
            var managedDir = Path.Combine(tempDir, "backgrounds");
            var sourcePng = Path.Combine(tempDir, "sample-wallpaper.png");
            var corruptPng = Path.Combine(tempDir, "corrupt.png");
            var badExt = Path.Combine(tempDir, "readme.txt");

            WriteTestPng(sourcePng, width: 128, height: 72);
            File.WriteAllText(corruptPng, "not-a-valid-png");
            File.WriteAllText(badExt, "plain text");

            var store = new UiPreferencesStore(prefsPath);
            var themeService = new ThemeService(store);
            var bgService = new CustomBackgroundService(store, managedDir);
            bgService.AttachThemeService(themeService);

            var appResources = Application.Current!.Resources;
            var cardProbe = new Border();
            cardProbe.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Raised");
            var probeWindow = new Window { Content = cardProbe };

            try
            {
                // 1) 非法扩展名与损坏图片被拒绝且保持无背景
                Assert.False(bgService.SetBackgroundImageFromFile(badExt).Success);
                Assert.False(bgService.SetBackgroundImageFromFile(corruptPng).Success);
                Assert.False(bgService.HasBackground);

                // 2) 设置合法背景图 -> 托管复制成功、图像冻结、槽位 5 生效半透明深色画刷
                themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                var setRes = bgService.SetBackgroundImageFromFile(sourcePng, copyToManagedStore: true, persist: true);
                Assert.True(setRes.Success, setRes.Error);
                Assert.True(bgService.HasBackground);
                Assert.NotNull(bgService.ImageSource);
                Assert.True(bgService.ImageSource!.IsFrozen);
                Assert.StartsWith(managedDir, bgService.ImagePath, StringComparison.OrdinalIgnoreCase);

                var darkTranslucent = Assert.IsType<SolidColorBrush>(cardProbe.Background).Color;
                Assert.Equal(0x17, darkTranslucent.R);
                Assert.True(darkTranslucent.A < 255 && darkTranslucent.A > 180, $"Expected translucent alpha, got {darkTranslucent.A}");

                // 3) 切换至浅色 Notion 主题 -> 背景保持激活，槽位 5 自动重算为浅色半透明白卡
                themeService.Apply("Notion", persist: true);
                Assert.True(bgService.HasBackground);
                var lightTranslucent = Assert.IsType<SolidColorBrush>(cardProbe.Background).Color;
                Assert.Equal(0xFF, lightTranslucent.R);
                Assert.Equal(0xFF, lightTranslucent.G);
                Assert.Equal(0xFF, lightTranslucent.B);
                Assert.True(lightTranslucent.A < 255 && lightTranslucent.A > 180);

                // 4) 切换至赛博朋克深色主题 -> 槽位 5 自动重算为夜城深紫蓝半透明卡
                themeService.Apply("Cyberpunk", persist: true);
                var cyberTranslucent = Assert.IsType<SolidColorBrush>(cardProbe.Background).Color;
                Assert.Equal(0x10, cyberTranslucent.R);
                Assert.Equal(0x13, cyberTranslucent.G);
                Assert.Equal(0x25, cyberTranslucent.B);
                Assert.True(cyberTranslucent.A < 255);

                // 5) 调整参数与纯 CPU 零 Effect 柔化模糊 -> 位图保持冻结、参数持久化
                bgService.UpdateDisplaySettings(
                    imageOpacity: 0.75,
                    scrimOpacity: 0.25,
                    panelOpacity: 0.72,
                    blurRadius: 8,
                    stretchKey: "Uniform",
                    persist: true);
                Assert.Equal(0.75, bgService.ImageOpacity, precision: 2);
                Assert.Equal(0.25, bgService.ScrimOpacity, precision: 2);
                Assert.Equal(0.72, bgService.PanelOpacity, precision: 2);
                Assert.Equal(8, bgService.BlurRadius);
                Assert.Equal(Stretch.Uniform, bgService.StretchMode);
                Assert.NotNull(bgService.ImageSource);
                Assert.True(bgService.ImageSource!.IsFrozen);

                // 6) 新实例冷启动重载偏好 -> 100% 恢复背景图与全部参数
                var reloaded = new CustomBackgroundService(store, managedDir);
                reloaded.AttachThemeService(themeService);
                try
                {
                    reloaded.ApplySavedSettings();
                    Assert.True(reloaded.HasBackground);
                    Assert.Equal(0.75, reloaded.ImageOpacity, precision: 2);
                    Assert.Equal(0.25, reloaded.ScrimOpacity, precision: 2);
                    Assert.Equal(0.72, reloaded.PanelOpacity, precision: 2);
                    Assert.Equal(8, reloaded.BlurRadius);
                    Assert.Equal("Uniform", reloaded.StretchKey);
                }
                finally
                {
                    reloaded.DetachThemeService();
                }

                // 7) 清除背景 -> 删除托管副本、清空槽位 5，恢复原主题不透明画刷
                var managedCopyPath = bgService.ImagePath;
                bgService.ClearBackground(persist: true);
                Assert.False(bgService.HasBackground);
                Assert.False(File.Exists(managedCopyPath));
                Assert.Empty(appResources.MergedDictionaries[CustomBackgroundService.BackgroundSurfaceSlot].Keys);
                Assert.Equal((byte)255, ((SolidColorBrush)cardProbe.Background).Color.A);
            }
            finally
            {
                bgService.ClearBackground(persist: false);
                bgService.DetachThemeService();
                themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                probeWindow.Content = null;
                probeWindow.Close();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        });
    }

    [Fact]
    public void MainWindow_renders_offscreen_cleanly_across_light_dark_VibeHub_themes_with_custom_wallpaper_and_blur()
    {
        StaTestRunner.Run(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-render-themes-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var sampleImage = Path.Combine(tempDir, "wallpaper.png");
            WriteTestPng(sampleImage, 192, 108);

            var snapshotDir = Environment.GetEnvironmentVariable("L4D2MODS_THEME_SNAPSHOT_DIR");

            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 40);
            var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
            {
                Width = 1280,
                Height = 800,
            };
            try
            {
                Assert.Equal(16, vm.ThemePresets.Count);
                var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);

                // 先在 Diagnostics 视图验证 16 套主题画廊 + 自定义背景卡片能完整 Measure/Arrange/Render
                vm.ActiveSection = "Diagnostics";
                var darkBaseLuma = RenderMeanLuma(root, 1280, 800, snapshotDir, "01-safehouse-diagnostics.png");

                // 切到浅色 Notion 风格主题 -> 整体亮度显著上升
                vm.SelectThemeCommand.Execute("Notion");
                Assert.Equal("Notion", vm.CurrentTheme);
                Assert.Single(vm.ThemePresets, p => p.IsSelected && p.Id == "Notion");
                var lightNotionLuma = RenderMeanLuma(root, 1280, 800, snapshotDir, "02-notion-diagnostics.png");
                Assert.True(lightNotionLuma > darkBaseLuma + 40.0, $"Expected light Notion theme to be much brighter than Safehouse dark ({lightNotionLuma:F1} vs {darkBaseLuma:F1}).");

                // 加载自定义背景图 + 柔化模糊 + 跨主题切换（浅色 Brutalism -> 深色 Cyberpunk / Glass），并在 Home 视图渲染验证
                var (ok, err) = vm.BackgroundService.SetBackgroundImageFromFile(sampleImage, persist: true);
                Assert.True(ok, err);
                vm.BackgroundBlurRadius = 6;
                vm.BackgroundOpacity = 0.70;
                vm.BackgroundScrimOpacity = 0.30;
                vm.BackgroundPanelOpacity = 0.80;
                Assert.True(vm.HasCustomBackground);

                foreach (var themeId in new[] { "Brutalism", "Cyberpunk", "Glass", "Wabisabi" })
                {
                    vm.SelectThemeCommand.Execute(themeId);
                    Assert.Equal(themeId, vm.CurrentTheme);
                    vm.ActiveSection = "Home";
                    var lumaHome = RenderMeanLuma(root, 1280, 800, snapshotDir, $"03-{themeId.ToLowerInvariant()}-home-wallpaper.png");
                    Assert.True(lumaHome > 0 && lumaHome < 255);

                    vm.ActiveSection = "Diagnostics";
                    var lumaDiag = RenderMeanLuma(root, 1280, 800, snapshotDir, $"04-{themeId.ToLowerInvariant()}-diag-wallpaper.png");
                    Assert.True(lumaDiag > 0 && lumaDiag < 255);
                }

                // 验证 Reset 与 Clear 命令能干净复原
                vm.ResetBackgroundSettingsCommand.Execute(null);
                Assert.Equal(0, vm.BackgroundBlurRadius);
                Assert.Equal("UniformToFill", vm.BackgroundStretchKey);

                vm.ClearBackgroundImageCommand.Execute(null);
                Assert.False(vm.HasCustomBackground);
            }
            finally
            {
                vm.BackgroundService.ClearBackground(persist: false);
                vm.ThemeService.Apply(ThemeService.SafehouseTheme, persist: false);
                window.Close();
                vm.ShutdownOnExit();
                scope.Dispose();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        });
    }

    private static double RenderMeanLuma(
        FrameworkElement root,
        int width,
        int height,
        string? snapshotDir = null,
        string? fileName = null)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);

        if (!string.IsNullOrWhiteSpace(snapshotDir) && !string.IsNullOrWhiteSpace(fileName))
        {
            Directory.CreateDirectory(snapshotDir);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(snapshotDir, fileName));
            encoder.Save(fs);
        }

        var stride = width * 4;
        var pixels = new byte[height * stride];
        rtb.CopyPixels(pixels, stride, 0);

        double sum = 0;
        var count = 0;
        // 按 4px 步长抽样均值亮度，兼顾精度与速度
        for (var y = 0; y < height; y += 4)
        {
            for (var x = 0; x < width; x += 4)
            {
                var idx = y * stride + x * 4;
                var b = pixels[idx];
                var g = pixels[idx + 1];
                var r = pixels[idx + 2];
                sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                count++;
            }
        }

        return count == 0 ? 0 : sum / count;
    }

    private static void WriteTestPng(string path, int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[height * stride];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = y * stride + x * 4;
                pixels[idx] = (byte)(x * 2 % 256);     // B
                pixels[idx + 1] = (byte)(y * 3 % 256); // G
                pixels[idx + 2] = 0xC8;                // R
                pixels[idx + 3] = 0xFF;                // A
            }
        }

        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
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
