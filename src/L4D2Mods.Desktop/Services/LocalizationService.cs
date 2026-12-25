using System.Globalization;
using System.Windows;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.4 运行时中英双语热切换服务（与 ThemeService 同构）：
/// 原位替换 <c>Application.Current.Resources.MergedDictionaries[LanguageSlot]</c>（固定槽位 6），
/// 全树 <c>DynamicResource Str.*</c> 零闪烁即时刷新，零泄漏，并自动持久化至 <c>ui_preferences.json</c>。
/// </summary>
public sealed class LocalizationService
{
    public const int LanguageSlot = 6;
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";

    private readonly UiPreferencesStore _preferencesStore;

    public LocalizationService(UiPreferencesStore? preferencesStore = null)
    {
        _preferencesStore = preferencesStore ?? new UiPreferencesStore();
        CurrentLanguage = NormalizeLanguage(_preferencesStore.Load().Language);
    }

    public string CurrentLanguage { get; private set; }

    public bool IsEnglish => string.Equals(CurrentLanguage, EnUs, StringComparison.OrdinalIgnoreCase);

    public event Action<string>? LanguageChanged;

    public static string NormalizeLanguage(string? code)
    {
        var trimmed = code?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return ZhCn;
        }

        return trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? EnUs : ZhCn;
    }

    public static Uri BuildLanguageDictionaryUri(string language)
    {
        var normalized = NormalizeLanguage(language);
        return new Uri($"pack://application:,,,/L4D2Mods.Desktop;component/Themes/Strings.{normalized}.xaml", UriKind.Absolute);
    }

    public void ApplySavedLanguage()
    {
        var saved = _preferencesStore.Load();
        Apply(saved.Language, persist: false);
    }

    public void Apply(string language, bool persist = true)
    {
        var normalized = NormalizeLanguage(language);
        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            void ApplyDictionary()
            {
                if (app.Resources.MergedDictionaries.Count > LanguageSlot)
                {
                    var nextDict = new ResourceDictionary
                    {
                        Source = BuildLanguageDictionaryUri(normalized),
                    };
                    app.Resources.MergedDictionaries[LanguageSlot] = nextDict;
                }
            }

            if (app.Dispatcher is null || app.Dispatcher.CheckAccess())
            {
                ApplyDictionary();
            }
            else if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            {
                app.Dispatcher.Invoke(ApplyDictionary);
            }
        }

        CurrentLanguage = normalized;
        Loc.CurrentLanguage = normalized;

        if (persist)
        {
            var current = _preferencesStore.Load();
            if (!string.Equals(current.Language, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _preferencesStore.Save(current with { Language = normalized });
            }
        }

        LanguageChanged?.Invoke(normalized);
    }

    public string ToggleLanguage(bool persist = true)
    {
        var next = IsEnglish ? ZhCn : EnUs;
        Apply(next, persist);
        return next;
    }
}

/// <summary>轻量 C# 双语字符串查找器（优先查当前 WPF 语言槽位，无 Application 时走内置双语兜底表）。</summary>
public static class Loc
{
    public static string CurrentLanguage { get; internal set; } = LocalizationService.ZhCn;

    public static bool IsEnglish => string.Equals(CurrentLanguage, LocalizationService.EnUs, StringComparison.OrdinalIgnoreCase);

    /// <summary>中英双语快捷择词（适合 ViewModel 计算属性、Toast、弹窗与诊断提示）。</summary>
    public static string Pick(string zh, string en) => IsEnglish ? en : zh;

    public static string Get(string key, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return fallback ?? string.Empty;
        }

        try
        {
            var app = System.Windows.Application.Current;
            if (app is not null && app.Resources.Contains(key) && app.Resources[key] is string s)
            {
                return s;
            }
        }
        catch
        {
            // 非 STA 或无 Application 上下文时走内置兜底表
        }

        if (FallbackTable.TryGetValue(key, out var pair))
        {
            return IsEnglish ? pair.En : pair.Zh;
        }

        return fallback ?? key;
    }

    public static string Format(string key, params object[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch
        {
            return template;
        }
    }

    private static readonly Dictionary<string, (string Zh, string En)> FallbackTable = new(StringComparer.Ordinal)
    {
        ["Status.GameNotRunning"] = ("游戏未运行", "Game Not Running"),
        ["Status.GameRunning"] = ("L4D2 运行中", "L4D2 Running"),
        ["Status.GameRunningMonitoring"] = ("L4D2 运行中 · 监控中", "L4D2 Running · Monitoring"),
        ["Status.GameRunningMem"] = ("L4D2 运行中 · 内存 {0:F2} GB", "L4D2 Running · RAM {0:F2} GB"),
        ["Status.GameRunningHighMem"] = ("L4D2 运行中 · 内存偏高 {0:F2} GB（接近 32 位上限）", "L4D2 Running · High RAM {0:F2} GB (Near 32-bit Limit)"),
        ["Status.ZombiePidsIgnored"] = ("已自动忽略 {0} 个已退出但句柄未回收的僵尸 left4dead2.exe (PID: {1})", "Ignored {0} exited zombie left4dead2.exe PID(s): {1}"),
    };
}
