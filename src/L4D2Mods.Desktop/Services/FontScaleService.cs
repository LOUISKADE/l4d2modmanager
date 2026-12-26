using System.Windows;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.5 运行时全局自定义字体缩放引擎（与 <see cref="DpiService"/> 同构）：
/// 在固定槽位 <see cref="App.MetricsSlot"/>（槽位 0，<c>Themes/Metrics.xaml</c>）上原位刷新
/// 全部 6 级 <c>FontSize.*</c> 整数排印令牌以及联动行高/标题栏高度（<c>Size.RowLibrary</c> / <c>Size.TitleBar</c>），
/// 保持 7 槽位字典结构不变量零变动、零内存泄漏，全树 <c>DynamicResource</c> 实时零闪烁生效并持久化。
/// </summary>
public sealed class FontScaleService
{
    public const int MinPercent = 85;
    public const int MaxPercent = 140;
    public const int DefaultPercent = 100;
    public const int StepPercent = 5;

    public const double BaseCaption = 11.0;
    public const double BaseBodyS = 12.0;
    public const double BaseBody = 13.0;
    public const double BaseTitleS = 15.0;
    public const double BaseTitle = 20.0;
    public const double BaseDisplay = 28.0;
    public const double BaseRowLibrary = 48.0;
    public const double BaseTitleBar = 40.0;

    private readonly UiPreferencesStore _preferencesStore;

    public FontScaleService(UiPreferencesStore? preferencesStore = null)
    {
        _preferencesStore = preferencesStore ?? new UiPreferencesStore();
        CurrentPercent = NormalizePercent(_preferencesStore.Load().FontScalePercent);
    }

    public int CurrentPercent { get; private set; }

    public double CurrentScale => CurrentPercent / 100.0;

    public event Action<int>? FontScaleChanged;

    public static int NormalizePercent(int percent)
    {
        if (percent <= 0)
        {
            return DefaultPercent;
        }

        var clamped = Math.Clamp(percent, MinPercent, MaxPercent);
        return (int)Math.Round(clamped / (double)StepPercent) * StepPercent;
    }

    public static FontScaleMetrics ComputeMetrics(int percent)
    {
        var normalized = NormalizePercent(percent);
        var scale = normalized / 100.0;

        // 整数像素取整，确保 100%/125%/150% DPI 下 Display 文本排版锐利且层级严格单调递增
        var caption = Math.Clamp(Math.Round(BaseCaption * scale), 9.0, 18.0);
        var bodyS = Math.Max(caption + 1.0, Math.Round(BaseBodyS * scale));
        var body = Math.Max(bodyS + 1.0, Math.Round(BaseBody * scale));
        var titleS = Math.Max(body + 2.0, Math.Round(BaseTitleS * scale));
        var title = Math.Max(titleS + 4.0, Math.Round(BaseTitle * scale));
        var display = Math.Max(title + 6.0, Math.Round(BaseDisplay * scale));

        // 放大字体时同步放宽列表行最小高度与标题栏高度，避免大字号纵向裁切；缩小时保持舒适点击热区
        var rowLibrary = Math.Round(BaseRowLibrary * Math.Max(1.0, scale));
        var titleBar = Math.Round(BaseTitleBar * Math.Clamp(scale, 1.0, 1.25));

        return new FontScaleMetrics(normalized, caption, bodyS, body, titleS, title, display, rowLibrary, titleBar);
    }

    public void ApplySavedFontScale(ResourceDictionary? targetResources = null)
    {
        var saved = _preferencesStore.Load();
        Apply(saved.FontScalePercent, persist: false, targetResources: targetResources);
    }

    public void Apply(int percent, bool persist = true, ResourceDictionary? targetResources = null)
    {
        var metrics = ComputeMetrics(percent);
        var app = System.Windows.Application.Current;

        void ApplyToDictionary()
        {
            var root = targetResources ?? app?.Resources;
            if (root is null)
            {
                return;
            }

            var target = root.MergedDictionaries.Count > App.MetricsSlot
                ? root.MergedDictionaries[App.MetricsSlot]
                : root;

            WriteMetrics(target, metrics);
        }

        if (targetResources is not null || app is null || app.Dispatcher is null || app.Dispatcher.CheckAccess())
        {
            ApplyToDictionary();
        }
        else if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
        {
            app.Dispatcher.Invoke(ApplyToDictionary);
        }

        CurrentPercent = metrics.Percent;

        if (persist)
        {
            var current = _preferencesStore.Load();
            if (current.FontScalePercent != metrics.Percent)
            {
                _preferencesStore.Save(current with { FontScalePercent = metrics.Percent });
            }
        }

        FontScaleChanged?.Invoke(metrics.Percent);
    }

    public int StepBy(int deltaPercent, bool persist = true)
    {
        var next = NormalizePercent(CurrentPercent + deltaPercent);
        Apply(next, persist: persist);
        return next;
    }

    public void Reset(bool persist = true) => Apply(DefaultPercent, persist: persist);

    private static void WriteMetrics(ResourceDictionary target, FontScaleMetrics m)
    {
        Set("FontSize.Caption", m.Caption);
        Set("FontSize.BodyS", m.BodyS);
        Set("FontSize.Body", m.Body);
        Set("FontSize.TitleS", m.TitleS);
        Set("FontSize.Title", m.Title);
        Set("FontSize.Display", m.Display);
        Set("Size.RowLibrary", m.RowLibrary);
        Set("Size.TitleBar", m.TitleBar);

        void Set(string key, double value)
        {
            if (target[key] is not double current || current != value) target[key] = value;
        }
    }
}

public sealed record FontScaleMetrics(
    int Percent,
    double Caption,
    double BodyS,
    double Body,
    double TitleS,
    double Title,
    double Display,
    double RowLibrary,
    double TitleBar);
