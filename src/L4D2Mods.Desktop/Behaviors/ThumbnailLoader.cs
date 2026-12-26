using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Desktop.Converters;
using WpfImage = System.Windows.Controls.Image;

namespace L4D2Mods.Desktop.Behaviors;

/// <summary>
/// 异步缩略图加载附加行为（ADR D8 / §6.1）：
/// <list type="bullet">
/// <item><description>DPI/目标宽分档归档到 <c>{128, 256, 512}</c>；隐私未揭示时将长边限制为 8 像素 + <c>BitmapScalingMode.Linear</c> 原生糊化（零 <c>BlurEffect</c>）。</description></item>
/// <item><description>命中 <see cref="ThumbnailCache"/> 时同步赋值冻结 <see cref="BitmapSource"/>，避免回滚闪烁。</description></item>
/// <item><description>未命中时进入 LIFO 有界并发队列（并发度 2），配合每控件单调版本号防止虚拟化 Recycling 容器错图。</description></item>
/// <item><description>响应 <see cref="PreviewMode.ModeProperty"/> 与 <see cref="PreviewMode.IsRevealActiveProperty"/> 变更即时热重解码。</description></item>
/// </list>
/// </summary>
public static class ThumbnailLoader
{
    public const int SmallBucketWidth = 128;
    public const int MediumBucketWidth = 256;
    public const int LargeBucketWidth = 512;
    public const int PrivacyDecodeWidth = 8;

    private const int MaxConcurrency = 2;
    private const int MaxPendingRequests = 256;

    private sealed class RequestState
    {
        private long _version;
        // Only accessed under QueueGate. Superseded requests cannot evict another visible poster.
        public LinkedListNode<DecodeRequest>? Pending { get; set; }

        public long NextVersion() => Interlocked.Increment(ref _version);

        public long CurrentVersion => Volatile.Read(ref _version);
    }

    private sealed record DecodeRequest(
        WeakReference<WpfImage> ImageRef,
        RequestState State,
        long Version,
        string SourcePath,
        PreviewDisplayMode EffectiveMode,
        string? CacheKey,
        int DecodeWidth,
        ThumbnailCache Cache,
        Dispatcher Dispatcher);

    private readonly record struct CachedFileStat(long TickMs, bool Exists, long Length, long LastWriteTicks);
    private static ConcurrentDictionary<string, CachedFileStat> _statCache = new(StringComparer.OrdinalIgnoreCase);

    // A fresh scan can deliver new JPEGs under existing filenames. Preserve matching decoded
    // pixels, but let the workers recheck size and time. Pre-scan work keeps its old map.
    internal static void RefreshFileMetadata() =>
        Interlocked.Exchange(ref _statCache, new ConcurrentDictionary<string, CachedFileStat>(StringComparer.OrdinalIgnoreCase));
    private const long StatCacheTtlMs = 5000;
    private const int MaxStatCacheEntries = 4096;

    private static readonly object QueueGate = new();
    private static readonly LinkedList<DecodeRequest> LifoQueue = new();
    private static int _activeWorkers;

    private static readonly DependencyProperty RequestStateProperty =
        DependencyProperty.RegisterAttached(
            "RequestState",
            typeof(RequestState),
            typeof(ThumbnailLoader),
            new PropertyMetadata(null));

    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.RegisterAttached(
            "Source",
            typeof(string),
            typeof(ThumbnailLoader),
            new PropertyMetadata(null, OnLoaderInputChanged));

    public static readonly DependencyProperty BucketWidthProperty =
        DependencyProperty.RegisterAttached(
            "BucketWidth",
            typeof(int),
            typeof(ThumbnailLoader),
            new PropertyMetadata(SmallBucketWidth, OnLoaderInputChanged));

    /// <summary>
    /// 供测试替换的缓存实例；生产环境默认使用 <see cref="ThumbnailCache.Shared"/>。
    /// </summary>
    internal static ThumbnailCache ActiveCache { get; set; } = ThumbnailCache.Shared;

    /// <summary>
    /// 供单元测试确定性观测单次加载完成（UI 线程回填后触发）。
    /// </summary>
    internal static event Action<WpfImage, string?, BitmapSource?>? LoadApplied;

    public static string? GetSource(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (string?)obj.GetValue(SourceProperty);
    }

    public static void SetSource(DependencyObject obj, string? value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(SourceProperty, value);
    }

