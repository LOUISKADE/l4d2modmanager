using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// v3.0 界面外观偏好（主题与缩略图预览模式）。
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
    string BackgroundStretch = "UniformToFill");

/// <summary>
/// 本地界面偏好读写服务（复用 <see cref="AppDataPaths.AtomicWriteWithBackup"/> 与 <see cref="AppDataPaths.LoadJsonWithBackupFallback{T}"/>）。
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
                json => JsonSerializer.Deserialize<UiPreferences>(json, JsonOptions));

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
            AppDataPaths.AtomicWriteWithBackup(ResolvedFilePath, json, maxRollingBackups: 3);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static UiPreferences Normalize(UiPreferences prefs)
    {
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
            ? Math.Clamp(Math.Round(prefs.BackgroundPanelOpacity, 2), 0.55, 1.00)
            : 0.86;
        var bgBlur = Math.Clamp(prefs.BackgroundBlurRadius, 0, 24);
        var bgStretch = prefs.BackgroundStretch?.Trim().ToLowerInvariant() switch
        {
            "uniform" => "Uniform",
            "fill" => "Fill",
            _ => "UniformToFill",
        };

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
            bgStretch);
    }
}
