using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace L4D2Mods.Infrastructure.Persistence;

public enum BackupLoadStatus
{
    Missing = 0,
    Primary = 1,
    RecoveredFromBak = 2,
    RecoveredFromRollingBackup = 3,
    AllCorrupted = 4,
}

public sealed record BackupLoadResult<T>
{
    public T? Value { get; init; }
    public required BackupLoadStatus Status { get; init; }
    public string? SourcePath { get; init; }
    public string? ErrorMessage { get; init; }

    public bool IsRecovered => Status is BackupLoadStatus.RecoveredFromBak or BackupLoadStatus.RecoveredFromRollingBackup;
    public bool IsAllCorrupted => Status == BackupLoadStatus.AllCorrupted;
}

public sealed record DataRootResolution
{
    public required string RootDirectory { get; init; }
    public required string Mode { get; init; }
    public string? Warning { get; init; }
}

/// <summary>
/// 统一本地数据目录解析与安全原子写入/备份辅助。
/// 优先级：
/// 1. 环境变量 L4D2MODS_DATA_DIR（显式数据目录覆盖）；
/// 2. 实际启动的 EXE 同级 portable_data 文件夹（兼容单文件自解压发布，通过 Environment.ProcessPath 定位）；
/// 3. %LOCALAPPDATA%\L4D2ModManager（优先读取 LOCALAPPDATA 环境变量，保证跨版本升级自动延续进度）。
/// </summary>
public static class AppDataPaths
{
    public const string AppFolderName = "L4D2ModManager";
    public const string PortableFolderName = "portable_data";

    public static string RootDirectory => ResolveRoot().RootDirectory;

    public static string? PortableDataWarning => ResolveRoot().Warning;

