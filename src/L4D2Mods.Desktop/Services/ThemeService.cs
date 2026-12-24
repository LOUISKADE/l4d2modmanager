using System.Windows;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 运行时主题热切换服务（ADR D3 / §4.7）：
/// 原位替换 <c>Application.Current.Resources.MergedDictionaries[TokenSlot]</c>（固定槽位 2），
/// 不订阅任何事件、不持有旧词典强引用，保证反复切换 50+ 次零泄漏且全树 <c>DynamicResource</c> 即时刷新。
/// </summary>
public sealed class ThemeService
{
    public const int TokenSlot = 2;
    public const string SafehouseTheme = "Safehouse";
    public const string CedaTheme = "Ceda";

    private readonly UiPreferencesStore _preferencesStore;

    public ThemeService(UiPreferencesStore? preferencesStore = null)
    {
        _preferencesStore = preferencesStore ?? new UiPreferencesStore();
        CurrentTheme = NormalizeThemeName(_preferencesStore.Load().Theme);
    }

    public string CurrentTheme { get; private set; }

    public ThemePresetInfo CurrentPreset => ThemeCatalog.GetOrDefault(CurrentTheme);

    public static IReadOnlyList<ThemePresetInfo> AllPresets => ThemeCatalog.All;

    public event Action<string>? ThemeChanged;

    public static string NormalizeThemeName(string? name) =>
        ThemeCatalog.Normalize(name);

    public static Uri BuildTokenDictionaryUri(string themeName)
    {
        var normalized = NormalizeThemeName(themeName);
        return new Uri($"pack://application:,,,/L4D2Mods.Desktop;component/Themes/Tokens.{normalized}.xaml", UriKind.Absolute);
    }

    public void ApplySavedTheme()
    {
        var saved = _preferencesStore.Load();
        Apply(saved.Theme, persist: false);
    }

    public void Apply(string themeName, bool persist = true)
    {
        var normalized = NormalizeThemeName(themeName);
        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            void ApplyDictionary()
            {
                if (app.Resources.MergedDictionaries.Count > TokenSlot)
                {
                    var nextDict = new ResourceDictionary
                    {
                        Source = BuildTokenDictionaryUri(normalized),
                    };
                    app.Resources.MergedDictionaries[TokenSlot] = nextDict;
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

        CurrentTheme = normalized;

        if (persist)
        {
            var current = _preferencesStore.Load();
            if (!string.Equals(current.Theme, normalized, StringComparison.Ordinal))
            {
                _preferencesStore.Save(current with { Theme = normalized });
            }
        }

        ThemeChanged?.Invoke(normalized);
    }

    public string ToggleTheme(bool persist = true)
    {
        var next = string.Equals(CurrentTheme, SafehouseTheme, StringComparison.Ordinal)
            ? CedaTheme
            : SafehouseTheme;
        Apply(next, persist);
        return next;
    }
}
