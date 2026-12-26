using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Desktop.Behaviors;
using L4D2Mods.Desktop.Controls;
using L4D2Mods.Desktop.Converters;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using Xunit;
using WpfImage = System.Windows.Controls.Image;
using WpfListBox = System.Windows.Controls.ListBox;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// v3.0 Phase 1 · W2（controls-media）单元测试：
/// 覆盖 <see cref="ThumbnailCache"/>、<see cref="ThumbnailLoader"/>、<see cref="PreviewMode"/>、
/// <see cref="PreviewModeService"/>、<see cref="Badge"/>、<see cref="Icon"/>、<see cref="Thumbnail"/>、
/// <see cref="EmptyState"/> 与 <see cref="ScrollIntoViewBehavior"/>。
/// </summary>
public sealed class ControlsAndThumbnailTests
{
    private static readonly Tone[] AllTones =
    {
        Tone.Neutral,
        Tone.Pending,
        Tone.Patched,
        Tone.Ok,
        Tone.Danger,
    };

    private static readonly byte[] PngSignature =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
    };

    [Fact]
    public void ThumbnailCache_default_budget_is_48_megabytes()
    {
        Assert.Equal(48L * 1024 * 1024, ThumbnailCache.DefaultMaxBytes);
        Assert.Equal(48L * 1024 * 1024, ThumbnailCache.Shared.MaxBytes);
    }

    [Fact]
    public void ThumbnailCache_enforces_lru_eviction_and_exact_byte_budget()
    {
        var bmpA = CreateFrozenBitmap(100, 100); // 40,000 B
        var bmpB = CreateFrozenBitmap(100, 100); // 40,000 B
        var bmpC = CreateFrozenBitmap(100, 100); // 40,000 B
        var bmpOversized = CreateFrozenBitmap(200, 200); // 160,000 B > 80,000 B

        Assert.Equal(40_000L, ThumbnailCache.EstimateBytes(bmpA));
        Assert.Equal(0L, ThumbnailCache.EstimateBytes(null));

        var cache = new ThumbnailCache(maxBytes: 80_000L);
        cache.Set("kA", bmpA);
        cache.Set("kB", bmpB);
        Assert.Equal(2, cache.Count);
        Assert.Equal(80_000L, cache.CurrentBytes);

        // 访问 kA 使其成为 MRU，此时 kB 为最久未用项
        Assert.True(cache.TryGet("kA", out var hitA));
        Assert.Same(bmpA, hitA);

        // 写入 kC 触发预算淘汰：必须淘汰 kB 而不是 kA
        cache.Set("kC", bmpC);
        Assert.Equal(2, cache.Count);
        Assert.Equal(80_000L, cache.CurrentBytes);
        Assert.True(cache.TryGet("kA", out _));
        Assert.True(cache.TryGet("kC", out var hitC));
        Assert.Same(bmpC, hitC);
        Assert.False(cache.TryGet("kB", out _));

        // 单图超出总预算时不入缓存，不破坏预算上界
        cache.Set("kHuge", bmpOversized);
        Assert.False(cache.TryGet("kHuge", out _));
        Assert.True(cache.CurrentBytes <= cache.MaxBytes);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.CurrentBytes);
    }

    [Fact]
    public void ThumbnailCache_build_key_separates_mode_bucket_length_and_mtime()
    {
        const string path = @"C:\Temp\Demo\Preview.png";
        var kSoft128 = ThumbnailCache.BuildKey(PreviewDisplayMode.Soft, 128, path, 1024, 1000);
        var kColor128 = ThumbnailCache.BuildKey(PreviewDisplayMode.Color, 128, path, 1024, 1000);
        var kPrivacy8 = ThumbnailCache.BuildKey(PreviewDisplayMode.Privacy, 8, path, 1024, 1000);
        var kSoft256 = ThumbnailCache.BuildKey(PreviewDisplayMode.Soft, 256, path, 1024, 1000);
        var kLenChanged = ThumbnailCache.BuildKey(PreviewDisplayMode.Soft, 128, path, 2048, 1000);
        var kMtimeChanged = ThumbnailCache.BuildKey(PreviewDisplayMode.Soft, 128, path, 1024, 2000);

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            kSoft128,
            kColor128,
            kPrivacy8,
            kSoft256,
            kLenChanged,
            kMtimeChanged,
        };
        Assert.Equal(6, distinct.Count);

        // 同一路径大小写不同应命中同一键（Windows 大小写不敏感）
        var cache = new ThumbnailCache(maxBytes: 1024 * 1024);
        var bmp = CreateFrozenBitmap(32, 32);
        cache.Set(kSoft128, bmp);
        var differentCaseKey = ThumbnailCache.BuildKey(PreviewDisplayMode.Soft, 128, @"c:\temp\demo\preview.png", 1024, 1000);
        Assert.True(cache.TryGet(differentCaseKey, out var cached));
        Assert.Same(bmp, cached);
    }

    [Fact]
    public void ThumbnailCache_supports_negative_caching_without_consuming_pixel_bytes()
    {
        var cache = new ThumbnailCache(maxBytes: 1024 * 1024);
        const string key = "Soft|128|C:\\missing.png|12|99";

        cache.SetFailure(key);
        Assert.Equal(1, cache.Count);
        Assert.Equal(1, cache.NegativeCount);
        Assert.Equal(0L, cache.CurrentBytes);

        Assert.True(cache.TryGet(key, out var cached));
        Assert.Null(cached);

        // 覆盖为有效图像后负缓存计数归零、字节数准确记账
        var valid = CreateFrozenBitmap(50, 40); // 8,000 B
        cache.Set(key, valid);
        Assert.Equal(1, cache.Count);
        Assert.Equal(0, cache.NegativeCount);
        Assert.Equal(8_000L, cache.CurrentBytes);
        Assert.True(cache.TryGet(key, out var recovered));
        Assert.Same(valid, recovered);
    }

    [Fact]
    public void ThumbnailCache_is_thread_safe_under_concurrent_reads_writes_and_clears()
    {
        var bitmaps = Enumerable.Range(0, 12).Select(_ => CreateFrozenBitmap(64, 64)).ToArray(); // 16,384 B each
        var cache = new ThumbnailCache(maxBytes: 64 * 1024); // fits 4 bitmaps

        var exceptions = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var threads = new Thread[6];

        for (var t = 0; t < threads.Length; t++)
        {
            var threadIndex = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 200; i++)
                    {
                        var key = $"Soft|128|C:\\item_{(i + threadIndex) % 16}.png|100|1";
                        switch (i % 5)
                        {
                            case 0:
                            case 1:
                                cache.Set(key, bitmaps[(i + threadIndex) % bitmaps.Length]);
                                break;
                            case 2:
                                _ = cache.TryGet(key, out _);
                                break;
                            case 3:
                                cache.SetFailure(key + "_bad");
                                break;
                            case 4:
                                if (i % 40 == 0)
                                {
                                    cache.Clear();
                                }
                                else
                                {
                                    _ = cache.Remove(key);
                                }

                                break;
                        }

                        var bytes = cache.CurrentBytes;
                        Assert.InRange(bytes, 0L, cache.MaxBytes);
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            });
            threads[t].Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        Assert.Empty(exceptions);
        Assert.InRange(cache.CurrentBytes, 0L, cache.MaxBytes);
    }

    [Fact]
    public void ThumbnailLoader_normalizes_and_selects_dpi_buckets()
    {
        Assert.Equal(128, ThumbnailLoader.NormalizeBucketWidth(1));
        Assert.Equal(128, ThumbnailLoader.NormalizeBucketWidth(128));
        Assert.Equal(256, ThumbnailLoader.NormalizeBucketWidth(129));
        Assert.Equal(256, ThumbnailLoader.NormalizeBucketWidth(256));
        Assert.Equal(512, ThumbnailLoader.NormalizeBucketWidth(257));
        Assert.Equal(512, ThumbnailLoader.NormalizeBucketWidth(1024));

        Assert.Equal(128, ThumbnailLoader.SelectBucketWidth(40, 1.0));
        Assert.Equal(128, ThumbnailLoader.SelectBucketWidth(40, 1.5));
        Assert.Equal(256, ThumbnailLoader.SelectBucketWidth(200, 1.0));
        Assert.Equal(512, ThumbnailLoader.SelectBucketWidth(340, 1.5));
    }

    [Fact]
    public void ThumbnailLoader_decodes_privacy_8px_linear_and_alt_reveal_switches_to_full_bucket()
    {
        var tempDir = CreateTempDir();
        try
        {
            var pngPath = Path.Combine(tempDir, "poster_256x144.png");
            File.WriteAllBytes(pngPath, BuildSolidPngBytes(256, 144, 192, 68, 52));

            StaTestRunner.Run(() =>
            {
                var isolatedCache = new ThumbnailCache(maxBytes: 8L * 1024 * 1024);
                var previousCache = ThumbnailLoader.ActiveCache;
                ThumbnailLoader.ActiveCache = isolatedCache;
                try
                {
                    var host = new Grid();
                    var image = new WpfImage();
                    host.Children.Add(image);

                    PreviewMode.SetMode(host, PreviewDisplayMode.Privacy);
                    ThumbnailLoader.SetBucketWidth(image, 256);
                    ThumbnailLoader.SetSource(image, pngPath);

                    Assert.Equal(BitmapScalingMode.Linear, RenderOptions.GetBitmapScalingMode(image));
                    Assert.True(
                        PumpUntil(() => image.Source is BitmapSource, TimeSpan.FromSeconds(5)),
                        "隐私模式 8px 缩略图未在超时前完成异步加载。");

                    var mosaic = Assert.IsAssignableFrom<BitmapSource>(image.Source);
                    Assert.True(mosaic.IsFrozen);
                    Assert.Equal(ThumbnailLoader.PrivacyDecodeWidth, mosaic.PixelWidth);

                    // 按住 Alt 临时揭示：应切回高清 256px 桶并恢复高质量缩放
                    PreviewMode.SetIsRevealActive(host, true);
                    Assert.Equal(BitmapScalingMode.HighQuality, RenderOptions.GetBitmapScalingMode(image));
                    Assert.True(
                        PumpUntil(() => image.Source is BitmapSource b && b.PixelWidth == 256, TimeSpan.FromSeconds(5)),
                        "Alt 临时揭示未切回 256px 高清缩略图。");

                    var revealed = Assert.IsAssignableFrom<BitmapSource>(image.Source);
                    Assert.True(revealed.IsFrozen);
                    Assert.Equal(256, revealed.PixelWidth);

                    // 松开 Alt：命中已缓存的 8px 隐私图应同步切回，无需等待
                    PreviewMode.SetIsRevealActive(host, false);
                    Assert.Equal(BitmapScalingMode.Linear, RenderOptions.GetBitmapScalingMode(image));
                    var backToMosaic = Assert.IsAssignableFrom<BitmapSource>(image.Source);
                    Assert.Equal(ThumbnailLoader.PrivacyDecodeWidth, backToMosaic.PixelWidth);
                }
                finally
                {
                    ThumbnailLoader.ActiveCache = previousCache;
                }
            });
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public void ThumbnailLoader_handles_recycling_source_switch_and_negative_caches_corrupt_file()
    {
        var tempDir = CreateTempDir();
        try
        {
            var widePng = Path.Combine(tempDir, "wide_256x144.png");
            var squarePng = Path.Combine(tempDir, "square_128x128.png");
            var corruptFile = Path.Combine(tempDir, "corrupt.png");

            File.WriteAllBytes(widePng, BuildSolidPngBytes(256, 144, 60, 140, 90));
            File.WriteAllBytes(squarePng, BuildSolidPngBytes(128, 128, 70, 120, 180));
            File.WriteAllBytes(corruptFile, Encoding.UTF8.GetBytes("not-a-valid-png-file"));

            StaTestRunner.Run(() =>
            {
                var isolatedCache = new ThumbnailCache(maxBytes: 8L * 1024 * 1024);
                var previousCache = ThumbnailLoader.ActiveCache;
                ThumbnailLoader.ActiveCache = isolatedCache;
                try
                {
                    var image = new WpfImage();
                    ThumbnailLoader.SetBucketWidth(image, 128);

                    // 模拟 Recycling 容器在首个异步解码未完成时快速切换 Source
                    ThumbnailLoader.SetSource(image, widePng);
                    ThumbnailLoader.SetSource(image, squarePng);

                    Assert.True(
                        PumpUntil(() => image.Source is BitmapSource b && b.PixelHeight == 128, TimeSpan.FromSeconds(5)),
                        "快速切换 Source 后未能正确收敛到最终目标图。");

                    var finalBmp = Assert.IsAssignableFrom<BitmapSource>(image.Source);
                    Assert.Equal(128, finalBmp.PixelWidth);
                    Assert.Equal(128, finalBmp.PixelHeight);

                    // 清空 Source 立即归零
                    ThumbnailLoader.SetSource(image, null);
                    Assert.Null(image.Source);

                    // 坏图文件应写入负缓存并保持 Image.Source == null
                    var corruptInfo = new FileInfo(corruptFile);
                    var corruptKey = ThumbnailCache.BuildKey(
                        PreviewDisplayMode.Soft,
                        128,
                        corruptFile,
                        corruptInfo.Length,
                        corruptInfo.LastWriteTimeUtc.Ticks);
                    ThumbnailLoader.SetSource(image, corruptFile);
                    Assert.True(
                        PumpUntil(() => isolatedCache.TryGet(corruptKey, out var neg) && neg is null, TimeSpan.FromSeconds(5)),
                        $"损坏图片未能写入负缓存。Neg={isolatedCache.NegativeCount}, Count={isolatedCache.Count}, Bytes={isolatedCache.CurrentBytes}, ImgSrc={image.Source?.GetType().Name ?? "null"}");
                    Assert.True(isolatedCache.NegativeCount >= 1);
                    Assert.Null(image.Source);
                }
                finally
                {
                    ThumbnailLoader.ActiveCache = previousCache;
                }
            });
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public void PreviewModeService_persists_mode_preserving_theme_and_syncs_window()
    {
        var tempDir = CreateTempDir();
        try
        {
            var prefPath = Path.Combine(tempDir, "ui_preferences.json");
            var store = new UiPreferencesStore(prefPath);
            Assert.True(store.Save(new UiPreferences(Theme: ThemeService.CedaTheme, PreviewMode: PreviewModeService.SoftModeName)));

            StaTestRunner.Run(() =>
            {
                var service = new PreviewModeService(store);
                Assert.Equal(PreviewDisplayMode.Soft, service.CurrentMode);

                var window = new Window { Width = 640, Height = 400 };
                service.AttachWindow(window);
                Assert.Equal(PreviewDisplayMode.Soft, PreviewMode.GetMode(window));

                PreviewDisplayMode? observedMode = null;
                service.ModeChanged += m => observedMode = m;

                service.Apply(PreviewDisplayMode.Privacy);
                Assert.Equal(PreviewDisplayMode.Privacy, observedMode);
                Assert.Equal(PreviewDisplayMode.Privacy, PreviewMode.GetMode(window));

                var savedPrivacy = store.Load();
                Assert.Equal(PreviewModeService.PrivacyModeName, savedPrivacy.PreviewMode);
                Assert.Equal(ThemeService.CedaTheme, savedPrivacy.Theme);

                service.SetRevealActive(true);
                Assert.True(service.IsRevealActive);
                Assert.True(PreviewMode.GetIsRevealActive(window));

                service.Apply("Color");
                Assert.Equal(PreviewDisplayMode.Color, service.CurrentMode);
                Assert.Equal(PreviewDisplayMode.Color, PreviewMode.GetMode(window));
                Assert.False(service.IsRevealActive);
                Assert.False(PreviewMode.GetIsRevealActive(window));

                var savedColor = store.Load();
                Assert.Equal(PreviewModeService.ColorModeName, savedColor.PreviewMode);
                Assert.Equal(ThemeService.CedaTheme, savedColor.Theme);

                service.DetachWindow(window);
            });
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public void Controls_badge_icon_thumbnail_empty_state_and_scroll_behavior_load_on_sta_without_exception()
    {
        var tempDir = CreateTempDir();
        try
        {
            var pngPath = Path.Combine(tempDir, "thumb_item.png");
            File.WriteAllBytes(pngPath, BuildSolidPngBytes(128, 128, 120, 90, 160));

            StaTestRunner.Run(() =>
            {
                var isolatedCache = new ThumbnailCache(maxBytes: 4L * 1024 * 1024);
                var previousCache = ThumbnailLoader.ActiveCache;
                ThumbnailLoader.ActiveCache = isolatedCache;
                try
                {
                    var sampleGeometry = Geometry.Parse("M 12,3 L 21,12 L 12,21 L 3,12 Z");
                    sampleGeometry.Freeze();

                    var host = new StackPanel();
                    PreviewMode.SetMode(host, PreviewDisplayMode.Soft);

                    // 1. Badge（覆盖全部 5 个 Tone + ShowDot + IconData + Text）
                    foreach (var tone in AllTones)
                    {
                        var badge = new Badge
                        {
                            Tone = tone,
                            Text = $"状态-{tone}",
                            IconData = sampleGeometry,
                            ShowDot = true,
                        };
                        host.Children.Add(badge);
                        Assert.True(badge.ApplyTemplate());
                        Assert.NotNull(badge.Template);
                        Assert.NotNull(badge.Background);
                        badge.Measure(new Size(240, 40));
                        badge.Arrange(new Rect(0, 0, badge.DesiredSize.Width, badge.DesiredSize.Height));
                        Assert.True(badge.DesiredSize.Width > 0);
                        Assert.True(badge.DesiredSize.Height > 0);
                    }

                    // 2. Icon（线性单色 24x24 包装）
                    var icon = new Icon
                    {
                        Data = sampleGeometry,
                        Size = 20,
                        StrokeThickness = 1.5,
                    };
                    host.Children.Add(icon);
                    icon.Measure(new Size(100, 100));
                    icon.Arrange(new Rect(0, 0, 20, 20));
                    Assert.Equal(20, icon.DesiredSize.Width);
                    Assert.Equal(20, icon.DesiredSize.Height);

                    // 3. Thumbnail（占位 -> 异步加载 -> Soft 压暗 -> IsRevealed 淡出）
                    var thumbnail = new Thumbnail
                    {
                        Width = 40,
                        Height = 40,
                        ShowPrivacyHint = true,
                    };
                    host.Children.Add(thumbnail);
                    thumbnail.Measure(new Size(40, 40));
                    thumbnail.Arrange(new Rect(0, 0, 40, 40));
                    Assert.False(thumbnail.HasImage);
                    Assert.Equal(0.0, thumbnail.DimOverlayOpacity);

                    thumbnail.Source = pngPath;
                    Assert.True(
                        PumpUntil(() => thumbnail.HasImage, TimeSpan.FromSeconds(5)),
                        "Thumbnail 控件未能完成异步图片加载。");
                    Assert.Equal(1.0, thumbnail.DimOverlayOpacity);

                    thumbnail.IsRevealed = true;
                    Assert.Equal(0.0, thumbnail.DimOverlayOpacity);

                    // 4. EmptyState（图标 + 标题 + 说明 + 动作按钮）
                    var emptyState = new EmptyState
                    {
                        IconData = sampleGeometry,
                        Title = "没有匹配的 MOD",
                        Description = "请尝试调整筛选条件或清空搜索词。",
                        ActionText = "重置筛选",
                    };
                    host.Children.Add(emptyState);
                    emptyState.Measure(new Size(480, 320));
                    emptyState.Arrange(new Rect(0, 0, 480, 320));
                    Assert.True(emptyState.DesiredSize.Width > 0);
                    Assert.True(emptyState.DesiredSize.Height > 0);

                    // 5. ScrollIntoViewBehavior（ListBox 选中自动滚动零异常）
                    var listBox = new WpfListBox
                    {
                        Width = 240,
                        Height = 120,
                    };
                    for (var i = 0; i < 12; i++)
                    {
                        listBox.Items.Add($"Item-{i}");
                    }

                    ScrollIntoViewBehavior.SetAutoScrollSelectedItem(listBox, true);
                    listBox.SelectedItem = listBox.Items[8];
                    ScrollIntoViewBehavior.SetTargetItem(listBox, listBox.Items[2]);
                    host.Children.Add(listBox);
                    listBox.Measure(new Size(240, 120));
                    listBox.Arrange(new Rect(0, 0, 240, 120));
                    ScrollIntoViewBehavior.SetAutoScrollSelectedItem(listBox, false);
                }
                finally
                {
                    ThumbnailLoader.ActiveCache = previousCache;
                }
            });
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private static BitmapSource CreateFrozenBitmap(int width, int height)
    {
        var bmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        bmp.Freeze();
        return bmp;
    }

    private static bool PumpUntil(Func<bool> predicate, TimeSpan timeout)
    {
        if (predicate())
        {
            return true;
        }

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(15),
        };
        var deadline = DateTime.UtcNow + timeout;

        void OnTick(object? sender, EventArgs e)
        {
            if (predicate() || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        }

        void OnApplied(WpfImage _, string? __, BitmapSource? ___)
        {
            if (predicate())
            {
                timer.Stop();
                frame.Continue = false;
            }
        }

        timer.Tick += OnTick;
        ThumbnailLoader.LoadApplied += OnApplied;
        try
        {
            timer.Start();
            if (!predicate())
            {
                Dispatcher.PushFrame(frame);
            }

            return predicate();
        }
        finally
        {
            timer.Stop();
            timer.Tick -= OnTick;
            ThumbnailLoader.LoadApplied -= OnApplied;
        }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-w2-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDir(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static byte[] BuildSolidPngBytes(int width, int height, byte r, byte g, byte b)
    {
        using var ms = new MemoryStream();
        ms.Write(PngSignature);

        var ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WritePngChunk(ms, "IHDR", ihdr);

        var rawScanlines = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (1 + width * 3);
            rawScanlines[rowStart] = 0;
            for (var x = 0; x < width; x++)
            {
                var px = rowStart + 1 + x * 3;
                rawScanlines[px] = r;
                rawScanlines[px + 1] = g;
                rawScanlines[px + 2] = b;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }

            idat = compressed.ToArray();
        }

        WritePngChunk(ms, "IDAT", idat);
        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        var lenBytes = new byte[4];
        WriteBigEndianInt32(lenBytes, 0, data.Length);
        output.Write(lenBytes);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        if (data.Length > 0)
        {
            output.Write(data);
        }

        var crc = ComputeCrc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndianInt32(crcBytes, 0, unchecked((int)crc));
        output.Write(crcBytes);
    }

    private static void WriteBigEndianInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes)
        {
            crc = UpdateCrc32Byte(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc32Byte(crc, b);
        }

        return ~crc;
    }

    private static uint UpdateCrc32Byte(uint crc, byte b)
    {
        crc ^= b;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }

    [Fact]
    public void ThumbnailLoader_bounds_portrait_privacy_and_handles_recycling_bursts()
    {
        var dir = CreateTempDir();
        try
        {
            var poster = Path.Combine(dir, "portrait.png");
            var landscape = Path.Combine(dir, "wide.png");
            File.WriteAllBytes(poster, BuildSolidPngBytes(24, 384, 20, 100, 123));
            File.WriteAllBytes(landscape, BuildSolidPngBytes(128, 64, 83, 82, 19));
            StaTestRunner.Run(() =>
            {
                var host = new Grid();
                var images = Enumerable.Range(0, 24).Select(_ => new WpfImage()).ToArray();
                foreach (var image in images) host.Children.Add(image);
                for (var i = 0; i < 80; i++)
                    foreach (var image in images) ThumbnailLoader.SetSource(image, i % 2 == 0 ? landscape : poster);
                Assert.True(PumpUntil(() => images.All(i => i.Source is BitmapSource), TimeSpan.FromSeconds(5)));
                Assert.All(images, i =>
                {
                    var bmp = Assert.IsAssignableFrom<BitmapSource>(i.Source);
                    Assert.Equal(128, bmp.PixelHeight);
                    Assert.Equal(8, bmp.PixelWidth);
                });

                PreviewMode.SetMode(host, PreviewDisplayMode.Privacy);
                Assert.All(images, i => Assert.True(i.Source is null or BitmapSource { PixelHeight: <= 8 }));
                Assert.True(PumpUntil(() => images.All(i => i.Source is BitmapSource), TimeSpan.FromSeconds(5)));
                Assert.All(images, i =>
                {
                    var bmp = Assert.IsAssignableFrom<BitmapSource>(i.Source);
                    Assert.Equal(ThumbnailLoader.PrivacyDecodeWidth, bmp.PixelHeight);
                    Assert.InRange(bmp.PixelWidth, 1, ThumbnailLoader.PrivacyDecodeWidth);
                });
            });
        }
        finally { CleanupTempDir(dir); }
    }

    [Fact]
    public void ThumbnailLoader_recovers_on_rebind_when_a_missing_poster_arrives()
    {
        var dir = CreateTempDir();
        try
        {
            var file = Path.Combine(dir, "arrived.png");
            StaTestRunner.Run(() =>
            {
                var image = new WpfImage();
                bool missed = false;
                void Applied(WpfImage target, string? path, BitmapSource? bitmap)
                {
                    if (image == target && path == file && bitmap is null) missed = true;
                }
                ThumbnailLoader.LoadApplied += Applied;
                try
                {
                    ThumbnailLoader.SetSource(image, file);
                    Assert.True(PumpUntil(() => missed, TimeSpan.FromSeconds(5)));
                    ThumbnailLoader.SetSource(image, null);
                    File.WriteAllBytes(file, BuildSolidPngBytes(128, 64, 123, 111, 153));
                    ThumbnailLoader.SetSource(image, file);
                    Assert.True(PumpUntil(() => image.Source is BitmapSource { PixelHeight: 64 }, TimeSpan.FromSeconds(5)));
                }
                finally { ThumbnailLoader.LoadApplied -= Applied; }
            });
        }
        finally { CleanupTempDir(dir); }
    }
}
