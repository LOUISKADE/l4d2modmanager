using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 界面外观偏好（主题、预览图模式、启动参数与跨主题自定义背景）。
/// 通过 <see cref="AppDataPaths"/> 落盘至 <c>ui_preferences.json</c>，自动跟随便携模式与隔离数据目录。
/// </summary>
public sealed record UiPreferences(
    string Theme = "Safehouse",
    string PreviewMode = "Soft",
    bool LaunchSkipIntro = true,
    bool LaunchEnableConsole = false,
    bool LaunchHighPriority = false,
    bool LaunchLowViolence = false,
    bool LaunchInDebugMode = false,
    string CustomLaunchArguments = "",
    string BackgroundImagePath = "",
    double BackgroundOpacity = 0.55,
    double BackgroundScrimOpacity = 0.40,
    double BackgroundPanelOpacity = 0.86,
    int BackgroundBlurRadius = 0,
    string BackgroundStretch = "UniformToFill",
    string Language = "zh-CN",
    int FontScalePercent = FontScaleService.DefaultPercent,
    bool AutoSyncWorkshop = false);

/// <summary>
/// 本地界面偏好读写服务（复用 <see cref="AppDataPaths.AtomicWriteWithBackup"/> 与 <see cref="AppDataPaths.LoadJsonWithBackupFallback{T}"/>）。
/// 单个数值字段异常（例如手改超限浮点数 <c>1e400</c>）仅回退该字段默认值，保留同文件内其余有效偏好；语法损坏仍触发 <c>.bak</c> 备份恢复。
/// </summary>
public sealed class UiPreferencesStore
{
    public const string FileName = "ui_preferences.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string? _explicitFilePath;

    public UiPreferencesStore(string? filePath = null)
    {
        _explicitFilePath = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
    }

    public string ResolvedFilePath => _explicitFilePath ?? AppDataPaths.FilePath(FileName);

    public UiPreferences Load()
    {
        try
        {
            var result = AppDataPaths.LoadJsonWithBackupFallback(
                ResolvedFilePath,
                DeserializeTolerant);

            if (result.Value is not null)
            {
                return Normalize(result.Value);
            }
        }
        catch
        {
            // 偏好文件读取失败时优雅回退默认值，绝不阻塞启动
        }

        return new UiPreferences();
    }

