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

                    // 预热 20 轮使 JIT/BAML 缓存进入稳态（R-04：避免 OS WorkingSet64/PrivateMemory 段提交阶跃造成假红）
                    themeService.Apply(ThemeService.CedaTheme, persist: false);
                    Assert.Equal(expectedCedaBase, ((SolidColorBrush)probeBorder.Background).Color);
                    themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                    Assert.Equal(expectedSafehouseBase, ((SolidColorBrush)probeBorder.Background).Color);

                    for (var w = 0; w < 20; w++)
                    {
                        themeService.Apply(ThemeService.CedaTheme, persist: false);
                        themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                    }

                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    ForceFullGarbageCollection();
                    Assert.False(firstReplacedDictRef.IsAlive, "Replaced token ResourceDictionary leaked and was not garbage collected.");

                    var managedBefore = GC.GetTotalMemory(true);
                    var heapBefore = GC.GetGCMemoryInfo().HeapSizeBytes;

                    // 稳态下再连续执行 50 次 Ceda <-> Safehouse 往返热切换（100 次资源字典热替换）
                    for (var i = 0; i < 50; i++)
                    {
                        themeService.Apply(ThemeService.CedaTheme, persist: false);
                        themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                    }

                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    Assert.Equal(expectedSafehouseBase, ((SolidColorBrush)probeBorder.Background).Color);

                    ForceFullGarbageCollection();
                    var managedAfter = GC.GetTotalMemory(true);
                    var heapAfter = GC.GetGCMemoryInfo().HeapSizeBytes;

                    var managedDeltaBytes = managedAfter - managedBefore;
                    var heapDeltaBytes = heapAfter - heapBefore;
                    Assert.True(
                        managedDeltaBytes < 4L * 1024 * 1024,
                        $"Managed live bytes grew by {managedDeltaBytes / (1024.0 * 1024.0):F2} MB across 50 steady-state theme roundtrips (limit < 4 MB).");
                    Assert.True(
                        heapDeltaBytes < 8L * 1024 * 1024,
                        $"GC HeapSizeBytes grew by {heapDeltaBytes / (1024.0 * 1024.0):F2} MB (managed live delta {managedDeltaBytes / (1024.0 * 1024.0):F2} MB) across 50 steady-state theme roundtrips (limit < 8 MB).");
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

    [Fact]
    public void R01_CustomBackground_shrink_only_never_upscales_small_or_tall_and_rejects_pixel_bombs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-r01-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var smallPng = Path.Combine(tempDir, "small_128x72.png");
            var tallPng = Path.Combine(tempDir, "tall_16x128.png");
            var extremeStripPng = Path.Combine(tempDir, "strip_16x1280.png");
            var fourKPng = Path.Combine(tempDir, "uhd_3840x2160.png");
            var bombPng = Path.Combine(tempDir, "bomb_6000x5000.png");

            WriteTestPng(smallPng, 128, 72);
            WriteTestPng(tallPng, 16, 128);
            WriteTestPng(extremeStripPng, 16, 1280);
            WriteSolidIndexedPng(fourKPng, 3840, 2160);
            WriteSolidIndexedPng(bombPng, 6000, 5000); // 30 MP > 24 MP 上限，但压缩体积仅几十 KB

            // 1) 小图绝不放大：128x72 清晰与柔化均保持原尺寸 128x72
            var smallSharp = CustomBackgroundService.TryLoadFrozenBitmap(smallPng, blurRadius: 0);
            Assert.NotNull(smallSharp);
            Assert.Equal(128, smallSharp!.PixelWidth);
            Assert.Equal(72, smallSharp.PixelHeight);

            var smallBlur = CustomBackgroundService.TryLoadFrozenBitmap(smallPng, blurRadius: 6);
            Assert.NotNull(smallBlur);
            Assert.Equal(128, smallBlur!.PixelWidth);
            Assert.Equal(72, smallBlur.PixelHeight);

            // 2) 细长图 16x128（8:1）绝不放大到 1920x15360（112.5 MiB），保持原生 16x128（8 KB）
            var tallSharp = CustomBackgroundService.TryLoadFrozenBitmap(tallPng, blurRadius: 0);
            Assert.NotNull(tallSharp);
            Assert.Equal(16, tallSharp!.PixelWidth);
            Assert.Equal(128, tallSharp.PixelHeight);

            // 3) 4K 3840x2160 按宽高双上限等比缩小：清晰 <= 2560x1600 -> 2560x1440，柔化 <= 960x600 -> 960x540
            var uhdSharp = CustomBackgroundService.TryLoadFrozenBitmap(fourKPng, blurRadius: 0);
            Assert.NotNull(uhdSharp);
            Assert.Equal(2560, uhdSharp!.PixelWidth);
            Assert.Equal(1440, uhdSharp.PixelHeight);

            var uhdBlur = CustomBackgroundService.TryLoadFrozenBitmap(fourKPng, blurRadius: 4);
            Assert.NotNull(uhdBlur);
            Assert.Equal(960, uhdBlur!.PixelWidth);
            Assert.Equal(540, uhdBlur.PixelHeight);

            // 4) 病态宽高比（80:1）与超像素炸弹（30 MP > 24 MP）在元数据阶段直接拦截
            var stripInspect = CustomBackgroundService.InspectAndValidateImageFile(extremeStripPng);
            Assert.False(stripInspect.Valid);
            Assert.Contains("宽高比", stripInspect.Error);
            Assert.Null(CustomBackgroundService.TryLoadFrozenBitmap(extremeStripPng, blurRadius: 0));

            var bombInspect = CustomBackgroundService.InspectAndValidateImageFile(bombPng);
            Assert.False(bombInspect.Valid);
            Assert.Contains("像素总数", bombInspect.Error);
            Assert.Null(CustomBackgroundService.TryLoadFrozenBitmap(bombPng, blurRadius: 0));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void R02_CustomBackground_async_blur_uses_cached_memory_base_and_vm_debounces_slider_writes()
    {
        StaTestRunner.Run(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-r02-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var samplePng = Path.Combine(tempDir, "bg.png");
            WriteTestPng(samplePng, 320, 180);

            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 16);
            try
            {
                var (ok, err) = vm.BackgroundService.SetBackgroundImageFromFile(samplePng, copyToManagedStore: true, persist: true);
                Assert.True(ok, err);

                // 删除托管磁盘文件以证明内存基图缓存后调整模糊半径完全不再读盘
                var managedCopy = vm.BackgroundService.ImagePath;
                File.Delete(managedCopy);
                Assert.False(File.Exists(managedCopy));

                var prefsPath = Path.Combine(scope.DataDirectory, UiPreferencesStore.FileName);
                var writeTimeBefore = File.GetLastWriteTimeUtc(prefsPath);

                // 连续高频拖动 15 次滑块：不立即落盘，异步模糊完成后正确产出冻结位图
                for (var i = 1; i <= 15; i++)
                {
                    vm.BackgroundOpacity = 0.20 + i * 0.05;
                    vm.BackgroundScrimOpacity = 0.05 + i * 0.04;
                    vm.BackgroundPanelOpacity = 0.65 + i * 0.02;
                }

                vm.BackgroundBlurRadius = 10;
                Assert.True(vm.BackgroundService.WaitForPendingBlurAsync().Wait(TimeSpan.FromSeconds(5)));
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

                // 立即刷新防抖落盘：最终参数写入磁盘
                vm.FlushPendingBackgroundPersist();
                var store = new UiPreferencesStore(prefsPath);
                var saved = store.Load();
                Assert.Equal(0.95, saved.BackgroundOpacity, precision: 2);
                Assert.Equal(0.65, saved.BackgroundScrimOpacity, precision: 2);
                Assert.Equal(0.95, saved.BackgroundPanelOpacity, precision: 2);
                Assert.Equal(10, saved.BackgroundBlurRadius);
                Assert.True(File.GetLastWriteTimeUtc(prefsPath) >= writeTimeBefore);
                Assert.NotNull(vm.CustomBackgroundImageSource);
                Assert.True(vm.CustomBackgroundImageSource!.IsFrozen);
            }
            finally
            {
                vm.BackgroundService.ClearBackground(persist: false);
                vm.ThemeService.Apply(ThemeService.SafehouseTheme, persist: false);
                vm.ShutdownOnExit();
                scope.Dispose();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        });
    }

    [Fact]
    public void R03_Glass_theme_panel_opacity_scales_monotonically_to_opaque_255_without_dead_zone()
    {
        StaTestRunner.Run(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-r03-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var prefsPath = Path.Combine(tempDir, UiPreferencesStore.FileName);
            var samplePng = Path.Combine(tempDir, "bg.png");
            WriteTestPng(samplePng, 128, 72);

            var store = new UiPreferencesStore(prefsPath);
            var themeService = new ThemeService(store);
            var bgService = new CustomBackgroundService(store, Path.Combine(tempDir, "backgrounds"));
            bgService.AttachThemeService(themeService);

            var cardProbe = new Border();
            cardProbe.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Raised");
            var probeWindow = new Window { Content = cardProbe };
            try
            {
                themeService.Apply("Glass", persist: false);
                Assert.Equal((byte)0xBF, ((SolidColorBrush)cardProbe.Background).Color.A);

                var (ok, err) = bgService.SetBackgroundImageFromFile(samplePng, copyToManagedStore: true, persist: true);
                Assert.True(ok, err);

                byte GetRaisedAlpha(double panelOpacity)
                {
                    bgService.UpdateDisplaySettings(panelOpacity: panelOpacity, persist: false);
                    return ((SolidColorBrush)cardProbe.Background).Color.A;
                }

                var a70 = GetRaisedAlpha(0.70);
                var a86 = GetRaisedAlpha(0.86);
                var a95 = GetRaisedAlpha(0.95);
                var a100 = GetRaisedAlpha(1.00);

                Assert.True(a70 < a86 && a86 < a95 && a95 < a100, $"Expected strictly increasing Glass alpha across 0.70/0.86/0.95/1.00, got {a70}/{a86}/{a95}/{a100}.");
                Assert.Equal((byte)255, a100);

                // 清除背景后恢复 Glass 原生通透 0xBF
                bgService.ClearBackground(persist: false);
                Assert.Equal((byte)0xBF, ((SolidColorBrush)cardProbe.Background).Color.A);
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
    public void R05_CustomBackground_save_failure_rolls_back_preserves_old_copy_and_exposes_broken_saved_state()
    {
        StaTestRunner.Run(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-r05-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var prefsPath = Path.Combine(tempDir, UiPreferencesStore.FileName);
            var managedDir = Path.Combine(tempDir, "backgrounds");
            var pngA = Path.Combine(tempDir, "a.png");
            var pngB = Path.Combine(tempDir, "b.png");
            WriteTestPng(pngA, 96, 64);
            WriteTestPng(pngB, 128, 72);

            var store = new UiPreferencesStore(prefsPath);
            var themeService = new ThemeService(store);
            var bgService = new CustomBackgroundService(store, managedDir);
            bgService.AttachThemeService(themeService);
            try
            {
                var setA = bgService.SetBackgroundImageFromFile(pngA, copyToManagedStore: true, persist: true);
                Assert.True(setA.Success, setA.Error);
                var managedA = bgService.ImagePath;
                Assert.True(File.Exists(managedA));

                // 用同名目录占住 ui_preferences.json 迫使原子写盘必然失败
                File.Delete(prefsPath);
                Directory.CreateDirectory(prefsPath);

                // 1) 替换图片写盘失败：必须返回失败、保留原背景与原托管文件，且清理新建孤儿文件
                var setB = bgService.SetBackgroundImageFromFile(pngB, copyToManagedStore: true, persist: true);
                Assert.False(setB.Success);
                Assert.False(string.IsNullOrWhiteSpace(setB.Error));
                Assert.Equal(managedA, bgService.ImagePath);
                Assert.True(File.Exists(managedA));
                Assert.Single(Directory.GetFiles(managedDir));

                // 2) 清除背景写盘失败：必须返回失败、保留当前背景与托管文件
                Assert.False(bgService.ClearBackground(persist: true));
                Assert.True(bgService.HasBackground);
                Assert.True(File.Exists(managedA));

                // 3) 恢复可写目录并删除托管图，冷启动加载后必须暴露失效状态且可一键清除
                Directory.Delete(prefsPath, recursive: true);
                Assert.True(bgService.PersistCurrent());
                File.Delete(managedA);

                var restarted = new CustomBackgroundService(store, managedDir);
                restarted.ApplySavedSettings();
                Assert.False(restarted.HasBackground);
                Assert.True(restarted.HasBrokenSavedBackground);
                Assert.False(string.IsNullOrWhiteSpace(restarted.BrokenSavedBackgroundError));

                Assert.True(restarted.ClearBackground(persist: true));
                Assert.False(restarted.HasBrokenSavedBackground);
                Assert.Equal(string.Empty, store.Load().BackgroundImagePath);
            }
            finally
            {
                if (Directory.Exists(prefsPath))
                {
                    try { Directory.Delete(prefsPath, recursive: true); } catch { }
                }

                bgService.ClearBackground(persist: false);
                bgService.DetachThemeService();
                themeService.Apply(ThemeService.SafehouseTheme, persist: false);
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        });
    }

    [Fact]
    public void R06_All16Themes_satisfy_strict_WCAG_AA_contrast_on_primary_secondary_tertiary_accent_brand_and_signals()
    {
        StaTestRunner.Run(() =>
        {
            foreach (var preset in ThemeService.AllPresets)
            {
                var dict = new ResourceDictionary
                {
                    Source = ThemeService.BuildTokenDictionaryUri(preset.Id),
                };

                Color GetColor(string key) => Assert.IsType<Color>(dict[key]);
                static Color Blend(Color fg, Color bg)
                {
                    var a = fg.A / 255.0;
                    return Color.FromRgb(
                        (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                        (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                        (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
                }

                static double Linear(byte channel)
                {
                    var s = channel / 255.0;
                    return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
                }

                static double Contrast(Color fg, Color bg)
                {
                    var eff = fg.A < 255 ? Blend(fg, bg) : fg;
                    var l1 = 0.2126 * Linear(eff.R) + 0.7152 * Linear(eff.G) + 0.0722 * Linear(eff.B);
                    var l2 = 0.2126 * Linear(bg.R) + 0.7152 * Linear(bg.G) + 0.0722 * Linear(bg.B);
                    if (l1 < l2) (l1, l2) = (l2, l1);
                    return (l1 + 0.05) / (l2 + 0.05);
                }

                var baseBg = GetColor("Color.Surface.Base");
                var raisedBg = Blend(GetColor("Color.Surface.Raised"), baseBg);

                Assert.True(Contrast(GetColor("Color.Text.Primary"), raisedBg) >= 7.0, $"{preset.Id} Text.Primary < 7.0");
                Assert.True(Contrast(GetColor("Color.Text.Secondary"), raisedBg) >= 4.5, $"{preset.Id} Text.Secondary < 4.5");
                Assert.True(Contrast(GetColor("Color.Text.Tertiary"), raisedBg) >= 4.5, $"{preset.Id} Text.Tertiary < 4.5");
                Assert.True(Contrast(GetColor("Color.Text.OnAccent"), Blend(GetColor("Color.Accent.Primary"), raisedBg)) >= 4.5, $"{preset.Id} Text.OnAccent < 4.5");
                Assert.True(Contrast(GetColor("Color.Text.OnBrand"), Blend(GetColor("Color.Brand"), raisedBg)) >= 4.5, $"{preset.Id} Text.OnBrand < 4.5");

                foreach (var sig in new[] { "Ok", "Pending", "Danger", "Patched" })
                {
                    var sigBg = Blend(GetColor($"Color.Signal.{sig}.Soft"), raisedBg);
                    var ratio = Contrast(GetColor($"Color.Signal.{sig}.Fg"), sigBg);
                    Assert.True(ratio >= 4.5, $"{preset.Id} Signal.{sig}.Fg contrast {ratio:F2} < 4.5");
                }
            }
        });
    }

    [Fact]
    public async Task R07_Portable_relative_path_survives_directory_move_tolerant_prefs_keeps_theme_and_bg_thread_theme_marshals()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"l4d2mods-r07-{Guid.NewGuid():N}");
        var portableA = Path.Combine(tempRoot, "portableA");
        var portableB = Path.Combine(tempRoot, "portableB");
        Directory.CreateDirectory(portableA);
        Directory.CreateDirectory(portableB);
        var sourcePng = Path.Combine(tempRoot, "user-wallpaper.png");
        WriteTestPng(sourcePng, 128, 72);

        try
        {
            // 1) 在 portableA 设置背景 -> 落盘为相对路径 backgrounds/wallpaper-...
            var storeA = new UiPreferencesStore(Path.Combine(portableA, UiPreferencesStore.FileName));
            var bgA = new CustomBackgroundService(storeA, Path.Combine(portableA, "backgrounds"));
            var res = bgA.SetBackgroundImageFromFile(sourcePng, copyToManagedStore: true, persist: true);
            Assert.True(res.Success, res.Error);

            var persistedA = storeA.Load().BackgroundImagePath;
            Assert.StartsWith("backgrounds/", persistedA, StringComparison.OrdinalIgnoreCase);

            // 模拟便携目录迁移到 portableB 并删除原 portableA
            File.Copy(Path.Combine(portableA, UiPreferencesStore.FileName), Path.Combine(portableB, UiPreferencesStore.FileName));
            Directory.CreateDirectory(Path.Combine(portableB, "backgrounds"));
            foreach (var f in Directory.GetFiles(Path.Combine(portableA, "backgrounds")))
            {
                File.Copy(f, Path.Combine(portableB, "backgrounds", Path.GetFileName(f)));
            }

            Directory.Delete(portableA, recursive: true);

            var storeB = new UiPreferencesStore(Path.Combine(portableB, UiPreferencesStore.FileName));
            var bgB = new CustomBackgroundService(storeB, Path.Combine(portableB, "backgrounds"));
            bgB.ApplySavedSettings();
            Assert.True(bgB.HasBackground);
            Assert.StartsWith(Path.Combine(portableB, "backgrounds"), bgB.ImagePath, StringComparison.OrdinalIgnoreCase);

            // 2) 旧版绝对路径迁移兜底 + 路径穿越拦截
            var fileName = Path.GetFileName(bgB.ImagePath);
            Assert.True(storeB.Save(storeB.Load() with { BackgroundImagePath = Path.Combine(portableA, "backgrounds", fileName) }));
            var bgLegacy = new CustomBackgroundService(storeB, Path.Combine(portableB, "backgrounds"));
            bgLegacy.ApplySavedSettings();
            Assert.True(bgLegacy.HasBackground);

            Assert.Null(bgLegacy.TryResolvePersistedPath("backgrounds/../../user-wallpaper.png"));

            // 3) Bonus #2: 单个超限浮点数（1e400）仅回退该字段默认值，保留同文件内的 Theme="Ceda"
            var tolerantPrefsPath = Path.Combine(tempRoot, "tolerant_prefs.json");
            File.WriteAllText(
                tolerantPrefsPath,
                """{"theme":"Ceda","previewMode":"Privacy","backgroundOpacity":1e400,"backgroundBlurRadius":"bad"}""");
            var tolerantLoaded = new UiPreferencesStore(tolerantPrefsPath).Load();
            Assert.Equal("Ceda", tolerantLoaded.Theme);
            Assert.Equal("Privacy", tolerantLoaded.PreviewMode);
            Assert.Equal(0.55, tolerantLoaded.BackgroundOpacity, precision: 2);
            Assert.Equal(0, tolerantLoaded.BackgroundBlurRadius);

            // 4) Bonus #1: 后台非 UI 线程调用 ThemeService.Apply 自动封送回 STA Dispatcher 刷新资源槽
            StaTestRunner.Run(() => { /* 确保 Application.Current 与 STA Dispatcher 已初始化 */ });
            var bgThemeStore = new UiPreferencesStore(Path.Combine(tempRoot, "bg-thread-prefs.json"));
            var crossThreadThemeService = new ThemeService(bgThemeStore);
            try
            {
                await Task.Run(
                    () => crossThreadThemeService.Apply("Notion", persist: false),
                    TestContext.Current.CancellationToken);

                StaTestRunner.Run(() =>
                {
                    var slotSource = Application.Current!.Resources.MergedDictionaries[ThemeService.TokenSlot].Source?.OriginalString;
                    Assert.EndsWith("Themes/Tokens.Notion.xaml", slotSource, StringComparison.OrdinalIgnoreCase);
                });
            }
            finally
            {
                StaTestRunner.Run(() => crossThreadThemeService.Apply(ThemeService.SafehouseTheme, persist: false));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void V33_All16Themes_have_distinct_structural_architecture_and_pass_chrome_WCAG_contrast()
    {
        StaTestRunner.Run(() =>
        {
            var radiiM = new HashSet<string>(StringComparer.Ordinal);
            var cardBorders = new HashSet<string>(StringComparer.Ordinal);
            var shadowOffsets = new HashSet<string>(StringComparer.Ordinal);
            var displayFonts = new HashSet<string>(StringComparer.Ordinal);
            var titleBarColors = new HashSet<Color>();

            static Color Blend(Color fg, Color bg)
            {
                var a = fg.A / 255.0;
                return Color.FromRgb(
                    (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                    (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                    (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
            }

            static double Linear(byte channel)
            {
                var s = channel / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }

            static double Contrast(Color fg, Color bg)
            {
                var eff = fg.A < 255 ? Blend(fg, bg) : fg;
                var l1 = 0.2126 * Linear(eff.R) + 0.7152 * Linear(eff.G) + 0.0722 * Linear(eff.B);
                var l2 = 0.2126 * Linear(bg.R) + 0.7152 * Linear(bg.G) + 0.0722 * Linear(bg.B);
                if (l1 < l2) (l1, l2) = (l2, l1);
                return (l1 + 0.05) / (l2 + 0.05);
            }

            foreach (var preset in ThemeService.AllPresets)
            {
                var dict = new ResourceDictionary
                {
                    Source = ThemeService.BuildTokenDictionaryUri(preset.Id),
                };

                var radiusM = Assert.IsType<CornerRadius>(dict["Theme.Radius.M"]);
                var borderCard = Assert.IsType<Thickness>(dict["Theme.Border.Card"]);
                var shadowOffset = Assert.IsType<Thickness>(dict["Theme.Card.ShadowOffset"]);
                var displayFont = Assert.IsType<FontFamily>(dict["Theme.Font.Display"]);
                var cardSheen = Assert.IsType<LinearGradientBrush>(dict["Brush.Chrome.CardSheen"]);
                var backdropPattern = Assert.IsType<DrawingBrush>(dict["Brush.Chrome.BackdropPattern"]);
                Assert.True(cardSheen.IsFrozen, $"{preset.Id} Brush.Chrome.CardSheen must be frozen.");
                Assert.True(backdropPattern.IsFrozen, $"{preset.Id} Brush.Chrome.BackdropPattern must be frozen.");

                radiiM.Add(radiusM.ToString());
                cardBorders.Add(borderCard.ToString());
                shadowOffsets.Add(shadowOffset.ToString());
                displayFonts.Add(displayFont.Source);

                Color GetColor(string key) => Assert.IsType<Color>(dict[key]);
                var baseBg = GetColor("Color.Surface.Base");
                var sunkenBg = Blend(GetColor("Color.Surface.Sunken"), baseBg);
                var raisedBg = Blend(GetColor("Color.Surface.Raised"), baseBg);
                var inputBg = Blend(GetColor("Color.Chrome.InputBg"), raisedBg);
                var titleBarBg = Blend(GetColor("Color.Chrome.TitleBar"), baseBg);
                var navActiveBg = Blend(GetColor("Color.Chrome.NavActiveBg"), sunkenBg);
                titleBarColors.Add(titleBarBg);

                Assert.True(Contrast(GetColor("Color.Text.Primary"), baseBg) >= 7.0, $"{preset.Id} Text.Primary on Base < 7.0");
                Assert.True(Contrast(GetColor("Color.Text.Primary"), sunkenBg) >= 7.0, $"{preset.Id} Text.Primary on Sunken < 7.0");
                Assert.True(Contrast(GetColor("Color.Text.Primary"), inputBg) >= 7.0, $"{preset.Id} Text.Primary on InputBg < 7.0");
                Assert.True(Contrast(GetColor("Color.Text.Secondary"), baseBg) >= 4.5, $"{preset.Id} Text.Secondary on Base < 4.5");
                Assert.True(Contrast(GetColor("Color.Text.Tertiary"), baseBg) >= 4.5, $"{preset.Id} Text.Tertiary on Base < 4.5");
                Assert.True(Contrast(GetColor("Color.Chrome.TitleBarFg"), titleBarBg) >= 7.0, $"{preset.Id} TitleBarFg < 7.0");
                Assert.True(Contrast(GetColor("Color.Chrome.TitleBarMuted"), titleBarBg) >= 4.5, $"{preset.Id} TitleBarMuted < 4.5");
                Assert.True(Contrast(GetColor("Color.Chrome.NavActiveFg"), navActiveBg) >= 4.5, $"{preset.Id} NavActiveFg < 4.5");
            }

            Assert.True(radiiM.Count >= 6, $"Expected >= 6 distinct card corner radii across 16 themes, got {radiiM.Count}");
            Assert.True(cardBorders.Count >= 4, $"Expected >= 4 distinct card border thicknesses, got {cardBorders.Count}");
            Assert.True(shadowOffsets.Count >= 5, $"Expected >= 5 distinct card shadow offsets, got {shadowOffsets.Count}");
            Assert.True(displayFonts.Count >= 6, $"Expected >= 6 distinct display font families, got {displayFonts.Count}");
            Assert.True(titleBarColors.Count >= 12, $"Expected >= 12 distinct titlebar colors, got {titleBarColors.Count}");
        });
    }

    [Fact]
    public void V33_AppAttributionGuard_integrity_passes_and_visual_watermark_tampering_is_detected()
    {
        StaTestRunner.Run(() =>
        {
            Assert.Equal("B站：Louizs", AppAttributionGuard.BrandShort);
            Assert.Contains("永久免费开源", AppAttributionGuard.WatermarkStamp, StringComparison.Ordinal);
            Assert.Contains("B站：Louizs", AppAttributionGuard.WatermarkStamp, StringComparison.Ordinal);
            Assert.Contains("B站：Louizs", AppAttributionGuard.AntiResaleNotice, StringComparison.Ordinal);
            Assert.True(AppAttributionGuard.VerifyRuntimeIntegrity(), "Intact assembly must pass runtime attribution integrity check.");

            var intactNav = new TextBlock { Text = AppAttributionGuard.WatermarkStamp, Visibility = Visibility.Visible, Opacity = 0.86 };
            var intactCanvas = new TextBlock { Text = AppAttributionGuard.WatermarkStamp, Visibility = Visibility.Visible, Opacity = 0.46 };
            Assert.True(AppAttributionGuard.VerifyVisualWatermarks(intactNav, intactCanvas));

            // 篡改文案、隐藏控件、拉低透明度或移除元素均必须触发防篡改警报
            var editedText = new TextBlock { Text = "某宝专供付费版", Visibility = Visibility.Visible, Opacity = 0.9 };
            Assert.False(AppAttributionGuard.VerifyVisualWatermarks(editedText, intactCanvas));

            var hidden = new TextBlock { Text = AppAttributionGuard.WatermarkStamp, Visibility = Visibility.Collapsed, Opacity = 0.9 };
            Assert.False(AppAttributionGuard.VerifyVisualWatermarks(intactNav, hidden));

            var fadedOut = new TextBlock { Text = AppAttributionGuard.WatermarkStamp, Visibility = Visibility.Visible, Opacity = 0.05 };
            Assert.False(AppAttributionGuard.VerifyVisualWatermarks(intactNav, fadedOut));

            Assert.False(AppAttributionGuard.VerifyVisualWatermarks(intactNav, null));
        });
    }

    private static void WriteSolidIndexedPng(string path, int width, int height)
    {
        // 生成 1bpp 索引色纯色 PNG（6000x5000 压缩后仅约 30 KB，用于高速构造超像素测试样本）
        var stride = (width + 7) / 8;
        var pixels = new byte[height * stride];
        var palette = new System.Windows.Media.Imaging.BitmapPalette(new[] { Colors.DarkSlateBlue, Colors.White });
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Indexed1, palette, pixels, stride);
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
