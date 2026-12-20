using System.Runtime.InteropServices;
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
        var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath))
        {
            _diagnostics.Add($"libraryfolders.vdf 不存在: {vdfPath}");
            result.Add(steamRoot);
            return result;
        }

        try
        {
            using var stream = File.OpenRead(vdfPath);
            var kv = ValveKeyValue.KVSerializer.Create(ValveKeyValue.KVSerializationFormat.KeyValues1Text);
            var root = kv.Deserialize(stream).Root;
            var container = root.Children.FirstOrDefault(c => c.Key.Equals("libraryfolders", StringComparison.OrdinalIgnoreCase)).Value
                            ?? root;

            foreach (var child in container.Children)
            {
                var node = child.Value;
                if (node is null)
                {
                    continue;
                }

                // 新格式：数字键 -> { "path" "..." }
                if (node.ValueType == ValveKeyValue.KVValueType.String)
                {
                    AddLibrary(result, node.ToString(), "legacy");
                    continue;
                }

                var pathNode = node.Children.FirstOrDefault(c => c.Key.Equals("path", StringComparison.OrdinalIgnoreCase)).Value;
                if (pathNode is not null)
                {
                    AddLibrary(result, pathNode.ToString(), child.Key);
                }
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Add($"libraryfolders.vdf 解析失败: {ex.GetType().Name}: {ex.Message}");
        }

        if (result.Count == 0)
        {
            result.Add(steamRoot);
        }

        _diagnostics.Add($"发现 {result.Count} 个 Steam 库。");
        return result;
    }

    /// <summary>
    /// 读取指定库的 appmanifest_550.acf。
    /// 返回 null 表示该库没有安装 L4D2。
    /// </summary>
    public AppManifest? ReadManifest(string libraryRoot)
    {
        var acfPath = Path.Combine(libraryRoot, "steamapps", "appmanifest_550.acf");
        if (!File.Exists(acfPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(acfPath);
            var kv = ValveKeyValue.KVSerializer.Create(ValveKeyValue.KVSerializationFormat.KeyValues1Text);
            var root = kv.Deserialize(stream).Root;
            var state = root.Children.FirstOrDefault(c => c.Key.Equals("AppState", StringComparison.OrdinalIgnoreCase)).Value ?? root;

            string? Get(string name) => state.Children
                .FirstOrDefault(c => c.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Value?.ToString();

            var appId = Get("appid");
            if (appId is not null && appId != "550")
            {
                _diagnostics.Add($"{acfPath} 的 appid={appId}，不是 550，已跳过。");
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
                InstallDir = Get("installdir") ?? string.Empty,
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

    private void AddLibrary(List<string> result, string rawPath, string sourceKey)
    {
        var normalized = NormalizeSteamRoot(rawPath);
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
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        // KV1 文本里路径写作 C:\\Program Files\\Steam；解析结果可能仍保留双反斜杠。
        // 折叠重复分隔符，但保留 UNC 前缀（\\server\share）。
        if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            trimmed = trimmed.Replace(@"\\", @"\");
        }

        return Path.TrimEndingDirectorySeparator(trimmed.Replace('/', '\\'));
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

    /// <summary>检查某进程是否在运行（按镜像名，不按绝对路径）。</summary>
    public static bool IsProcessRunning(string processNameWithoutExtension)
    {
        var processes = System.Diagnostics.Process.GetProcessesByName(processNameWithoutExtension);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var p in processes)
            {
                p.Dispose();
            }
        }
    }
}

/// <summary>appmanifest_550.acf 的读取结果。</summary>
public sealed record AppManifest
{
    public required string Path { get; init; }

    public string? AppId { get; init; }

    public required string InstallDir { get; init; }

    public string? BuildId { get; init; }

    public string? StateFlags { get; init; }

    public string? LastOwner { get; init; }

    public long? SizeOnDisk { get; init; }

    public IReadOnlyList<string> InstalledDepots { get; init; } = Array.Empty<string>();
}
