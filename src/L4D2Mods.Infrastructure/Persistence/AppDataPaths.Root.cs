using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace L4D2Mods.Infrastructure.Persistence;

public sealed record DataRootResolution
{
    public required string RootDirectory { get; init; }
    public required string Mode { get; init; }
    public string? Warning { get; init; }
}

/// <summary>按显式设置、便携目录、当前用户目录依次选择。存在但不可用的目录不能当成不存在。</summary>
public static partial class AppDataPaths
{
    public const string AppFolderName = "L4D2ModManager";
    public const string PortableFolderName = "portable_data";
    private static DataRootResolution? _startupRoot;

    public static string RootDirectory => ResolveRoot().RootDirectory;
    public static string? PortableDataWarning => ResolveRoot().Warning;

    internal readonly record struct RootInputs(string? Override, string? ExecutableDirectory, string? LocalAppData)
    {
        internal static RootInputs Current()
        {
            var custom = System.Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(custom)) return new(custom, null, null);
            var local = System.Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
                local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            return new(custom, ResolveExecutableDirectory(), local);
        }
    }

    public static string? ResolveExecutableDirectory()
    {
        try
        {
            if (System.Environment.ProcessPath is { Length: > 0 } path)
                return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception ex) when (IsPathFailure(ex)) { }

        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.MainModule?.FileName is { Length: > 0 } path)
                return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception ex) when (IsPathFailure(ex) || ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }

        return string.IsNullOrWhiteSpace(AppContext.BaseDirectory)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
    }

    public static DataRootResolution ResolveRoot()
    {
        var root = _startupRoot ?? SelectRoot(RootInputs.Current());
        if (root.Mode != "portable" || ProbeDirectoryWritable(root.RootDirectory) is not { } error) return root;
        return root with { Warning = $"便携数据目录「{root.RootDirectory}」不可写（{error}）。请检查权限，未切换数据目录。" };
    }

    /// <summary>仅普通桌面启动时调用。成功后固定本次进程的数据目录，避免工作目录改变或移动硬盘断开时切换数据。</summary>
    public static bool TryPrepareForStartup([NotNullWhen(false)] out string? startupError)
    {
        if (_startupRoot is not null)
        {
            startupError = null;
            return true;
        }

        return TryPrepareRoot(null, out _startupRoot, out startupError);
    }

    internal static bool TryPrepareRoot(
        RootInputs? inputs,
        [NotNullWhen(true)] out DataRootResolution? prepared,
        [NotNullWhen(false)] out string? startupError)
    {
        DataRootResolution? root = null;
        try
        {
            root = SelectRoot(inputs ?? RootInputs.Current());
            if (root.Mode != "portable") Directory.CreateDirectory(root.RootDirectory);
            if (ProbeDirectoryWritable(root.RootDirectory, refresh: true) is { } problem)
                throw new IOException(problem);
            prepared = root;
            startupError = null;
            return true;
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            prepared = null;
            var details = root is null ? ex.Message : $"{root.RootDirectory}\n{ex.Message}";
            startupError = "无法使用管理器数据目录。请检查路径、磁盘空间与读写权限，再重新启动。未改用其他目录。\n" +
                "Cannot access the data folder. Check the path, free space and permissions, then restart. No alternate folder was selected.\n" +
                details;
            return false;
        }
    }

    private static DataRootResolution SelectRoot(RootInputs inputs)
    {
        if (!string.IsNullOrWhiteSpace(inputs.Override))
            return new() { RootDirectory = ConfiguredPath(inputs.Override, allowRelative: true), Mode = "env-override" };

        if (!string.IsNullOrWhiteSpace(inputs.ExecutableDirectory))
        {
            var portable = Path.Combine(inputs.ExecutableDirectory, PortableFolderName);
            try
            {
                // Directory.Exists 会把拒绝访问和同名文件都当作“没有便携目录”。
                _ = File.GetAttributes(portable);
                return new() { RootDirectory = portable, Mode = "portable" };
            }
            catch (FileNotFoundException) { /* 没有便携标记，继续使用用户目录。 */ }
        }

        var local = ConfiguredPath(inputs.LocalAppData, allowRelative: false);
        return new() { RootDirectory = Path.Combine(local, AppFolderName), Mode = "localappdata" };
    }

    private static string ConfiguredPath(string? value, bool allowRelative)
    {
        var path = value?.Trim() ?? "";
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (string.IsNullOrWhiteSpace(path) || path.Contains('"') || (!allowRelative && !Path.IsPathFullyQualified(path)))
        {
            var variable = allowRelative ? "L4D2MODS_DATA_DIR" : "LOCALAPPDATA";
            throw new ArgumentException($"{variable} 路径无效 / Invalid folder: {value}");
        }
        return Path.GetFullPath(path);
    }

    private static bool IsPathFailure(Exception ex) =>
        ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException;

    private static readonly ConcurrentDictionary<string, (DateTimeOffset CheckedUtc, string? Error)> WriteProbeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan WriteProbeCacheTtl = TimeSpan.FromSeconds(10);

    public static void ResetWriteProbeCache() => WriteProbeCache.Clear();

    private static string? ProbeDirectoryWritable(string dir, bool refresh = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!refresh && WriteProbeCache.TryGetValue(dir, out var cached) && now - cached.CheckedUtc < WriteProbeCacheTtl)
            return cached.Error;

        string? error = null;
        try
        {
            var probe = Path.Combine(dir, $".l4d2mods-write-probe-{Guid.NewGuid():N}.tmp");
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            file.WriteByte(0x31);
            file.Position = 0;
            if (file.ReadByte() != 0x31) throw new IOException("目录读写验证失败 / Data folder read-back failed.");
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            error = ex.Message;
        }
        WriteProbeCache[dir] = (now, error);
        return error;
    }
}
