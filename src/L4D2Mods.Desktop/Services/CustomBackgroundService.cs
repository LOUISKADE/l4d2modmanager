using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Services;

[Flags]
public enum BackgroundChangeKind
{
    None = 0,
    Image = 1 << 0,
    ImageOpacity = 1 << 1,
    ScrimOpacity = 1 << 2,
    PanelOpacity = 1 << 3,
    BlurRadius = 1 << 4,
    Stretch = 1 << 5,
    BrokenState = 1 << 6,
    All = Image | ImageOpacity | ScrimOpacity | PanelOpacity | BlurRadius | Stretch | BrokenState,
}

/// <summary>
/// 跨全主题通用的自定义背景图片服务：
/// - 支持在任意深色/浅色预设主题下叠加自定义背景图，并随主题切换自动重算半透明面板通透画刷（槽位 <see cref="BackgroundSurfaceSlot"/> = 5）；
/// - 严格边界防护（R-01）：先通过 <see cref="BitmapDecoder"/> 读取帧元数据校验像素总数/宽高比，仅按需缩小、绝不放大，并走 <see cref="FileStream"/> 流式解码（零 URI 缓存与文件锁）；
/// - 高性能零 Effect 柔化（R-02）：内存缓存缩略柔化基图，支持后台线程单调版本号异步模糊与按需防抖落盘；
/// - 事务级落盘回滚（R-05）与便携模式相对路径解析（R-07）。
/// </summary>
public sealed class CustomBackgroundService
{
    public const int BackgroundSurfaceSlot = 5;
    public const long MaxImageFileBytes = 32L * 1024 * 1024; // 32 MB
    public const long MaxSourcePixels = 24_000_000L;         // 24 MP 安全上限（拦截像素炸弹）
    public const int MaxSourceDimension = 12_000;
    public const double MaxAspectRatio = 10.0;
    public const int MaxSharpDecodeWidth = 2560;
    public const int MaxSharpDecodeHeight = 1600;
    public const int MaxBlurWorkingWidth = 960;
    public const int MaxBlurWorkingHeight = 600;
    public const double MinPanelOpacity = 0.65;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp",
    };

    private readonly UiPreferencesStore _preferencesStore;
    private readonly string _managedDirectory;
    private ThemeService? _attachedThemeService;

    private BitmapSource? _sharpSource;
    private BitmapSource? _blurBaseSource;
    private long _blurVersion;
    private Task _pendingBlurTask = Task.CompletedTask;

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

    public string ManagedDirectory => _managedDirectory;

    public string ImagePath { get; private set; } = string.Empty;
    public string ImageFileName => string.IsNullOrWhiteSpace(ImagePath) ? string.Empty : Path.GetFileName(ImagePath);
    public ImageSource? ImageSource { get; private set; }
    public bool HasBackground => ImageSource is not null;

    public bool HasBrokenSavedBackground { get; private set; }
    public string BrokenSavedBackgroundError { get; private set; } = string.Empty;

    public double ImageOpacity { get; private set; } = 0.55;
    public double ScrimOpacity { get; private set; } = 0.40;
    public double PanelOpacity { get; private set; } = 0.86;
    public int BlurRadius { get; private set; }
    public string StretchKey { get; private set; } = "UniformToFill";
    public Stretch StretchMode => ParseStretch(StretchKey);

    public event Action? BackgroundChanged;
    public event Action<BackgroundChangeKind>? BackgroundStateChanged;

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

    internal Task WaitForPendingBlurAsync() => Volatile.Read(ref _pendingBlurTask);

    private void OnThemeChanged(string _)
    {
        RefreshTranslucentSurfaceSlot();
        RaiseChanged(BackgroundChangeKind.PanelOpacity);
    }

    public void ApplySavedSettings()
    {
        Interlocked.Increment(ref _blurVersion);
        var prefs = _preferencesStore.Load();
        ImageOpacity = prefs.BackgroundOpacity;
        ScrimOpacity = prefs.BackgroundScrimOpacity;
        PanelOpacity = prefs.BackgroundPanelOpacity;
        BlurRadius = prefs.BackgroundBlurRadius;
        StretchKey = prefs.BackgroundStretch;

        HasBrokenSavedBackground = false;
        BrokenSavedBackgroundError = string.Empty;
        _sharpSource = null;
        _blurBaseSource = null;
        ImagePath = string.Empty;
        ImageSource = null;

        if (!string.IsNullOrWhiteSpace(prefs.BackgroundImagePath))
        {
            var resolved = TryResolvePersistedPath(prefs.BackgroundImagePath);
            string? loadErr = null;
            if (resolved is not null
                && TryLoadDualBases(resolved, out var sharp, out var blurBase, out loadErr)
                && sharp is not null
                && blurBase is not null)
            {
                ImagePath = resolved;
                _sharpSource = sharp;
                _blurBaseSource = blurBase;
                ImageSource = BlurRadius > 0
                    ? ApplySeparableBoxBlur(blurBase, Math.Clamp(BlurRadius, 1, 24))
                    : sharp;
            }
            else
            {
                HasBrokenSavedBackground = true;
                BrokenSavedBackgroundError = resolved is null
                    ? "已保存的背景图片文件已缺失或被移动，可重新选择或清除失效记录。"
                    : (loadErr ?? "已保存的背景图片无法解码，可重新选择或清除失效记录。");
            }
        }

        RefreshTranslucentSurfaceSlot();
        RaiseChanged(BackgroundChangeKind.All);
    }

    public (bool Success, string? Error) SetBackgroundImageFromFile(
        string sourcePath,
        bool copyToManagedStore = true,
        bool persist = true)
    {
        if (!TryLoadDualBases(sourcePath, out var sharp, out var blurBase, out var loadError)
            || sharp is null
            || blurBase is null)
        {
            return (false, loadError ?? "图片解码失败（文件可能已损坏或不是有效图像）。");
        }

        var ext = Path.GetExtension(sourcePath);
        var nextSource = BlurRadius > 0
            ? ApplySeparableBoxBlur(blurBase, Math.Clamp(BlurRadius, 1, 24))
            : sharp;

        var finalPath = Path.GetFullPath(sourcePath);
        string? newlyCopiedManagedPath = null;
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
                newlyCopiedManagedPath = managedTarget;
                finalPath = managedTarget;
            }
            catch (Exception ex)
            {
                return (false, $"无法将背景图片复制到安全目录：{ex.Message}");
            }
        }

        // 保存旧状态快照以便持久化失败时原子回滚（R-05）
        var prevPath = ImagePath;
        var prevSharp = _sharpSource;
        var prevBlurBase = _blurBaseSource;
        var prevImageSource = ImageSource;
        var prevBroken = HasBrokenSavedBackground;
        var prevBrokenErr = BrokenSavedBackgroundError;

        Interlocked.Increment(ref _blurVersion);
        ImagePath = finalPath;
        _sharpSource = sharp;
        _blurBaseSource = blurBase;
        ImageSource = nextSource;
        HasBrokenSavedBackground = false;
        BrokenSavedBackgroundError = string.Empty;

        if (persist && !PersistCurrent())
        {
            // 写盘失败：完整回滚内存状态、清理本次新建副本，绝不删除原托管副本
            ImagePath = prevPath;
            _sharpSource = prevSharp;
            _blurBaseSource = prevBlurBase;
            ImageSource = prevImageSource;
            HasBrokenSavedBackground = prevBroken;
            BrokenSavedBackgroundError = prevBrokenErr;
            RefreshTranslucentSurfaceSlot();

            if (!string.IsNullOrWhiteSpace(newlyCopiedManagedPath))
            {
                try { if (File.Exists(newlyCopiedManagedPath)) File.Delete(newlyCopiedManagedPath); } catch { }
            }

            return (false, "保存背景偏好失败（配置目录可能只读或被占用），已保留原有背景设置。");
        }

        RefreshTranslucentSurfaceSlot();

        if (!string.IsNullOrWhiteSpace(previousManagedToCleanup)
            && !string.Equals(previousManagedToCleanup, finalPath, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(previousManagedToCleanup); } catch { }
        }

        RaiseChanged(BackgroundChangeKind.Image | BackgroundChangeKind.PanelOpacity | BackgroundChangeKind.BrokenState);
        return (true, null);
    }

    public bool UpdateDisplaySettings(
        double? imageOpacity = null,
        double? scrimOpacity = null,
        double? panelOpacity = null,
        int? blurRadius = null,
        string? stretchKey = null,
        bool persist = true,
        bool asyncBlur = false)
    {
        var nextImageOpacity = ImageOpacity;
        var nextScrimOpacity = ScrimOpacity;
        var nextPanelOpacity = PanelOpacity;
        var nextBlurRadius = BlurRadius;
        var nextStretchKey = StretchKey;

        var changeKind = BackgroundChangeKind.None;

        if (imageOpacity.HasValue && double.IsFinite(imageOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(imageOpacity.Value, 2), 0.10, 1.00);
            if (Math.Abs(ImageOpacity - clamped) > 0.001)
            {
                nextImageOpacity = clamped;
                changeKind |= BackgroundChangeKind.ImageOpacity;
            }
        }

        if (scrimOpacity.HasValue && double.IsFinite(scrimOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(scrimOpacity.Value, 2), 0.00, 0.85);
            if (Math.Abs(ScrimOpacity - clamped) > 0.001)
            {
                nextScrimOpacity = clamped;
                changeKind |= BackgroundChangeKind.ScrimOpacity;
            }
        }

        if (panelOpacity.HasValue && double.IsFinite(panelOpacity.Value))
        {
            var clamped = Math.Clamp(Math.Round(panelOpacity.Value, 2), MinPanelOpacity, 1.00);
            if (Math.Abs(PanelOpacity - clamped) > 0.001)
            {
                nextPanelOpacity = clamped;
                changeKind |= BackgroundChangeKind.PanelOpacity;
            }
        }

        if (blurRadius.HasValue)
        {
            var clamped = Math.Clamp(blurRadius.Value, 0, 24);
            if (BlurRadius != clamped)
            {
                nextBlurRadius = clamped;
                changeKind |= BackgroundChangeKind.BlurRadius;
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
                nextStretchKey = normalizedStretch;
                changeKind |= BackgroundChangeKind.Stretch;
            }
        }

        if (changeKind == BackgroundChangeKind.None)
        {
            return true;
        }

        // 若变更模糊半径，先校验/准备内存基图；同步路径中如重载失败则直接拒绝，不留下半更新状态（R-05）
        var blurChanged = (changeKind & BackgroundChangeKind.BlurRadius) != 0;
        BitmapSource? syncUpdatedBitmap = null;
        var scheduleAsyncBlur = false;

        if (blurChanged && HasBackground)
        {
            if (_sharpSource is null || _blurBaseSource is null)
            {
                if (string.IsNullOrWhiteSpace(ImagePath)
                    || !TryLoadDualBases(ImagePath, out var sharp, out var blurBase, out _)
                    || sharp is null
                    || blurBase is null)
                {
                    return false;
                }

                _sharpSource = sharp;
                _blurBaseSource = blurBase;
            }

            if (nextBlurRadius <= 0)
            {
                syncUpdatedBitmap = _sharpSource;
            }
            else if (asyncBlur)
            {
                scheduleAsyncBlur = true;
            }
            else
            {
                syncUpdatedBitmap = ApplySeparableBoxBlur(_blurBaseSource, nextBlurRadius);
            }
        }

        // 记录旧值以便持久化失败时原子回滚（R-05）
        var prevImageOpacity = ImageOpacity;
        var prevScrimOpacity = ScrimOpacity;
        var prevPanelOpacity = PanelOpacity;
        var prevBlurRadius = BlurRadius;
        var prevStretchKey = StretchKey;
        var prevImageSource = ImageSource;

        ImageOpacity = nextImageOpacity;
        ScrimOpacity = nextScrimOpacity;
        PanelOpacity = nextPanelOpacity;
        BlurRadius = nextBlurRadius;
        StretchKey = nextStretchKey;

        if (blurChanged && syncUpdatedBitmap is not null)
        {
            Interlocked.Increment(ref _blurVersion);
            ImageSource = syncUpdatedBitmap;
            changeKind |= BackgroundChangeKind.Image;
        }

        if (persist && !PersistCurrent())
        {
            ImageOpacity = prevImageOpacity;
            ScrimOpacity = prevScrimOpacity;
            PanelOpacity = prevPanelOpacity;
            BlurRadius = prevBlurRadius;
            StretchKey = prevStretchKey;
            ImageSource = prevImageSource;
            return false;
        }

        if ((changeKind & BackgroundChangeKind.PanelOpacity) != 0)
        {
            RefreshTranslucentSurfaceSlot();
        }

        if (scheduleAsyncBlur && _blurBaseSource is not null)
        {
            ScheduleBackgroundBlur(_blurBaseSource, nextBlurRadius);
        }

        RaiseChanged(changeKind);
        return true;
    }

    private void ScheduleBackgroundBlur(BitmapSource blurBase, int targetRadius)
    {
        var version = Interlocked.Increment(ref _blurVersion);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        var task = Task.Run(() =>
        {
            var blurred = ApplySeparableBoxBlur(blurBase, targetRadius);
            if (version != Volatile.Read(ref _blurVersion))
            {
                return;
            }

            void ApplyOnUi()
            {
                if (version != Volatile.Read(ref _blurVersion) || !HasBackground || BlurRadius != targetRadius)
                {
                    return;
                }

                ImageSource = blurred;
                RaiseChanged(BackgroundChangeKind.Image);
            }

            if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                if (dispatcher.CheckAccess())
                {
                    ApplyOnUi();
                }
                else
                {
                    dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ApplyOnUi));
                }
            }
            else
            {
                ApplyOnUi();
            }
        });

        Volatile.Write(ref _pendingBlurTask, task);
    }

    public bool ResetDisplaySettings(bool persist = true)
    {
        return UpdateDisplaySettings(
            imageOpacity: 0.55,
            scrimOpacity: 0.40,
            panelOpacity: 0.86,
            blurRadius: 0,
            stretchKey: "UniformToFill",
            persist: persist,
            asyncBlur: false);
    }

    public bool ClearBackground(bool persist = true)
    {
        var oldManaged = IsInsideManagedDirectory(ImagePath) ? ImagePath : null;
        var prevPath = ImagePath;
        var prevSharp = _sharpSource;
        var prevBlurBase = _blurBaseSource;
        var prevImageSource = ImageSource;
        var prevBroken = HasBrokenSavedBackground;
        var prevBrokenErr = BrokenSavedBackgroundError;

        Interlocked.Increment(ref _blurVersion);
        ImagePath = string.Empty;
        _sharpSource = null;
        _blurBaseSource = null;
        ImageSource = null;
        HasBrokenSavedBackground = false;
        BrokenSavedBackgroundError = string.Empty;

        if (persist && !PersistCurrent())
        {
            ImagePath = prevPath;
            _sharpSource = prevSharp;
            _blurBaseSource = prevBlurBase;
            ImageSource = prevImageSource;
            HasBrokenSavedBackground = prevBroken;
            BrokenSavedBackgroundError = prevBrokenErr;
            RefreshTranslucentSurfaceSlot();
            return false;
        }

        RefreshTranslucentSurfaceSlot();

        if (!string.IsNullOrWhiteSpace(oldManaged))
        {
            try { if (File.Exists(oldManaged)) File.Delete(oldManaged); } catch { }
        }

        RaiseChanged(BackgroundChangeKind.Image | BackgroundChangeKind.PanelOpacity | BackgroundChangeKind.BrokenState);
        return true;
    }

    /// <summary>
    /// 依据当前活动主题的 <c>Color.Surface.*</c> 原色，动态刷新槽位 5 的半透明表面画刷。
    /// - 无自定义背景时保持空词典，确保零开销且保留各主题原生效果（如 Glass 原生通透）；
    /// - 有自定义背景时直接按用户设定的 <see cref="PanelOpacity"/> 控制全部 16 套主题（含 Glass）表面不透明度，100% 即真正不透明（R-03）。
    /// </summary>
    public void RefreshTranslucentSurfaceSlot()
    {
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        if (app.Dispatcher is not null && !app.Dispatcher.CheckAccess())
        {
            if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            {
                app.Dispatcher.Invoke(RefreshTranslucentSurfaceSlotCore);
            }

            return;
        }

        RefreshTranslucentSurfaceSlotCore();
    }

    private void RefreshTranslucentSurfaceSlotCore()
    {
        var app = System.Windows.Application.Current;
        if (app is null || app.Resources.MergedDictionaries.Count <= BackgroundSurfaceSlot)
        {
            return;
        }

        if (!HasBackground)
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

        var isOpaque = PanelOpacity >= 0.999;
        var sunkenAlpha = isOpaque ? 1.0 : Math.Clamp(PanelOpacity * 0.92, 0.58, 0.99);
        var raisedAlpha = isOpaque ? 1.0 : Math.Clamp(PanelOpacity, MinPanelOpacity, 0.99);
        var overlayAlpha = isOpaque ? 1.0 : Math.Clamp(PanelOpacity + 0.06, 0.72, 0.99);

        var overlayDict = new ResourceDictionary();
        AddSurfaceBrushWithAlpha(overlayDict, tokenDict, "Color.Surface.Sunken", "Brush.Surface.Sunken", sunkenAlpha);
        AddSurfaceBrushWithAlpha(overlayDict, tokenDict, "Color.Surface.Raised", "Brush.Surface.Raised", raisedAlpha);
        AddSurfaceBrushWithAlpha(overlayDict, tokenDict, "Color.Surface.Overlay", "Brush.Surface.Overlay", overlayAlpha);

        app.Resources.MergedDictionaries[BackgroundSurfaceSlot] = overlayDict;
    }

    private static void AddSurfaceBrushWithAlpha(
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
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(targetAlpha, baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        target[brushKey] = brush;
    }

    public bool PersistCurrent()
    {
        var existing = _preferencesStore.Load();
        return _preferencesStore.Save(existing with
        {
            BackgroundImagePath = ToPersistedPath(ImagePath),
            BackgroundOpacity = ImageOpacity,
            BackgroundScrimOpacity = ScrimOpacity,
            BackgroundPanelOpacity = PanelOpacity,
            BackgroundBlurRadius = BlurRadius,
            BackgroundStretch = StretchKey,
        });
    }

    /// <summary>
    /// 托管目录内副本仅落盘相对路径 <c>backgrounds/&lt;file&gt;</c>（便携目录换盘符迁移无缝生效，R-07）。
    /// </summary>
    internal string ToPersistedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        if (IsInsideManagedDirectory(path))
        {
            var fileName = Path.GetFileName(path);
            return string.IsNullOrWhiteSpace(fileName) ? string.Empty : $"backgrounds/{fileName}";
        }

        return Path.GetFullPath(path);
    }

    /// <summary>
    /// 将持久化的相对路径或旧版绝对路径解析为实际可读文件；兼容便携版迁移并严防目录穿越（R-07）。
    /// </summary>
    internal string? TryResolvePersistedPath(string? persistedPath)
    {
        if (string.IsNullOrWhiteSpace(persistedPath))
        {
            return null;
        }

        var trimmed = persistedPath.Trim();

        // 1) 标准相对路径（backgrounds/<file>）
        if (!Path.IsPathRooted(trimmed))
        {
            var normalizedRel = trimmed.Replace('\\', '/').TrimStart('/');
            if (normalizedRel.StartsWith("backgrounds/", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = normalizedRel["backgrounds/".Length..];
                return TryResolveInsideManagedDirectory(fileName);
            }

            return null;
        }

        // 2) 既有绝对路径存在则直接使用
        try
        {
            var full = Path.GetFullPath(trimmed);
            if (File.Exists(full))
            {
                return full;
            }
        }
        catch
        {
            return null;
        }

        // 3) 便携版迁移兼容：旧绝对路径失效时，若文件名安全且在当前托管目录存在同名文件，则自动恢复
        var legacyFileName = Path.GetFileName(trimmed);
        return TryResolveInsideManagedDirectory(legacyFileName);
    }

    private string? TryResolveInsideManagedDirectory(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.Contains('/', StringComparison.Ordinal)
            || fileName.Contains('\\', StringComparison.Ordinal)
            || fileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext) || !SupportedExtensions.Contains(ext))
        {
            return null;
        }

        try
        {
            var candidate = Path.GetFullPath(Path.Combine(_managedDirectory, fileName));
            if (!IsInsideManagedDirectory(candidate))
            {
                return null;
            }

            if (File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        catch
        {
        }

        return null;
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

    private void RaiseChanged(BackgroundChangeKind kind)
    {
        BackgroundStateChanged?.Invoke(kind);
        BackgroundChanged?.Invoke();
    }

    public static Stretch ParseStretch(string? key) =>
        key?.Trim().ToLowerInvariant() switch
        {
            "uniform" => Stretch.Uniform,
            "fill" => Stretch.Fill,
            _ => Stretch.UniformToFill,
        };

    /// <summary>
    /// 只缩不放的等比目标尺寸计算（R-01）：同时约束最大宽与最大高，小图保持原尺寸 1:1 解码。
    /// </summary>
    internal static (int TargetWidth, int TargetHeight, bool NeedsResize) ComputeShrinkOnlyTargetSize(
        int sourceWidth,
        int sourceHeight,
        int maxWidth,
        int maxHeight)
    {
        var scaleW = (double)maxWidth / sourceWidth;
        var scaleH = (double)maxHeight / sourceHeight;
        var scale = Math.Min(1.0, Math.Min(scaleW, scaleH));
        if (scale >= 1.0)
        {
            return (sourceWidth, sourceHeight, false);
        }

        var targetW = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        var targetH = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        return (targetW, targetH, true);
    }

    internal static (bool Valid, int PixelWidth, int PixelHeight, string? Error) InspectAndValidateImageFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return (false, 0, 0, "找不到选定的背景图片文件。");
        }

        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext) || !SupportedExtensions.Contains(ext))
        {
            return (false, 0, 0, $"不支持的图片格式（{ext}），请选择 PNG / JPG / WEBP / BMP 图片。");
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
        }
        catch (Exception ex)
        {
            return (false, 0, 0, $"无法访问图片文件：{ex.Message}");
        }

        if (fi.Length <= 0)
        {
            return (false, 0, 0, "选定的图片文件为空。");
        }

        if (fi.Length > MaxImageFileBytes)
        {
            return (false, 0, 0, $"图片体积超过 {MaxImageFileBytes / 1024 / 1024} MB 安全上限，请压缩后再选择。");
        }

        try
        {
            using var stream = new FileStream(
                Path.GetFullPath(path),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
            {
                return (false, 0, 0, "图片不包含有效图像帧。");
            }

            var frame = decoder.Frames[0];
            var w = frame.PixelWidth;
            var h = frame.PixelHeight;
            if (w <= 0 || h <= 0)
            {
                return (false, 0, 0, "图片尺寸无效。");
            }

            if (w > MaxSourceDimension || h > MaxSourceDimension)
            {
                return (false, 0, 0, $"图片单边像素（{w}×{h}）超过 {MaxSourceDimension} px 安全上限，请裁剪或缩放后再选择。");
            }

            var totalPixels = (long)w * h;
            if (totalPixels > MaxSourcePixels)
            {
                return (false, 0, 0, $"图片像素总数（{totalPixels / 1_000_000.0:F1} MP）超过 {MaxSourcePixels / 1_000_000} MP 安全上限，请压缩后再选择。");
            }

            var aspect = Math.Max(w, h) / (double)Math.Min(w, h);
            if (aspect > MaxAspectRatio)
            {
                return (false, 0, 0, $"图片宽高比过于极端（{w}×{h}，比例 {aspect:F1}:1 > {MaxAspectRatio:F0}:1），已拦截以防异常内存放大。");
            }

            return (true, w, h, null);
        }
        catch
        {
            return (false, 0, 0, "图片解码失败（文件可能已损坏、非有效图像，或当前系统缺少对应 WIC 编解码器）。");
        }
    }

    private static BitmapSource? DecodeStreamShrinkOnly(string fullPath, int srcWidth, int srcHeight, int maxWidth, int maxHeight)
    {
        var (targetW, targetH, needsResize) = ComputeShrinkOnlyTargetSize(srcWidth, srcHeight, maxWidth, maxHeight);
        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (needsResize)
        {
            bmp.DecodePixelWidth = targetW;
            bmp.DecodePixelHeight = targetH;
        }

        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    internal static bool TryLoadDualBases(
        string path,
        out BitmapSource? sharp,
        out BitmapSource? blurBase,
        out string? error)
    {
        sharp = null;
        blurBase = null;

        var inspection = InspectAndValidateImageFile(path);
        if (!inspection.Valid)
        {
            error = inspection.Error;
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            sharp = DecodeStreamShrinkOnly(fullPath, inspection.PixelWidth, inspection.PixelHeight, MaxSharpDecodeWidth, MaxSharpDecodeHeight);
            if (sharp is null)
            {
                error = "图片解码失败。";
                return false;
            }

            if (sharp.PixelWidth <= MaxBlurWorkingWidth && sharp.PixelHeight <= MaxBlurWorkingHeight)
            {
                blurBase = sharp;
            }
            else
            {
                blurBase = DecodeStreamShrinkOnly(fullPath, inspection.PixelWidth, inspection.PixelHeight, MaxBlurWorkingWidth, MaxBlurWorkingHeight) ?? sharp;
            }

            error = null;
            return true;
        }
        catch
        {
            sharp = null;
            blurBase = null;
            error = "图片解码失败（文件可能已损坏或不是有效图像）。";
            return false;
        }
    }

    internal static BitmapSource? TryLoadFrozenBitmap(string path, int blurRadius)
    {
        if (!TryLoadDualBases(path, out var sharp, out var blurBase, out _)
            || sharp is null
            || blurBase is null)
        {
            return null;
        }

        if (blurRadius <= 0)
        {
            return sharp;
        }

        return ApplySeparableBoxBlur(blurBase, Math.Clamp(blurRadius, 1, 24));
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