    public bool Save(UiPreferences prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        var normalized = Normalize(prefs);
        try
        {
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            AppDataPaths.AtomicWriteWithBackup(ResolvedFilePath, json, maxRollingBackups: 3,
                validateExisting: text => DeserializeTolerant(text) is not null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static UiPreferences? DeserializeTolerant(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<UiPreferences>(json, JsonOptions);
        }
        catch (JsonException)
        {
            // 结构语法错误仍会让 JsonDocument.Parse 抛异常以触发 .bak 备份恢复；
            // 合法 JSON 对象中仅个别字段溢出（如 1e400）或类型错配时，逐字段容错读取保留其余偏好。
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw;
            }

            var root = doc.RootElement;
            var defaults = new UiPreferences();

            return new UiPreferences(
                Theme: ReadString(root, "theme", defaults.Theme),
                PreviewMode: ReadString(root, "previewMode", defaults.PreviewMode),
                LaunchSkipIntro: ReadBool(root, "launchSkipIntro", defaults.LaunchSkipIntro),
                LaunchEnableConsole: ReadBool(root, "launchEnableConsole", defaults.LaunchEnableConsole),
                LaunchHighPriority: ReadBool(root, "launchHighPriority", defaults.LaunchHighPriority),
                LaunchLowViolence: ReadBool(root, "launchLowViolence", defaults.LaunchLowViolence),
                LaunchInDebugMode: ReadBool(root, "launchInDebugMode", defaults.LaunchInDebugMode),
                CustomLaunchArguments: ReadString(root, "customLaunchArguments", defaults.CustomLaunchArguments),
                BackgroundImagePath: ReadString(root, "backgroundImagePath", defaults.BackgroundImagePath),
                BackgroundOpacity: ReadFiniteDouble(root, "backgroundOpacity", defaults.BackgroundOpacity),
                BackgroundScrimOpacity: ReadFiniteDouble(root, "backgroundScrimOpacity", defaults.BackgroundScrimOpacity),
                BackgroundPanelOpacity: ReadFiniteDouble(root, "backgroundPanelOpacity", defaults.BackgroundPanelOpacity),
                BackgroundBlurRadius: ReadInt(root, "backgroundBlurRadius", defaults.BackgroundBlurRadius),
                BackgroundStretch: ReadString(root, "backgroundStretch", defaults.BackgroundStretch),
                Language: ReadString(root, "language", defaults.Language),
                FontScalePercent: ReadInt(root, "fontScalePercent", defaults.FontScalePercent),
                AutoSyncWorkshop: ReadBool(root, "autoSyncWorkshop", defaults.AutoSyncWorkshop));
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadString(JsonElement root, string name, string fallback) =>
        TryGetPropertyCaseInsensitive(root, name, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback)
            : fallback;

    private static bool ReadBool(JsonElement root, string name, bool fallback) =>
        TryGetPropertyCaseInsensitive(root, name, out var el)
        && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : fallback;

    private static double ReadFiniteDouble(JsonElement root, string name, double fallback)
    {
        if (TryGetPropertyCaseInsensitive(root, name, out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetDouble(out var d)
            && double.IsFinite(d))
        {
            return d;
        }

        return fallback;
    }

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (TryGetPropertyCaseInsensitive(root, name, out var el) && el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out var i))
            {
                return i;
            }

            if (el.TryGetDouble(out var d) && double.IsFinite(d))
            {
                return (int)Math.Round(Math.Clamp(d, int.MinValue, int.MaxValue));
            }
        }

        return fallback;
    }

    public static UiPreferences Normalize(UiPreferences prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        var theme = ThemeService.NormalizeThemeName(prefs.Theme);

        var previewMode = prefs.PreviewMode?.Trim().ToLowerInvariant() switch
        {
            "color" => "Color",
            "privacy" => "Privacy",
            _ => "Soft",
        };

        var bgOpacity = double.IsFinite(prefs.BackgroundOpacity)
            ? Math.Clamp(Math.Round(prefs.BackgroundOpacity, 2), 0.10, 1.00)
            : 0.55;
        var bgScrim = double.IsFinite(prefs.BackgroundScrimOpacity)
            ? Math.Clamp(Math.Round(prefs.BackgroundScrimOpacity, 2), 0.00, 0.85)
            : 0.40;
        var bgPanel = double.IsFinite(prefs.BackgroundPanelOpacity)
            ? Math.Clamp(Math.Round(prefs.BackgroundPanelOpacity, 2), CustomBackgroundService.MinPanelOpacity, 1.00)
            : 0.86;
        var bgBlur = Math.Clamp(prefs.BackgroundBlurRadius, 0, 24);
        var bgStretch = prefs.BackgroundStretch?.Trim().ToLowerInvariant() switch
        {
            "uniform" => "Uniform",
            "fill" => "Fill",
            _ => "UniformToFill",
        };

        var language = LocalizationService.NormalizeLanguage(prefs.Language);
        var fontScalePercent = FontScaleService.NormalizePercent(prefs.FontScalePercent);

        return new UiPreferences(
            theme,
            previewMode,
            prefs.LaunchSkipIntro,
            prefs.LaunchEnableConsole,
            prefs.LaunchHighPriority,
            prefs.LaunchLowViolence,
            prefs.LaunchInDebugMode,
            (prefs.CustomLaunchArguments ?? string.Empty).Trim(),
            (prefs.BackgroundImagePath ?? string.Empty).Trim(),
            bgOpacity,
            bgScrim,
            bgPanel,
            bgBlur,
            bgStretch,
            language,
            fontScalePercent,
            prefs.AutoSyncWorkshop);
    }
}
