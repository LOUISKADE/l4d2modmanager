using System.Reflection;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// 应用完整版本号单一事实来源（直接从程序集元数据读取，由 <c>Directory.Build.props</c> 统一驱动，绝不硬编码）。
/// </summary>
public static class AppVersionInfo
{
    private static readonly Lazy<string> FullVersionLazy = new(ResolveFullVersion);

    /// <summary>完整语义化版本号，例如 <c>3.5.0</c>。</summary>
    public static string FullVersion => FullVersionLazy.Value;

    /// <summary>带前缀的展示版本号，例如 <c>v3.5.0</c>。</summary>
    public static string DisplayTag => $"v{FullVersion}";

    internal static string NormalizeVersionString(string? informationalVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var raw = informationalVersion.Trim();
            var plusIdx = raw.IndexOf('+', StringComparison.Ordinal);
            if (plusIdx > 0)
            {
                raw = raw[..plusIdx].Trim();
            }

            if (raw.StartsWith('v') || raw.StartsWith('V'))
            {
                raw = raw[1..].Trim();
            }

            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }
        }

        if (assemblyVersion is not null)
        {
            var major = Math.Max(0, assemblyVersion.Major);
            var minor = Math.Max(0, assemblyVersion.Minor);
            var build = Math.Max(0, assemblyVersion.Build);
            return $"{major}.{minor}.{build}";
        }

        return "0.0.0";
    }

    private static string ResolveFullVersion()
    {
        var asm = typeof(AppVersionInfo).Assembly;
        var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return NormalizeVersionString(infoAttr, asm.GetName().Version);
    }
}
