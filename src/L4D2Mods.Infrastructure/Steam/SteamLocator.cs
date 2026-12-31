using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32;
using L4D2Mods.Core.Environment;

namespace L4D2Mods.Infrastructure.Steam;

/// <summary>
/// 定位 Steam 安装与全部内容库。只读：不写入 Steam 目录，不启动 Steam。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SteamLocator
{
    private readonly List<string> _diagnostics = new();

    public IReadOnlyList<string> Diagnostics => _diagnostics;

    /// <summary>从注册表读取 Steam 根目录。失败返回 null 并记录原因。</summary>
    public string? FindSteamRoot()
    {
        // 1) 当前用户 HKCU\Software\Valve\Steam\SteamPath
        var fromUser = ReadRegistryString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
        if (!string.IsNullOrWhiteSpace(fromUser))
        {
            var normalized = NormalizeSteamRoot(fromUser);
            if (Directory.Exists(normalized))
            {
                _diagnostics.Add($"SteamPath (HKCU) = {normalized}");
                return normalized;
            }

            _diagnostics.Add($"SteamPath (HKCU) 指向不存在的目录: {fromUser}");
        }

        // 2) 机器级 HKLM\SOFTWARE\WOW6432Node\Valve\Steam\InstallPath
        var fromMachine = ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
        if (!string.IsNullOrWhiteSpace(fromMachine))
        {
            var normalized = NormalizeSteamRoot(fromMachine);
            if (Directory.Exists(normalized))
            {
                _diagnostics.Add($"InstallPath (HKLM) = {normalized}");
                return normalized;
            }
        }

        // 3) 常见默认路径兜底（不靠注册表也能工作）
        foreach (var candidate in new[]
                 {
                     @"C:\Program Files (x86)\Steam",
                     @"C:\Program Files\Steam",
                 })
        {
            if (Directory.Exists(candidate))
            {
                _diagnostics.Add($"默认路径兜底 = {candidate}");
                return candidate;
            }
        }

        _diagnostics.Add("未找到 Steam 安装：注册表与默认路径均未命中。");
        return null;
    }

    /// <summary>读取 libraryfolders.vdf，返回全部库根目录（含 Steam 主目录）。</summary>
    public IReadOnlyList<string> FindLibraries(string steamRoot)
    {
        var result = new List<string>();
        steamRoot = NormalizeSteamRoot(steamRoot);
        if (steamRoot.Length == 0)
        {
            _diagnostics.Add("Steam 根目录必须是完整路径。");
            return result;
        }

        var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath))
        {
            _diagnostics.Add($"libraryfolders.vdf 不存在: {vdfPath}");
            result.Add(steamRoot);
            return result;
        }

        try
        {
            using var stream = OpenSteamFile(vdfPath);
            var kv = ValveKeyValue.KVSerializer.Create(ValveKeyValue.KVSerializationFormat.KeyValues1Text);
            var root = kv.Deserialize(stream).Root;
            var container = root.Children.FirstOrDefault(c => c.Key.Equals("libraryfolders", StringComparison.OrdinalIgnoreCase)).Value
                            ?? root;

            foreach (var child in container.Children)
            {
                var node = child.Value;
                // 旧版同层还有 TimeNextStatsReport 等元数据，不能当作目录。
                if (node is null || !uint.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                // 旧版直接存路径，新版放在每个库的 path 字段里。
                var pathNode = node.ValueType == ValveKeyValue.KVValueType.String
                    ? node
                    : node.Children.FirstOrDefault(c => c.Key.Equals("path", StringComparison.OrdinalIgnoreCase)).Value;
                if (pathNode is not null)
                {
                    AddLibrary(result, pathNode.ToString(CultureInfo.InvariantCulture), child.Key);
                }
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Add($"libraryfolders.vdf 解析失败: {ex.GetType().Name}: {ex.Message}");
        }

        // 旧版通常只列附加库。保持显式库的优先顺序，缺少主库时再补入。
        if (!result.Contains(steamRoot, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(steamRoot);
        }

        _diagnostics.Add($"发现 {result.Count} 个 Steam 库。");
        return result;
    }

    /// <summary>
    /// 读取指定库的 appmanifest_550.acf。
    /// 仅返回可以定位 L4D2 的有效清单。无法确认时保留手工选择路径的入口。
    /// </summary>
    public AppManifest? ReadManifest(string libraryRoot)
    {
        libraryRoot = NormalizeSteamRoot(libraryRoot);
        if (libraryRoot.Length == 0)
        {
            _diagnostics.Add("读取游戏清单需要完整的 Steam 库路径。");
            return null;
        }

        var acfPath = Path.Combine(libraryRoot, "steamapps", "appmanifest_550.acf");
        if (!File.Exists(acfPath))
        {
            return null;
        }

        try
        {
            using var stream = OpenSteamFile(acfPath);
            var kv = ValveKeyValue.KVSerializer.Create(ValveKeyValue.KVSerializationFormat.KeyValues1Text);
            var root = kv.Deserialize(stream).Root;
            var state = root.Children.FirstOrDefault(c => c.Key.Equals("AppState", StringComparison.OrdinalIgnoreCase)).Value ?? root;

            string? Get(string name) => state.Children
                .FirstOrDefault(c => c.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Value?.ToString(CultureInfo.InvariantCulture);

            var appId = Get("appid");
            if (appId != "550")
            {
                _diagnostics.Add($"{acfPath} 的 appid 缺失或与 550 不符，已跳过。");
                return null;
            }

            var installDir = Get("installdir");
            if (!AppManifest.IsInstallDirectoryName(installDir))
            {
                _diagnostics.Add($"{acfPath} 的 installdir 缺失或不是单个有效目录名，已跳过。");
                return null;
            }

            var installedDepots = new List<string>();
            var depotsNode = state.Children.FirstOrDefault(c => c.Key.Equals("InstalledDepots", StringComparison.OrdinalIgnoreCase)).Value;
            if (depotsNode is not null)
            {
                installedDepots.AddRange(depotsNode.Children.Select(c => c.Key));
            }

            return new AppManifest
            {
                Path = acfPath,
                AppId = appId,
                InstallDir = installDir,
                BuildId = Get("buildid"),
                StateFlags = Get("StateFlags"),
                LastOwner = Get("LastOwner"),
                SizeOnDisk = long.TryParse(Get("SizeOnDisk"), out var s) ? s : null,
                InstalledDepots = installedDepots,
            };
        }
        catch (Exception ex)
        {
            _diagnostics.Add($"appmanifest_550.acf 解析失败 ({acfPath}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static FileStream OpenSteamFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // VDF 可能保留转义后的 UNC 前缀。普通 UNC、盘符路径和来自用户的路径不能再次反转义。
    internal static string NormalizeLibraryPath(string rawPath) =>
        NormalizeSteamRoot(rawPath.StartsWith(@"\\\\", StringComparison.Ordinal)
            ? rawPath.Replace(@"\\", @"\", StringComparison.Ordinal) : rawPath);

    private void AddLibrary(List<string> result, string rawPath, string sourceKey)
    {
        var normalized = NormalizeLibraryPath(rawPath);
        if (string.IsNullOrWhiteSpace(normalized) || !Directory.Exists(normalized))
        {
            _diagnostics.Add($"库条目 {sourceKey} 指向不存在路径: {rawPath}");
            return;
        }

        if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(normalized);
            _diagnostics.Add($"库 {sourceKey} = {normalized}");
        }
    }

    private static string NormalizeSteamRoot(string path)
    {
        var trimmed = path.Trim().Trim('"').Replace('/', '\\');
        // 不将残缺路径相对管理器当前目录展开；完整路径由系统处理重复分隔符与 UNC。
        if (!Path.IsPathFullyQualified(trimmed)) return string.Empty;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    private static string? ReadRegistryString(RegistryKey hive, string subKey, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 检查指定进程是否真正存活（自动过滤 Windows 已退出但因外部内核句柄泄漏而未回收的僵尸 PID）。
    /// </summary>
    public static bool IsProcessRunning(string processNameWithoutExtension) =>
        L4D2Mods.Infrastructure.Environment.GameProcessDetector.IsProcessAlive(processNameWithoutExtension);

    // Mutation guards require a complete snapshot. A failed enumeration is not permission to write.
    public static bool IsGameConfirmedStopped() =>
        Environment.GameProcessDetector.Probe(Environment.GameProbe.GameProcessName).IsConfirmedStopped;
}

/// <summary>appmanifest_550.acf 的读取结果。</summary>
public sealed record AppManifest
{
    /// <summary>installdir 只能命名 steamapps\common 的直接子目录。排除尾随点或空格产生的路径歧义。</summary>
    public static bool IsInstallDirectoryName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.EndsWith('.') && !name.EndsWith(' ')
        && name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0;

    public required string Path { get; init; }

    public string? AppId { get; init; }

    public required string InstallDir { get; init; }

    public string? BuildId { get; init; }

    public string? StateFlags { get; init; }

    public string? LastOwner { get; init; }

    public long? SizeOnDisk { get; init; }

    public IReadOnlyList<string> InstalledDepots { get; init; } = Array.Empty<string>();
}