    public static int GetBucketWidth(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (int)obj.GetValue(BucketWidthProperty);
    }

    public static void SetBucketWidth(DependencyObject obj, int value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(BucketWidthProperty, value);
    }

    /// <summary>
    /// 将请求宽度向上归档至 <c>{128, 256, 512}</c>。
    /// </summary>
    public static int NormalizeBucketWidth(int requestedWidth)
    {
        if (requestedWidth <= SmallBucketWidth)
        {
            return SmallBucketWidth;
        }

        if (requestedWidth <= MediumBucketWidth)
        {
            return MediumBucketWidth;
        }

        return LargeBucketWidth;
    }

    /// <summary>
    /// 按目标显示 DIP 宽度与当前显示器 DPI 缩放比选择解码分档 <c>{128, 256, 512}</c>。
    /// </summary>
    public static int SelectBucketWidth(double dipWidth, double dpiScale)
    {
        var safeDip = double.IsNaN(dipWidth) || double.IsInfinity(dipWidth) || dipWidth <= 0 ? SmallBucketWidth : dipWidth;
        var safeScale = double.IsNaN(dpiScale) || double.IsInfinity(dpiScale) || dpiScale <= 0 ? 1.0 : dpiScale;
        var physicalWidth = (int)Math.Min(LargeBucketWidth, Math.Ceiling(safeDip * safeScale));
        return NormalizeBucketWidth(physicalWidth);
    }

    internal static void OnPreviewStateChanged(DependencyObject target)
    {
        if (target is WpfImage image && !string.IsNullOrWhiteSpace(GetSource(image)))
        {
            ScheduleLoad(image);
        }
    }

