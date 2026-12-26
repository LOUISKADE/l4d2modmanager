using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Desktop.Views.Modals;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// v3.0 Phase 3 核心行为与离屏渲染视觉快照验收测试（全程隔离临时目录，绝不触碰真实用户数据或游戏目录）：
/// 1) <see cref="ModalDialogService"/> + <see cref="ConfirmDialog"/> 默认焦点规则（破坏性=取消、非破坏性=确认、三选项）；
/// 2) <see cref="ActivityLogService"/> 原子持久化、50 条上限、备份恢复与静默损坏降级；
/// 3) <see cref="MainViewModel"/> 主题与预览图模式热切换往返；
/// 4) 真实 WPF 离屏 <see cref="RenderTargetBitmap"/> 1360×820 像素级渲染验收（设置 <c>L4D2MODS_SNAPSHOT_DIR</c> 时自动落盘 8 张 PNG）。
/// </summary>
public sealed class Phase3UiAndSnapshotTests
{
    [Fact]
    public void ModalDialogService_and_ConfirmDialog_enforce_default_focus_and_three_way_results()
    {
        StaTestRunner.Run(() =>
        {
            var confirmVm = new ConfirmDialogViewModel();
            var dialogService = new ModalDialogService(confirmVm, action => action());

            var holder = new ConfirmHost { Confirm = confirmVm };
            var dialog = new ConfirmDialog { DataContext = holder };
            var hostWindow = new Window
            {
                Width = 640,
                Height = 420,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false,
                Content = dialog,
            };

            hostWindow.Show();
            try
            {
                // 1) 破坏性操作：默认焦点必须落在取消按钮（Cancel）
                var destructiveTask = dialogService.ConfirmAsync(new ConfirmRequest
                {
                    Title = "删除方案确认",
                    Message = "确定永久删除测试方案吗？",
                    PrimaryButtonText = "确认删除",
                    CancelButtonText = "取消",
                    IsDestructive = true,
                    Tone = Tone.Danger,
                });

                Assert.True(confirmVm.IsOpen);
                Assert.Equal(ConfirmDefaultFocus.Cancel, confirmVm.DefaultFocus);
                PumpDispatcher();

                dialog.FocusDefaultButton(confirmVm.DefaultFocus);
                var cancelFocused = FocusManager.GetFocusedElement(dialog) as Button;
                Assert.NotNull(cancelFocused);
                Assert.Equal("CancelButton", cancelFocused!.Name);

                confirmVm.CancelCommand.Execute(null);
                Assert.True(destructiveTask.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(ConfirmResult.Cancel, destructiveTask.GetAwaiter().GetResult());
                Assert.False(confirmVm.IsOpen);

                // 2) 非破坏性操作：默认焦点必须落在确认按钮（Primary）
                var normalTask = dialogService.ConfirmAsync(new ConfirmRequest
                {
                    Title = "确认生成覆盖补丁",
                    Message = "将打包 3 个关联模型文件至补丁。",
                    PrimaryButtonText = "生成覆盖补丁",
                    CancelButtonText = "取消",
                    IsDestructive = false,
                    Tone = Tone.Pending,
                });

                Assert.True(confirmVm.IsOpen);
                Assert.Equal(ConfirmDefaultFocus.Primary, confirmVm.DefaultFocus);
                PumpDispatcher();

                dialog.FocusDefaultButton(confirmVm.DefaultFocus);
                var primaryFocused = FocusManager.GetFocusedElement(dialog) as Button;
                Assert.NotNull(primaryFocused);
                Assert.Equal("PrimaryButton", primaryFocused!.Name);

                confirmVm.ConfirmPrimaryCommand.Execute(null);
                Assert.True(normalTask.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(ConfirmResult.Primary, normalTask.GetAwaiter().GetResult());

                // 3) 三选项对话（如启动游戏前：应用并启动 / 直接启动 / 取消）
                var threeWayTask = dialogService.ConfirmAsync(new ConfirmRequest
                {
                    Title = "启动前存在未应用草稿",
                    Message = "是否先应用草稿再启动？",
                    PrimaryButtonText = "应用并启动",
                    SecondaryButtonText = "直接启动",
                    CancelButtonText = "取消",
                    IsDestructive = false,
                    Tone = Tone.Pending,
                });

                Assert.True(confirmVm.HasSecondaryButton);
                confirmVm.ConfirmSecondaryCommand.Execute(null);
                Assert.True(threeWayTask.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(ConfirmResult.Secondary, threeWayTask.GetAwaiter().GetResult());
            }
            finally
            {
                hostWindow.Content = null;
                hostWindow.Close();
            }
        });
    }

    [Fact]
    public void ActivityLogService_persists_atomically_enforces_50_entry_cap_and_recovers_from_corruption()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"l4d2mods-activity-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, ActivityLogService.FileName);

        try
        {
            using (var log = new ActivityLogService(filePath, dispatchToUi: action => action(), debounceDelay: TimeSpan.Zero))
            {
                for (var i = 1; i <= 62; i++)
                {
                    log.Record(
                        i % 2 == 0 ? ActivityKind.Apply : ActivityKind.Patch,
                        $"测试活动 #{i:D2}",
                        $"detail-{i:D2}");
                }

                log.FlushNow();

                Assert.Equal(ActivityLogService.MaxEntries, log.Items.Count);
                Assert.Equal("测试活动 #62", log.Items[0].Title);
                Assert.Equal("测试活动 #13", log.Items[^1].Title);
                Assert.True(File.Exists(filePath));
            }

            // 重新加载应严格保留最新 50 条顺序与明细
            using (var reloaded = new ActivityLogService(filePath, dispatchToUi: action => action(), debounceDelay: TimeSpan.Zero))
            {
                Assert.Equal(ActivityLogService.MaxEntries, reloaded.Items.Count);
                Assert.Equal("测试活动 #62", reloaded.Items[0].Title);
                Assert.Equal("detail-62", reloaded.Items[0].Detail);
                Assert.Equal("测试活动 #13", reloaded.Items[^1].Title);
            }

            // 破坏主文件但保留 .bak：自动从备份恢复且不抛异常
            File.WriteAllText(filePath, "{ corrupted json !!!");
            using (var recovered = new ActivityLogService(filePath, dispatchToUi: action => action(), debounceDelay: TimeSpan.Zero))
            {
                Assert.True(recovered.Items.Count > 0);
            }

            // 全部副本损坏：静默降级为空列表，绝不抛异常阻断启动
            File.WriteAllText(filePath, "not-json");
            if (File.Exists(filePath + ".bak"))
            {
                File.WriteAllText(filePath + ".bak", "not-json");
            }

            var backupsDir = Path.Combine(tempDir, "backups");
            if (Directory.Exists(backupsDir))
            {
                Directory.Delete(backupsDir, recursive: true);
            }

            using (var fallback = new ActivityLogService(filePath, dispatchToUi: action => action(), debounceDelay: TimeSpan.Zero))
            {
                Assert.Empty(fallback.Items);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void MainViewModel_SelectTheme_and_SelectPreviewMode_roundtrip_updates_resources_and_restores_defaults()
    {
        StaTestRunner.Run(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 24);
            try
            {
                var appResources = Application.Current!.Resources;

                vm.SelectThemeCommand.Execute(ThemeService.CedaTheme);
                Assert.Equal(ThemeService.CedaTheme, vm.CurrentTheme);
                var cedaBase = Assert.IsType<SolidColorBrush>(appResources["Brush.Surface.Base"]);
                Assert.Equal(Color.FromRgb(0x0D, 0x10, 0x14), cedaBase.Color);

                vm.SelectThemeCommand.Execute(ThemeService.SafehouseTheme);
                Assert.Equal(ThemeService.SafehouseTheme, vm.CurrentTheme);
                var safehouseBase = Assert.IsType<SolidColorBrush>(appResources["Brush.Surface.Base"]);
                Assert.Equal(Color.FromRgb(0x0F, 0x0F, 0x11), safehouseBase.Color);

                vm.SelectPreviewModeCommand.Execute("Privacy");
                Assert.Equal("Privacy", vm.CurrentPreviewMode);

                vm.SelectPreviewModeCommand.Execute("Color");
                Assert.Equal("Color", vm.CurrentPreviewMode);

                vm.SelectPreviewModeCommand.Execute("Soft");
                Assert.Equal("Soft", vm.CurrentPreviewMode);
            }
            finally
            {
                vm.SelectThemeCommand.Execute(ThemeService.SafehouseTheme);
                vm.SelectPreviewModeCommand.Execute("Soft");
                vm.ShutdownOnExit();
                scope.Dispose();
            }
        });
    }

    [Fact]
    public void OffscreenRenderTargetBitmap_renders_all_8_v3_views_and_exports_when_snapshot_dir_configured()
    {
        StaTestRunner.Run(() =>
        {
            var snapshotDir = Environment.GetEnvironmentVariable("L4D2MODS_SNAPSHOT_DIR");
            var (vm, scope) = MainViewModel.CreateDemoViewModel(modCount: 120);

            // 填充演示活动时间线与补丁回执，确保 8 张截图完整呈现每个核心功能区块
            vm.Activity.Record(ActivityKind.Import, "导入联机包：周五开黑战役.l4d2pack", "共 18 项，本地复用 15 项");
            vm.Activity.Record(ActivityKind.Patch, "混搭补丁：AK-47 步枪 · 音效 / 语音", "采用 硬核枪械拟真音效合集 AK-47 专项版");
            vm.Activity.Record(ActivityKind.Apply, "应用启停配置（4 项变更）", "已同步写入 addonlist.txt");

            vm.LatestPatchReceipt = new PatchReceiptViewModel
            {
                SubjectTitle = "AK-47 步枪",
                CategoryLabel = "音效 / 语音",
                WinnerDisplayName = "硬核枪械拟真音效合集 AK-47 专项版",
                BundledFileCount = 2,
                ActiveRuleCount = 1,
                RuleConflictPaths = new[] { "sound/weapons/ak47/gunfire/ak47_fire.wav" },
                UndoRuleCommand = vm.RemoveOverrideRuleCommand,
                ClearAllPatchesCommand = vm.ClearAllOverridePatchesCommand,
            };

            var window = new MainWindow(vm, enableAutoLoad: false, enableTrayIcon: false)
            {
                Width = 1360,
                Height = 820,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };

            window.Show();
            try
            {
                var rootContent = Assert.IsAssignableFrom<FrameworkElement>(window.Content);

                // 01: Safehouse Home
                vm.SelectThemeCommand.Execute(ThemeService.SafehouseTheme);
                vm.SelectPreviewModeCommand.Execute("Soft");
                vm.ActiveSection = "Home";
                var homeStats = CaptureSnapshot(rootContent, "01-safehouse-home.png", snapshotDir);

                // 02: Safehouse Library (48px compact rows + 340px drawer + PendingDock)
                vm.ActiveSection = "Mods";
                var libStats = CaptureSnapshot(rootContent, "02-safehouse-library.png", snapshotDir, waitForThumbnails: true);

                // 03: Safehouse Conflicts (3-way Mix Matrix + Recipe Strip + Patch Receipt)
                vm.ActiveSection = "Conflicts";
                var safehouseConflictsStats = CaptureSnapshot(rootContent, "03-safehouse-conflicts.png", snapshotDir, waitForThumbnails: true);

                // 04: Safehouse Share
                vm.ActiveSection = "Profiles";
                var shareStats = CaptureSnapshot(rootContent, "04-safehouse-share.png", snapshotDir);

                // 05: Safehouse Diagnostics (Theme/Privacy settings + Plugin Bay + Health)
                vm.ActiveSection = "Diagnostics";
                var diagStats = CaptureSnapshot(rootContent, "05-safehouse-diagnostics.png", snapshotDir);

                // 06: CEDA Conflicts (live theme hot-swap)
                vm.SelectThemeCommand.Execute(ThemeService.CedaTheme);
                vm.ActiveSection = "Conflicts";
                var cedaConflictsStats = CaptureSnapshot(rootContent, "06-ceda-conflicts.png", snapshotDir, waitForThumbnails: true);

                // 07: CEDA Library in Privacy 8px blurred mode
                vm.SelectPreviewModeCommand.Execute("Privacy");
                vm.ActiveSection = "Mods";
                var cedaPrivacyStats = CaptureSnapshot(rootContent, "07-ceda-library-privacy.png", snapshotDir, waitForThumbnails: true);

                var heroThumb = FindVisualDescendants<L4D2Mods.Desktop.Controls.Thumbnail>(rootContent)
                    .FirstOrDefault(t => t.ShowPrivacyHint);
                Assert.NotNull(heroThumb);
                Assert.Equal(L4D2Mods.Desktop.Behaviors.PreviewDisplayMode.Privacy, L4D2Mods.Desktop.Behaviors.PreviewMode.GetMode(heroThumb!));
                Assert.True(heroThumb!.HasImage, "Hero Thumbnail should have loaded bitmap in Privacy mode");
                var heroBitmap = Assert.IsAssignableFrom<BitmapSource>(heroThumb.InnerImage.Source);
                Assert.True(
                    Math.Max(heroBitmap.PixelWidth, heroBitmap.PixelHeight) <= L4D2Mods.Desktop.Behaviors.ThumbnailLoader.PrivacyDecodeWidth,
                    $"Privacy preview exceeds 8 px: {heroBitmap.PixelWidth} × {heroBitmap.PixelHeight}");
                var hint = Assert.IsType<string>(heroThumb.FindResource("Str.Thumbnail.PrivacyHint"));
                Assert.Contains("Alt", hint, StringComparison.Ordinal);
                Assert.Contains(Loc.IsEnglish ? "Privacy" : "隐私模式", hint, StringComparison.Ordinal);
                var hintBorder = FindVisualDescendants<Border>(heroThumb)
                    .LastOrDefault(b => FindVisualDescendants<TextBlock>(b).Any(tb => tb.Text == hint));
                Assert.NotNull(hintBorder);
                Assert.True(
                    hintBorder!.Visibility == Visibility.Visible,
                    $"Privacy hint border should be Visible: vis={hintBorder.Visibility}, isReveal={L4D2Mods.Desktop.Behaviors.PreviewMode.GetIsRevealActive(heroThumb)}, mode={L4D2Mods.Desktop.Behaviors.PreviewMode.GetMode(heroThumb)}, hasImage={heroThumb.HasImage}, showHint={heroThumb.ShowPrivacyHint}");
                var hintTopLeft = hintBorder.TransformToAncestor(heroThumb).Transform(new Point(0, 0));
                var hintBottomRight = hintBorder.TransformToAncestor(heroThumb).Transform(new Point(hintBorder.ActualWidth, hintBorder.ActualHeight));
                Assert.True(
                    hintBorder.ActualWidth > 80
                    && hintBorder.ActualHeight > 14
                    && hintTopLeft.X >= 0
                    && hintTopLeft.Y >= 0
                    && hintBottomRight.X <= heroThumb.ActualWidth + 1
                    && hintBottomRight.Y <= heroThumb.ActualHeight + 1,
                    $"Privacy hint must be inside hero bounds: hintPos=({hintTopLeft.X:F1},{hintTopLeft.Y:F1})->({hintBottomRight.X:F1},{hintBottomRight.Y:F1}), hintSize={hintBorder.ActualWidth:F1}x{hintBorder.ActualHeight:F1}, hero={heroThumb.ActualWidth:F1}x{heroThumb.ActualHeight:F1}");

                // 08: Safehouse Command Palette (Ctrl+K overlay)
                vm.SelectThemeCommand.Execute(ThemeService.SafehouseTheme);
                vm.SelectPreviewModeCommand.Execute("Soft");
                vm.ActiveSection = "Mods";
                vm.OpenCommandPaletteCommand.Execute(null);
                var paletteStats = CaptureSnapshot(rootContent, "08-safehouse-command-palette.png", snapshotDir);
                vm.CloseTopModal();

                // 全部 8 张截图必须是真实非空、具备色彩丰富度的 1360×820 渲染输出
                foreach (var stat in new[]
                         {
                             homeStats, libStats, safehouseConflictsStats, shareStats,
                             diagStats, cedaConflictsStats, cedaPrivacyStats, paletteStats,
                         })
                {
                    Assert.Equal(1360, stat.Width);
                    Assert.Equal(820, stat.Height);
                    Assert.True(stat.DistinctColorBuckets >= 12, $"{stat.FileName}: 像素颜色过少（{stat.DistinctColorBuckets}），疑似空白渲染");
                    Assert.True(stat.NonBlackPixelRatio > 0.05, $"{stat.FileName}: 非黑像素占比过低（{stat.NonBlackPixelRatio:P2}）");
                }

                // 验证 Safehouse 与 CEDA 热切确实改变了主视觉渲染像素
                Assert.NotEqual(safehouseConflictsStats.SampleHash, cedaConflictsStats.SampleHash);

                if (!string.IsNullOrWhiteSpace(snapshotDir))
                {
                    Assert.True(File.Exists(Path.Combine(snapshotDir, "01-safehouse-home.png")));
                    Assert.True(File.Exists(Path.Combine(snapshotDir, "08-safehouse-command-palette.png")));
                }
            }
            finally
            {
                window.Close();
                vm.SelectThemeCommand.Execute(ThemeService.SafehouseTheme);
                vm.SelectPreviewModeCommand.Execute("Soft");
                vm.ShutdownOnExit();
                scope.Dispose();
            }
        });
    }

    private sealed record SnapshotStats(string FileName, int Width, int Height, int DistinctColorBuckets, double NonBlackPixelRatio, long SampleHash);

    private static SnapshotStats CaptureSnapshot(FrameworkElement root, string fileName, string? outputDir, bool waitForThumbnails = false)
    {
        const int width = 1360;
        const int height = 820;

        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        PumpDispatcher();

        if (waitForThumbnails)
        {
            // Wait for actual visible demo posters, including the async privacy transition.
            var posters = FindVisualDescendants<L4D2Mods.Desktop.Controls.Thumbnail>(root)
                .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Source) && File.Exists(t.Source)).ToArray();
            Assert.NotEmpty(posters);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Tick(object? _, EventArgs e)
            {
                if (posters.All(p => p.HasImage) || clock.Elapsed >= TimeSpan.FromSeconds(5))
                    frame.Continue = false;
            }

            timer.Tick += Tick;
            try
            {
                timer.Start();
                if (posters.Any(p => !p.HasImage)) Dispatcher.PushFrame(frame);
            }
            finally { timer.Stop(); timer.Tick -= Tick; }
            Assert.All(posters, p => Assert.True(p.HasImage));
            PumpDispatcher();
            root.UpdateLayout();
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);

        var stride = width * 4;
        var pixels = new byte[stride * height];
        rtb.CopyPixels(pixels, stride, 0);

        var buckets = new HashSet<int>();
        long nonBlack = 0;
        long totalSampled = 0;
        long hash = 17;

        // 按 4px 步长抽样校验渲染覆盖度与差异哈希，兼顾快速与准确性
        for (var y = 0; y < height; y += 4)
        {
            var rowOffset = y * stride;
            for (var x = 0; x < width; x += 4)
            {
                var idx = rowOffset + x * 4;
                var b = pixels[idx];
                var g = pixels[idx + 1];
                var r = pixels[idx + 2];
                totalSampled++;
                if (r > 6 || g > 6 || b > 6)
                {
                    nonBlack++;
                }

                var bucket = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                buckets.Add(bucket);
                hash = unchecked((hash * 31) + (r << 16 | g << 8 | b));
            }
        }

        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
            var outPath = Path.Combine(outputDir, fileName);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(outPath);
            encoder.Save(fs);
        }

        return new SnapshotStats(fileName, rtb.PixelWidth, rtb.PixelHeight, buckets.Count, (double)nonBlack / Math.Max(1, totalSampled), hash);
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var nested in FindVisualDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private sealed class ConfirmHost
    {
        public required ConfirmDialogViewModel Confirm { get; init; }
        public bool IsConfirmOpen => Confirm.IsOpen;
    }
}
