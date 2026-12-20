using System.IO;
using System.Windows.Media.Imaging;
using L4D2Mods.Desktop.Behaviors;

namespace L4D2Mods.Desktop.Converters;

/// <summary>
/// 线程安全的 48 MB 字节预算 LRU 缩略图缓存（ADR D8 / §6.1）：
/// 按 <c>Σ pixelW * pixelH * 4</c> 精确记账，按 <c>$"{mode}|{bucket}|{canonicalPath}|{len}|{mtimeTicks}"</c> 分桶，
/// 同时支持失败解码的负缓存（避免反复重解码坏图）。
/// </summary>
public sealed class ThumbnailCache
{
    public const long DefaultMaxBytes = 48L * 1024 * 1024;
    public const int DefaultMaxNegativeEntries = 2048;

    private readonly record struct CacheEntry(string Key, BitmapSource? Bitmap, long Bytes);

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly int _maxNegativeEntries;
    private long _currentBytes;
    private int _negativeCount;

    /// <summary>
    /// 进程内共享默认缩略图缓存（48 MB 上限）。
    /// </summary>
    public static ThumbnailCache Shared { get; } = new(DefaultMaxBytes, DefaultMaxNegativeEntries);

    public ThumbnailCache(long maxBytes = DefaultMaxBytes, int maxNegativeEntries = DefaultMaxNegativeEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxNegativeEntries, 0);

        MaxBytes = maxBytes;
        _maxNegativeEntries = maxNegativeEntries;
    }

    public long MaxBytes { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public int NegativeCount
    {
        get
        {
            lock (_gate)
            {
                return _negativeCount;
            }
        }
    }

    public long CurrentBytes
    {
        get
        {
            lock (_gate)
            {
                return _currentBytes;
            }
        }
    }

    /// <summary>
    /// 按 32bpp RGBA 像素缓冲估算位图占用字节数：<c>pixelW * pixelH * 4</c>。
    /// </summary>
    public static long EstimateBytes(BitmapSource? bitmap)
    {
        if (bitmap is null)
        {
            return 0L;
        }

        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return 0L;
        }

        return (long)width * height * 4L;
    }

    /// <summary>
    /// 规范化文件路径，用于跨调用一致地构造缓存键。
    /// </summary>
    public static string CanonicalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    /// <summary>
    /// 构造标准分桶缓存键：<c>$"{mode}|{bucket}|{canonicalPath}|{len}|{mtimeTicks}"</c>。
    /// </summary>
    public static string BuildKey(
        PreviewDisplayMode mode,
        int bucketWidth,
        string path,
        long fileLength,
        long lastWriteTicks) =>
        BuildKey(mode.ToString(), bucketWidth, path, fileLength, lastWriteTicks);

    /// <summary>
    /// 构造标准分桶缓存键：<c>$"{mode}|{bucket}|{canonicalPath}|{len}|{mtimeTicks}"</c>。
    /// </summary>
    public static string BuildKey(
        string mode,
        int bucketWidth,
        string path,
        long fileLength,
        long lastWriteTicks)
    {
        var normalizedMode = string.IsNullOrWhiteSpace(mode) ? nameof(PreviewDisplayMode.Soft) : mode.Trim();
        var canonical = CanonicalizePath(path);
        return $"{normalizedMode}|{bucketWidth}|{canonical}|{fileLength}|{lastWriteTicks}";
    }

    /// <summary>
    /// 查询缓存并刷新 LRU 热度。
    /// 返回 <see langword="true"/> 表示命中（若 <paramref name="bitmap"/> 为 <see langword="null"/> 表示命中负缓存）。
    /// </summary>
    public bool TryGet(string key, out BitmapSource? bitmap)
    {
        if (string.IsNullOrEmpty(key))
        {
            bitmap = null;
            return false;
        }

        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                bitmap = null;
                return false;
            }

            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }

            bitmap = node.Value.Bitmap;
            return true;
        }
    }

    /// <summary>
    /// 写入位图或失败负缓存（<paramref name="bitmap"/> 为 <see langword="null"/>）。
    /// 超出 <see cref="MaxBytes"/> 时按 LRU 顺序淘汰最久未用项。
    /// </summary>
    public void Set(string key, BitmapSource? bitmap)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (bitmap is not null && !bitmap.IsFrozen && bitmap.CheckAccess() && bitmap.CanFreeze)
        {
            bitmap.Freeze();
        }

        var entryBytes = EstimateBytes(bitmap);

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                RemoveNodeLocked(existing);
            }

            if (bitmap is not null)
            {
                // 单张图像超出总预算时不入缓存，确保 CurrentBytes 严格 <= MaxBytes。
                if (entryBytes > MaxBytes)
                {
                    return;
                }
            }
            else if (_maxNegativeEntries <= 0)
            {
                return;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, bitmap, entryBytes));
            _lru.AddFirst(node);
            _map[key] = node;
            _currentBytes += entryBytes;
            if (bitmap is null)
            {
                _negativeCount++;
            }

            EvictOverBudgetLocked();
        }
    }

    /// <summary>
    /// 记录指定键的解码失败负缓存。
    /// </summary>
    public void SetFailure(string key) => Set(key, null);

    /// <summary>
    /// 移除单个缓存项。
    /// </summary>
    public bool Remove(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
            {
                return false;
            }

            RemoveNodeLocked(node);
            return true;
        }
    }

    /// <summary>
    /// 清空全部缓存并重置字节计数。
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0L;
            _negativeCount = 0;
        }
    }

    private void RemoveNodeLocked(LinkedListNode<CacheEntry> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _currentBytes -= node.Value.Bytes;
        if (_currentBytes < 0L)
        {
            _currentBytes = 0L;
        }

        if (node.Value.Bitmap is null && _negativeCount > 0)
        {
            _negativeCount--;
        }
    }

    private void EvictOverBudgetLocked()
    {
        while (_currentBytes > MaxBytes && _lru.Last is not null)
        {
            RemoveNodeLocked(_lru.Last);
        }

        if (_negativeCount > _maxNegativeEntries)
        {
            var cursor = _lru.Last;
            while (cursor is not null && _negativeCount > _maxNegativeEntries)
            {
                var prev = cursor.Previous;
                if (cursor.Value.Bitmap is null)
                {
                    RemoveNodeLocked(cursor);
                }

                cursor = prev;
            }
        }
    }
}