    private static void OnLoaderInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WpfImage image)
        {
            ScheduleLoad(image);
        }
    }

    private static RequestState GetOrCreateState(WpfImage image)
    {
        if (image.GetValue(RequestStateProperty) is RequestState existing)
        {
            return existing;
        }

        var created = new RequestState();
        image.SetValue(RequestStateProperty, created);
        return created;
    }

    private static void ScheduleLoad(WpfImage image)
    {
        var state = GetOrCreateState(image);
        var version = state.NextVersion();

        var sourcePath = GetSource(image);
        var mode = PreviewMode.GetMode(image);
        var isRevealActive = PreviewMode.GetIsRevealActive(image);
        var isPrivacyMosaic = mode == PreviewDisplayMode.Privacy && !isRevealActive;

        // 隐私未揭示使用 Linear 双线性放大 8px 糊化图，绝不使用 BlurEffect；其余模式使用高质量缩放。
        RenderOptions.SetBitmapScalingMode(
            image,
            isPrivacyMosaic ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            image.Source = null;
            LoadApplied?.Invoke(image, sourcePath, null);
            return;
        }

        string canonicalPath;
        try
        {
            canonicalPath = ThumbnailCache.CanonicalizePath(sourcePath);
        }
        catch
        {
            image.Source = null;
            LoadApplied?.Invoke(image, sourcePath, null);
            return;
        }

        var normalizedBucket = NormalizeBucketWidth(GetBucketWidth(image));
        var decodeWidth = isPrivacyMosaic ? PrivacyDecodeWidth : normalizedBucket;
        var effectiveMode = isPrivacyMosaic
            ? PreviewDisplayMode.Privacy
            : (mode == PreviewDisplayMode.Privacy ? PreviewDisplayMode.Color : mode);

        var cache = ActiveCache;
        string? cacheKey = null;

        // 仅在内存 StatCache 命中时于 UI 线程同步查像素缓存（零 UI 线程磁盘 FileInfo 阻塞），
        // 首次遇到路径时下沉到后台解码队列执行 FileInfo + 解码。
        if (TryGetFreshStat(canonicalPath, out var stat))
        {

            cacheKey = ThumbnailCache.BuildKey(effectiveMode, decodeWidth, canonicalPath, stat.Length, stat.LastWriteTicks);

            // 命中缓存（含负缓存）立即同步赋值，避免虚拟化回滚或 Alt 揭示时占位闪烁。
            if (cache.TryGet(cacheKey, out var cachedBitmap))
            {
                image.Source = cachedBitmap;
                LoadApplied?.Invoke(image, sourcePath, cachedBitmap);
                return;
            }
        }

        // 未命中时先清空旧图，防止 Recycling 容器短暂残留上一项缩略图。
        image.Source = null;

        var request = new DecodeRequest(
            new WeakReference<WpfImage>(image),
            state,
            version,
            canonicalPath,
            effectiveMode,
            cacheKey,
            decodeWidth,
            cache,
            image.Dispatcher);

        EnqueueLifo(request);
    }

    private static bool TryGetFreshStat(string canonicalPath, out CachedFileStat stat)
    {
        if (Volatile.Read(ref _statCache).TryGetValue(canonicalPath, out stat))
        {
            if (Environment.TickCount64 - stat.TickMs <= StatCacheTtlMs)
            {
                return true;
            }
        }

        stat = default;
        return false;
    }

    private static CachedFileStat CaptureAndCacheStat(string canonicalPath)
    {
        var map = Volatile.Read(ref _statCache);
        CachedFileStat stat;
        try
        {
            var info = new FileInfo(canonicalPath);
            stat = info.Exists
                ? new CachedFileStat(Environment.TickCount64, true, info.Length, info.LastWriteTimeUtc.Ticks)
                : new CachedFileStat(Environment.TickCount64, false, 0, 0);
        }
        catch
        {
            stat = new CachedFileStat(Environment.TickCount64, false, 0, 0);
        }

        // Do not cache an absent path. Workshop may finish the poster after the VPK.
        if (!stat.Exists) return stat;
        if (map.Count >= MaxStatCacheEntries) map.Clear();
        map[canonicalPath] = stat;
        return stat;
    }

    private static void EnqueueLifo(DecodeRequest request)
    {
        lock (QueueGate)
        {
            if (request.State.Pending is { } stale) LifoQueue.Remove(stale);
            request.State.Pending = LifoQueue.AddFirst(request);
            while (LifoQueue.Count > MaxPendingRequests)
            {
                LifoQueue.Last!.Value.State.Pending = null;
                LifoQueue.RemoveLast();
            }

            if (_activeWorkers < MaxConcurrency)
            {
                _activeWorkers++;
                _ = Task.Run(WorkerLoop);
            }
        }
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            DecodeRequest request;
            lock (QueueGate)
            {
                if (LifoQueue.First is null)
                {
                    _activeWorkers--;
                    return;
                }

                request = LifoQueue.First.Value;
                LifoQueue.RemoveFirst();
                request.State.Pending = null;
            }

            ExecuteRequest(request);
        }
    }

    private static void ExecuteRequest(DecodeRequest request)
    {
        // 出队即丢弃：若容器已被回收或已切向新请求，直接跳过磁盘 I/O 与解码。
        if (request.Version != request.State.CurrentVersion || !request.ImageRef.TryGetTarget(out _))
        {
            return;
        }

        var cacheKey = request.CacheKey;
        if (cacheKey is null)
        {
            var stat = CaptureAndCacheStat(request.SourcePath);
            if (!stat.Exists)
            {
                DispatchResult(request, null);
                return;
            }

            cacheKey = ThumbnailCache.BuildKey(
                request.EffectiveMode,
                request.DecodeWidth,
                request.SourcePath,
                stat.Length,
                stat.LastWriteTicks);
        }

        if (!request.Cache.TryGet(cacheKey, out var bitmap))
        {
            bitmap = DecodeBitmapFrozen(request.SourcePath, request.DecodeWidth);
            request.Cache.Set(cacheKey, bitmap);
        }

        DispatchResult(request, bitmap);
    }

    private static void DispatchResult(DecodeRequest request, BitmapSource? bitmap)
    {

        if (request.Version != request.State.CurrentVersion || !request.ImageRef.TryGetTarget(out _))
        {
            return;
        }

        if (request.Dispatcher.HasShutdownStarted || request.Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = request.Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() =>
            {
                if (!request.ImageRef.TryGetTarget(out var target))
                {
                    return;
                }

                if (request.Version != request.State.CurrentVersion)
                {
                    return;
                }

                target.Source = bitmap;
                LoadApplied?.Invoke(target, request.SourcePath, bitmap);
            }));
    }

    private static BitmapSource? DecodeBitmapFrozen(string sourcePath, int decodeWidth)
    {
        try
        {
            using var stream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            // Read dimensions without expanding the full bitmap. Width alone can create
            // a very tall buffer and leave vertical detail visible in privacy mode.
            var probe = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            var frame = probe.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024) return null;
            stream.Position = 0;
            var factor = (double)decodeWidth / Math.Max(width, height);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * factor));
            bitmap.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * factor));
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
