using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// 跨全主题通用的自定义背景图片服务：
/// - 支持在任意深色/浅色预设主题下叠加自定义背景图，并随主题切换自动重算半透明面板通透画刷（槽位 <see cref="BackgroundSurfaceSlot"/> = 5）；
/// - 零 WPF <c>BlurEffect</c>（严格遵守 0 Effect 规范），柔化模糊使用纯 C# 两遍可分离盒式模糊生成冻结缓存位图；
/// - 使用 <see cref="BitmapCacheOption.OnLoad"/> 解码并立即释放文件句柄，支持便携模式数据目录托管副本与自动清理。
/// </summary>
public sealed class CustomBackgroundService
{
    public const int BackgroundSurfaceSlot = 5;
    public const long MaxImageFileBytes = 32L * 1024 * 1024; // 32 MB
    public const int MaxSharpDecodeWidth = 1920;
    public const int MaxBlurWorkingWidth = 960;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp",
    };

    private readonly UiPreferencesStore _preferencesStore;
    private readonly string _managedDirectory;
    private ThemeService? _attachedThemeService;

    public CustomBackgroundService(UiPreferencesStore? preferencesStore = null, string? managedDirectory = null)
    {
        _preferencesStore = preferencesStore ?? new UiPreferencesStore();
        if (!string.IsNullOrWhiteSpace(managedDirectory))
        {
            _managedDirectory = Path.GetFullPath(managedDirectory);
        }
        else
        {
            var prefDir = Path.GetDirectoryName(Path.GetFullPath(_preferencesStore.ResolvedFilePath));
            _managedDirectory = Path.Combine(prefDir ?? AppDataPaths.RootDirectory, "backgrounds");
        }
    }

    public string ImagePath { get; private set; } = string.Empty;
    public string ImageFileName => string.IsNullOrWhiteSpace(ImagePath) ? string.Empty : Path.GetFileName(ImagePath);
    public ImageSource? ImageSource { get; private set; }
    public bool HasBackground => ImageSource is not null;

    public double ImageOpacity { get; private set; } = 0.55;
    public double ScrimOpacity { get; private set; } = 0.40;
    public double PanelOpacity { get; private set; } = 0.86;
    public int BlurRadius { get; private set; }
    public string StretchKey { get; private set; } = "UniformToFill";
    public Stretch StretchMode => ParseStretch(StretchKey);

    public event Action? BackgroundChanged;

    public void AttachThemeService(ThemeService themeService)
    {
        ArgumentNullException.ThrowIfNull(themeService);
        DetachThemeService();
        _attachedThemeService = themeService;
        _attachedThemeService.ThemeChanged += OnThemeChanged;
        RefreshTranslucentSurfaceSlot();
    }

    public void DetachThemeService()
    {
        if (_attachedThemeService is not null)
        {
            _attachedThemeService.ThemeChanged -= OnThemeChanged;
            _attachedThemeService = null;
        }
    }

    private void OnThemeChanged(string _)
    {
        RefreshTranslucentSurfaceSlot();
        BackgroundChanged?.Invoke();
    }

    public void ApplySavedSettings()
    {
        var prefs = _preferencesStore.Load();
        ImageOpacity = prefs.BackgroundOpacity;
        ScrimOpacity = prefs.BackgroundScrimOpacity;
        PanelOpacity = prefs.BackgroundPanelOpacity;
        BlurRadius = prefs.BackgroundBlurRadius;
        StretchKey = prefs.BackgroundStretch;

        if (!string.IsNullOrWhiteSpace(prefs.BackgroundImagePath) && File.Exists(prefs.BackgroundImagePath))
        {
            var decoded = TryLoadFrozenBitmap(prefs.BackgroundImagePath, BlurRadius);
            if (decoded is not null)
            {
                ImagePath = prefs.BackgroundImagePath;
                ImageSource = decoded;
            }
            else
            {
                ImagePath = string.Empty;
                ImageSource = null;
            }
        }
        else
        {
            ImagePath = string.Empty;
            ImageSource = null;
        }

        RefreshTranslucentSurfaceSlot();
        BackgroundChanged?.Invoke();
    }

    public (bool Success, string? Error) SetBackgroundImageFromFile(
        string sourcePath,
        bool copyToManagedStore = true,
        bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return (false, "找不到选定的背景图片文件。");
        }

        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrEmpty(ext) || !SupportedExtensions.Contains(ext))
        {
            return (false, $"不支持的图片格式（{ext}），请选择 PNG / JPG / WEBP / BMP 图片。");
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(sourcePath);
        }
        catch (Exception ex)
        {
            return (false, $"无法访问图片文件：{ex.Message}");
        }

        if (fi.Length <= 0)
        {
            return (false, "选定的图片文件为空。");
        }

        if (fi.Length > MaxImageFileBytes)
        {
            return (false, $"图片体积超过 {MaxImageFileBytes / 1024 / 1024} MB 安全上限，请压缩后再选择。");
        }

        // 先解码校验图片有效性，损坏文件绝不覆盖当前背景
        var decoded = TryLoadFrozenBitmap(sourcePath, BlurRadius);
        if (decoded is null)
        {
            return (false, "图片解码失败（文件可能已损坏或不是有效图像）。");
        }

        var finalPath = Path.GetFullPath(sourcePath);
        string? previousManagedToCleanup = null;

        if (copyToManagedStore)
        {
            try
            {
                Directory.CreateDirectory(_managedDirectory);
                if (IsInsideManagedDirectory(ImagePath) && File.Exists(ImagePath))
                {
                    previousManagedToCleanup = ImagePath;
                }

                var managedTarget = Path.Combine(_managedDirectory, $"wallpaper-{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
                File.Copy(sourcePath, managedTarget, overwrite: false);
                finalPath = managedTarget;
            }
            catch (Exception ex)
            {
                return (false, $"无法将背景图片复制到安全目录：{ex.Message}");
            }
        }

        ImagePath = finalPath;
        ImageSource = decoded;
        RefreshTranslucentSurfaceSlot();

        if (persist)
        {
            PersistCurrent();
        }

        if (!string.IsNullOrWhiteSpace(previousManagedToCleanup)
            && !string.Equals(previousManagedToCleanup, finalPath, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(previousManagedToCleanup); } catch { }
        }

        BackgroundChanged?.Invoke();
        return (true, null);
    }

    public void UpdateDisplaySettings(
        double? imageOpacity = null,
        double? scrimOpacity = null,
        double? panelOpacity = null,
        int? blurRadius = null,
        string? stretchKey = null,
        bool persist = true)
    {
        var changed = false;
        var needReloadBitmap = false;
        var needRefreshSlot = false;

        if (imageOpacity.HasValue && double.IsFinite(imageOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(imageOpacity.Value, 2), 0.10, 1.00);
            if (Math.Abs(ImageOpacity - clamped) > 0.001)
            {
                ImageOpacity = clamped;
                changed = true;
            }
        }

        if (scrimOpacity.HasValue && double.IsFinite(scrimOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(scrimOpacity.Value, 2), 0.00, 0.85);
            if (Math.Abs(ScrimOpacity - clamped) > 0.001)
            {
                ScrimOpacity = clamped;
                changed = true;
            }
        }

        if (panelOpacity.HasValue && double.IsFinite(panelOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(panelOpacity.Value, 2), 0.55, 1.00);
            if (Math.Abs(PanelOpacity - clamped) > 0.001)
            {
                PanelOpacity = clamped;
                changed = true;
                needRefreshSlot = true;
            }
        }

        if (blurRadius.HasValue)
        {
            var clamped = Math.Clamp(blurRadius.Value, 0, 24);
            if (BlurRadius != clamped)
            {
                BlurRadius = clamped;
                changed = true;
                needReloadBitmap = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(stretchKey))
        {
            var normalizedStretch = stretchKey.Trim().ToLowerInvariant() switch
            {
                "uniform" => "Uniform",
                "fill" => "Fill",
                _ => "UniformToFill",
            };
            if (!string.Equals(StretchKey, normalizedStretch, StringComparison.Ordinal))
            {
                StretchKey = normalizedStretch;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        if (needReloadBitmap && !string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
        {
            var reloaded = TryLoadFrozenBitmap(ImagePath, BlurRadius);
            if (reloaded is not null)
            {
                ImageSource = reloaded;
            }
        }

        if (needRefreshSlot)
        {
            RefreshTranslucentSurfaceSlot();
        }

        if (persist)
        {
            PersistCurrent();
        }

        BackgroundChanged?.Invoke();
    }

    public void ResetDisplaySettings(bool persist = true)
    {
        UpdateDisplaySettings(
            imageOpacity: 0.55,
            scrimOpacity: 0.40,
            panelOpacity: 0.86,
            blurRadius: 0,
            stretchKey: "UniformToFill",
            persist: persist);
    }

    public void ClearBackground(bool persist = true)
    {
        var oldManaged = IsInsideManagedDirectory(ImagePath) ? ImagePath : null;
        ImagePath = string.Empty;
        ImageSource = null;
        RefreshTranslucentSurfaceSlot();

        if (persist)
        {
            PersistCurrent();
        }

        if (!string.IsNullOrWhiteSpace(oldManaged))
        {
            try { if (File.Exists(oldManaged)) File.Delete(oldManaged); } catch { }
        }

        BackgroundChanged?.Invoke();
    }

    /// <summary>
    /// 依据当前活动主题的 <c>Color.Surface.*</c> 原色，动态刷新槽位 5 的半透明表面画刷。
    /// 无自定义背景时保持空词典，确保零开销且不改变原版默认视觉。
    /// </summary>
    public void RefreshTranslucentSurfaceSlot()
    {
        var app = System.Windows.Application.Current;
        if (app is null
            || (app.Dispatcher is not null && !app.Dispatcher.CheckAccess())
            || app.Resources.MergedDictionaries.Count <= BackgroundSurfaceSlot)
        {
            return;
        }

        if (!HasBackground || PanelOpacity >= 0.999)
        {
            if (app.Resources.MergedDictionaries[BackgroundSurfaceSlot].Count > 0)
            {
                app.Resources.MergedDictionaries[BackgroundSurfaceSlot] = new ResourceDictionary();
            }

            return;
        }

        var tokenDict = app.Resources.MergedDictionaries.Count > ThemeService.TokenSlot
            ? app.Resources.MergedDictionaries[ThemeService.TokenSlot]
            : null;
        if (tokenDict is null)
        {
            return;
        }

        var overlayDict = new ResourceDictionary();
        AddTranslucentBrush(overlayDict, tokenDict, "Color.Surface.Sunken", "Brush.Surface.Sunken", Math.Clamp(PanelOpacity * 0.90, 0.48, 0.96));
        AddTranslucentBrush(overlayDict, tokenDict, "Color.Surface.Raised", "Brush.Surface.Raised", Math.Clamp(PanelOpacity, 0.52, 0.98));
        AddTranslucentBrush(overlayDict, tokenDict, "Color.Surface.Overlay", "Brush.Surface.Overlay", Math.Clamp(PanelOpacity + 0.08, 0.72, 0.99));

        app.Resources.MergedDictionaries[BackgroundSurfaceSlot] = overlayDict;
    }

    private static void AddTranslucentBrush(
        ResourceDictionary target,
        ResourceDictionary sourceTokens,
        string colorKey,
        string brushKey,
        double targetAlphaRatio)
    {
        if (sourceTokens[colorKey] is not System.Windows.Media.Color baseColor)
        {
            return;
        }

        var targetAlpha = (byte)Math.Clamp((int)Math.Round(targetAlphaRatio * 255.0), 0, 255);
        // 若主题本身就是玻璃半透明风格（alpha 已低于目标），保留其原有更通透的 alpha
        var effectiveAlpha = Math.Min(baseColor.A, targetAlpha);
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(effectiveAlpha, baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        target[brushKey] = brush;
    }

    private void PersistCurrent()
    {
        var existing = _preferencesStore.Load();
        _preferencesStore.Save(existing with
        {
            BackgroundImagePath = ImagePath,
            BackgroundOpacity = ImageOpacity,
            BackgroundScrimOpacity = ScrimOpacity,
            BackgroundPanelOpacity = PanelOpacity,
            BackgroundBlurRadius = BlurRadius,
            BackgroundStretch = StretchKey,
        });
    }

    private bool IsInsideManagedDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.TrimEndingDirectorySeparator(_managedDirectory) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static Stretch ParseStretch(string? key) =>
        key?.Trim().ToLowerInvariant() switch
        {
            "uniform" => Stretch.Uniform,
            "fill" => Stretch.Fill,
            _ => Stretch.UniformToFill,
        };

    internal static BitmapSource? TryLoadFrozenBitmap(string path, int blurRadius)
    {
        try
        {
            var decodeWidth = blurRadius > 0 ? MaxBlurWorkingWidth : MaxSharpDecodeWidth;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            if (blurRadius <= 0)
            {
                return bmp;
            }

            return ApplySeparableBoxBlur(bmp, Math.Clamp(blurRadius, 1, 24));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 零 WPF Effect 的高性能 CPU 两遍可分离盒式模糊（O(W*H) 滑动窗口），返回冻结位图。
    /// </summary>
    internal static BitmapSource ApplySeparableBoxBlur(BitmapSource source, int radius)
    {
        var formatted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var width = formatted.PixelWidth;
        var height = formatted.PixelHeight;
        if (width <= 1 || height <= 1 || radius <= 0)
        {
            return source;
        }

        var stride = width * 4;
        var src = new byte[height * stride];
        formatted.CopyPixels(src, stride, 0);

        var temp = new byte[src.Length];
        var dst = new byte[src.Length];

        // 连续执行 2 轮可分离盒式模糊，近似柔和的高斯虚化效果
        BoxBlurHorizontal(src, temp, width, height, radius);
        BoxBlurVertical(temp, dst, width, height, radius);
        BoxBlurHorizontal(dst, temp, width, height, Math.Max(1, radius / 2));
        BoxBlurVertical(temp, dst, width, height, Math.Max(1, radius / 2));

        var result = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            dst,
            stride);
        result.Freeze();
        return result;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int width, int height, int radius)
    {
        var window = radius * 2 + 1;
        var stride = width * 4;
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            int sumB = 0, sumG = 0, sumR = 0, sumA = 0;

            for (var k = -radius; k <= radius; k++)
            {
                var x = Math.Clamp(k, 0, width - 1);
                var idx = rowOffset + x * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
                sumA += src[idx + 3];
            }

            for (var x = 0; x < width; x++)
            {
                var outIdx = rowOffset + x * 4;
                dst[outIdx] = (byte)(sumB / window);
                dst[outIdx + 1] = (byte)(sumG / window);
                dst[outIdx + 2] = (byte)(sumR / window);
                dst[outIdx + 3] = (byte)(sumA / window);

                var removeX = Math.Clamp(x - radius, 0, width - 1);
                var addX = Math.Clamp(x + radius + 1, 0, width - 1);
                var rIdx = rowOffset + removeX * 4;
                var aIdx = rowOffset + addX * 4;

                sumB += src[aIdx] - src[rIdx];
                sumG += src[aIdx + 1] - src[rIdx + 1];
                sumR += src[aIdx + 2] - src[rIdx + 2];
                sumA += src[aIdx + 3] - src[rIdx + 3];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int width, int height, int radius)
    {
        var window = radius * 2 + 1;
        var stride = width * 4;
        for (var x = 0; x < width; x++)
        {
            var colOffset = x * 4;
            int sumB = 0, sumG = 0, sumR = 0, sumA = 0;

            for (var k = -radius; k <= radius; k++)
            {
                var y = Math.Clamp(k, 0, height - 1);
                var idx = y * stride + colOffset;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
                sumA += src[idx + 3];
            }

            for (var y = 0; y < height; y++)
            {
                var outIdx = y * stride + colOffset;
                dst[outIdx] = (byte)(sumB / window);
                dst[outIdx + 1] = (byte)(sumG / window);
                dst[outIdx + 2] = (byte)(sumR / window);
                dst[outIdx + 3] = (byte)(sumA / window);

                var removeY = Math.Clamp(y - radius, 0, height - 1);
                var addY = Math.Clamp(y + radius + 1, 0, height - 1);
                var rIdx = removeY * stride + colOffset;
                var aIdx = addY * stride + colOffset;

                sumB += src[aIdx] - src[rIdx];
                sumG += src[aIdx + 1] - src[rIdx + 1];
                sumR += src[aIdx + 2] - src[rIdx + 2];
                sumA += src[aIdx + 3] - src[rIdx + 3];
            }
        }
    }
}
