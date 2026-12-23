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
    string CustomLaunchArguments = "");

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
        var theme = string.Equals(prefs.Theme?.Trim(), ThemeService.CedaTheme, StringComparison.OrdinalIgnoreCase)
            ? ThemeService.CedaTheme
            : ThemeService.SafehouseTheme;

        var previewMode = prefs.PreviewMode?.Trim().ToLowerInvariant() switch
        {
            "color" => "Color",
            "privacy" => "Privacy",
            _ => "Soft",
        };

        return new UiPreferences(
            theme,
            previewMode,
            prefs.LaunchSkipIntro,
            prefs.LaunchEnableConsole,
            prefs.LaunchHighPriority,
            prefs.LaunchLowViolence,
            prefs.LaunchInDebugMode,
            (prefs.CustomLaunchArguments ?? string.Empty).Trim());
    }
}
