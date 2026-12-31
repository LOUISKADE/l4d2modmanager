using System.Text;

namespace L4D2Mods.Infrastructure.Persistence;

public enum BackupLoadStatus
{
    Missing = 0,
    Primary = 1,
    RecoveredFromBak = 2,
    RecoveredFromRollingBackup = 3,
    AllCorrupted = 4,
    UnsupportedVersion = 5,
}

// 新版数据并非损坏副本。降级时不应自动套用旧快照，也不能用旧格式保存。
internal sealed class UnsupportedDataVersionException(string message) : IOException(message);

public sealed record BackupLoadResult<T>
{
    public T? Value { get; init; }
    public required BackupLoadStatus Status { get; init; }
    public string? SourcePath { get; init; }
    public string? ErrorMessage { get; init; }

    public bool IsRecovered => Status is BackupLoadStatus.RecoveredFromBak or BackupLoadStatus.RecoveredFromRollingBackup;
    public bool IsAllCorrupted => Status == BackupLoadStatus.AllCorrupted;
}

public static partial class AppDataPaths
{
    public static string FilePath(string fileName) => Path.Combine(RootDirectory, fileName);

    /// <summary>
    /// 原子写入文本并在覆盖前自动维护 .bak 与最多 5 份滚动历史备份，避免断电/崩溃导致数据归零。
    /// </summary>
    public static void AtomicWriteWithBackup(
        string targetPath,
        string content,
        int maxRollingBackups = 5,
        Func<string, bool>? validateExisting = null)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullTarget)!;
        Directory.CreateDirectory(dir);

        // 先写临时文件；若临时文件写入失败，不动原文件也不触碰有效备份
        var temp = fullTarget + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(file, new UTF8Encoding(false), leaveOpen: true);
                writer.Write(content);
                writer.Flush();
                file.Flush(flushToDisk: true);
            }

            if (File.Exists(fullTarget))
            {
                // 校验和复制期间保持只读共享，避免把校验后被换入的内容写进备份。
                using var current = File.OpenRead(fullTarget);
                using var reader = new StreamReader(current, Encoding.UTF8);
                if (IsExistingBackupValid(fullTarget, reader.ReadToEnd(), validateExisting))
                {
                    RotateBackups(fullTarget, dir, maxRollingBackups);
                }
            }

            File.Move(temp, fullTarget, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void RotateBackups(string fullTarget, string dir, int maxRollingBackups)
    {
        try
        {
            var bakPath = fullTarget + ".bak";
            File.Copy(fullTarget, bakPath, overwrite: true);

            if (maxRollingBackups > 0)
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

    private static bool IsExistingBackupValid(string path, string text, Func<string, bool>? validateExisting)
    {
        try
        {
            if (validateExisting is not null) return validateExisting(text);
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrWhiteSpace(text)) return false;
            using var _ = System.Text.Json.JsonDocument.Parse(text);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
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
            catch (UnsupportedDataVersionException ex) when (status == BackupLoadStatus.Primary)
            {
                return new BackupLoadResult<T>
                {
                    Status = BackupLoadStatus.UnsupportedVersion,
                    SourcePath = candidatePath,
                    ErrorMessage = ex.Message,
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