    public static string? ResolveExecutableDirectory()
    {
        try
        {
            var procPath = System.Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(procPath))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(procPath));
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
        }
        catch
        {
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            var mainMod = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(mainMod))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(mainMod));
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
        }
        catch
        {
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            {
                return Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/');
            }
        }
        catch
        {
        }

        return null;
    }

    public static DataRootResolution ResolveRoot()
    {
        var envOverride = System.Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return new DataRootResolution
            {
                RootDirectory = Path.GetFullPath(envOverride.Trim()),
                Mode = "env-override",
            };
        }

        try
        {
            var exeDir = ResolveExecutableDirectory();
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                var portable = Path.Combine(exeDir, PortableFolderName);
                if (Directory.Exists(portable))
                {
                    var fullPortable = Path.GetFullPath(portable);
                    var writeError = ProbeDirectoryWritable(fullPortable);
                    return new DataRootResolution
                    {
                        RootDirectory = fullPortable,
                        Mode = "portable",
                        Warning = writeError is null
                            ? null
                            : $"检测到同级便携数据目录「{fullPortable}」但当前不可写（{writeError}）。为避免数据静默分散到两个位置，未回退到默认目录，请检查目录权限。",
                    };
                }
            }
        }
        catch
        {
            // 忽略路径探测异常，回退到标准 LocalAppData
        }

        var localAppData = System.Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        }

        return new DataRootResolution
        {
            RootDirectory = Path.Combine(Path.GetFullPath(localAppData), AppFolderName),
            Mode = "localappdata",
        };
    }

    private static readonly ConcurrentDictionary<string, (DateTimeOffset CheckedUtc, string? Error)> WriteProbeCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan WriteProbeCacheTtl = TimeSpan.FromSeconds(10);

    /// <summary>清空便携目录可写探针缓存（供单元测试或权限修复后立即复检）。</summary>
    public static void ResetWriteProbeCache() => WriteProbeCache.Clear();

    private static string? ProbeDirectoryWritable(string dir)
    {
        var now = DateTimeOffset.UtcNow;
        if (WriteProbeCache.TryGetValue(dir, out var cached)
            && (now - cached.CheckedUtc) < WriteProbeCacheTtl)
        {
            return cached.Error;
        }

        var probe = Path.Combine(dir, $".l4d2mods-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0x31);
            }

            File.Delete(probe);
            WriteProbeCache[dir] = (now, null);
            return null;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            WriteProbeCache[dir] = (now, ex.Message);
            return ex.Message;
        }
    }

    public static string FilePath(string fileName) => Path.Combine(RootDirectory, fileName);

    /// <summary>
    /// 原子写入文本并在覆盖前自动维护 .bak 与最多 5 份滚动历史备份，避免断电/崩溃导致数据归零。
    /// </summary>
    public static void AtomicWriteWithBackup(string targetPath, string content, int maxRollingBackups = 5)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 若已有旧文件，先同步一份 .bak 与滚动备份
        if (File.Exists(fullTarget))
        {
            try
            {
                var bakPath = fullTarget + ".bak";
                File.Copy(fullTarget, bakPath, overwrite: true);

                if (maxRollingBackups > 0 && !string.IsNullOrEmpty(dir))
                {
                    var backupDir = Path.Combine(dir, "backups");
                    Directory.CreateDirectory(backupDir);
                    var baseName = Path.GetFileName(fullTarget);
                    var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture);
                    var rolled = Path.Combine(backupDir, $"{baseName}.{stamp}.bak");
                    File.Copy(fullTarget, rolled, overwrite: true);

                    var existing = Directory.GetFiles(backupDir, $"{baseName}.*.bak")
                        .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                        .Skip(maxRollingBackups)
                        .ToList();
                    foreach (var old in existing)
                    {
                        try { File.Delete(old); } catch { }
                    }
                }
            }
            catch
            {
                // 备份失败不阻塞主写入
            }
        }

        var temp = fullTarget + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, fullTarget, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }

            throw;
        }
    }

    /// <summary>
    /// 依次校验主文件 → .bak → backups\ 下最新滚动备份。
    /// 每份候选都必须通过反序列化与结构校验才被采纳；全部损坏时保留原文件并返回 AllCorrupted。
    /// </summary>
    public static BackupLoadResult<T> LoadJsonWithBackupFallback<T>(
        string targetPath,
        Func<string, T?> parser,
        Func<T, bool>? validator = null)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var candidates = new List<(string Path, BackupLoadStatus Status)>
        {
            (fullTarget, BackupLoadStatus.Primary),
            (fullTarget + ".bak", BackupLoadStatus.RecoveredFromBak),
        };

        var dir = Path.GetDirectoryName(fullTarget);
        var baseName = Path.GetFileName(fullTarget);
        if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(baseName))
        {
            var backupDir = Path.Combine(dir, "backups");
            if (Directory.Exists(backupDir))
            {
                try
                {
                    var rolled = Directory.GetFiles(backupDir, $"{baseName}.*.bak")
                        .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                        .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase);
                    foreach (var r in rolled)
                    {
                        candidates.Add((r, BackupLoadStatus.RecoveredFromRollingBackup));
                    }
                }
                catch
                {
                }
            }
        }

        var anyExisted = false;
        string? lastError = null;

        foreach (var (candidatePath, status) in candidates)
        {
            if (!File.Exists(candidatePath)) continue;
            anyExisted = true;

            try
            {
                var text = ReadAllTextShared(candidatePath);
                if (string.IsNullOrWhiteSpace(text))
                {
                    lastError = $"文件为空：{Path.GetFileName(candidatePath)}";
                    continue;
                }

                var parsed = parser(text);
                if (parsed is null || (validator is not null && !validator(parsed)))
                {
                    lastError = $"结构校验失败：{Path.GetFileName(candidatePath)}";
                    continue;
                }

                return new BackupLoadResult<T>
                {
                    Value = parsed,
                    Status = status,
                    SourcePath = candidatePath,
                };
            }
            catch (Exception ex)
            {
                lastError = $"{Path.GetFileName(candidatePath)}: {ex.Message}";
            }
        }

        if (!anyExisted)
        {
            return new BackupLoadResult<T>
            {
                Value = default,
                Status = BackupLoadStatus.Missing,
            };
        }

        return new BackupLoadResult<T>
        {
            Value = default,
            Status = BackupLoadStatus.AllCorrupted,
            ErrorMessage = lastError ?? "所有副本均无法解析。",
        };
    }

    /// <summary>保留旧接口供只读纯文本调用；JSON 结构请优先使用 LoadJsonWithBackupFallback。</summary>
    public static string? ReadTextWithBackupFallback(string targetPath)
    {
        var res = LoadJsonWithBackupFallback(targetPath, s => s);
        return res.Value;
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
