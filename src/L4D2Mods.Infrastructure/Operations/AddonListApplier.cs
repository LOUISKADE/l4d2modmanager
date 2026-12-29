using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Infrastructure.Operations;

/// <summary>写入阶段。与规格第 6 节的名字对齐，便于核对 journal。</summary>
public static class ApplyStage
{
    public const string Prepared = "prepared";
    public const string SnapshotTaken = "snapshot-taken";
    public const string Staged = "staged";
    public const string StagedVerified = "staged-verified";
    public const string FilesPlaced = "files-placed";
    public const string ConfigWritten = "config-written";
    public const string Verified = "verified";
    public const string RolledBack = "rolled-back";
    public const string Failed = "failed";
}

/// <summary>
/// 一次写入操作的持久化记录。放在 journal 目录里，进程崩溃后据此判断实际状态。
/// </summary>
public sealed record ApplyJournal
{
    public required string OperationId { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? FinishedUtc { get; init; }
    public string? NormalizedInstallRoot { get; init; }
    public required string TargetPath { get; init; }
    public required string Stage { get; init; }
    public bool BeforeExists { get; init; }
    public string? BeforeSha256 { get; init; }
    public string? AfterSha256 { get; init; }
    // UTC ticks keep the precision of the game volume, independent of the snapshot volume.
    // Journals written before these fields existed still allow a byte-only restore.
    public long? BeforeLastWriteUtcTicks { get; init; }
    public long? AfterLastWriteUtcTicks { get; init; }
    public string? SnapshotPath { get; init; }
    public string? StagedPath { get; init; }
    public string? StagedFileIdentity { get; init; }
    public string? ReplaceBackupPath { get; init; }
    public string? BeforeFileIdentity { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> Log { get; init; } = Array.Empty<string>();
}

public sealed record ApplyResult
{
    public required bool Success { get; init; }
    public required string Stage { get; init; }
    public string? Error { get; init; }
    public string? OperationId { get; init; }
    public string? JournalPath { get; init; }
    public string? SnapshotPath { get; init; }
    public string? BeforeSha256 { get; init; }
    public string? AfterSha256 { get; init; }
    public bool RolledBack { get; init; }
    public bool ChangedSinceVerifiedApply { get; init; }
    public bool SameContentRewritten { get; init; }
    public required IReadOnlyList<string> Log { get; init; }
}

/// <summary>
/// addonlist.txt 的**真写**路径：快照 → 暂存 → 校验暂存 → 原子替换 → 读回校验。
///
/// 每一阶段都写 journal，任何一步失败都按快照回滚。
/// **前置条件由调用方保证**：已取得写锁、游戏未运行、编辑结果已算好。
///
/// 之所以每一步都要读回比对：文件和 SQLite 无法跨系统一次提交，
/// 只能靠「写前快照 + 写后读回 + 幂等恢复」来弥合（规格第 6 节）。
/// </summary>
public sealed class AddonListApplier
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _workDir;
    internal Action<string>? BeforeJournalFlush { get; init; }
    /// <summary>Optional last-moment session check for user actions. Roll back interrupted writes independently.</summary>
    public Func<bool>? CanCommit { get; init; }

    public AddonListApplier(string workDirectory)
    {
        _workDir = workDirectory;
    }

    public string WorkDirectory => _workDir;

    public static string DefaultWorkDirectory =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.RootDirectory;

    /// <summary>所有 addonlist.txt 写入者共用的跨进程写锁目标路径。</summary>
    internal static string ConfigLockTargetPath(string workDirectory) =>
        Path.Combine(workDirectory, "addonlist");

    internal static bool IsPathWithinDirectory(string candidatePath, string allowedDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(allowedDirectory))
        {
            return false;
        }

        try
        {
            var fullCandidate = Path.GetFullPath(candidatePath);
            var fullAllowed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedDirectory))
                              + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(fullAllowed, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <param name="requireGameStopped">
    /// true 时若检测到游戏进程仍在跑就直接拒绝（规格：基础版在退出后或下次启动前应用）。
    /// </param>
    public ApplyResult Apply(
        GameInstallation installation,
        AddonEditResult edit,
        bool requireGameStopped = true,
        CancellationToken cancellationToken = default)
    {
        var log = new List<string>();
        var operationId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..22];
        var journalDir = Path.Combine(_workDir, "journal");
        var journalPath = Path.Combine(journalDir, $"{operationId}.json");

        if (cancellationToken.IsCancellationRequested)
        {
            return Fail(ApplyStage.Prepared, "操作已取消，未写入配置。", log, operationId, journalPath);
        }

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return Fail(ApplyStage.Prepared, "游戏正在运行；基础版只在退出后或下次启动前应用。", log, operationId, journalPath);
        }

        if (edit.Warnings.Count > 0)
        {
            return Fail(ApplyStage.Prepared,
                "配置无法安全编辑，本次未写入：" + string.Join("；", edit.Warnings),
                log, operationId, journalPath);
        }

        if (!edit.Changed)
        {
            log.Add("编辑结果没有变化，不写盘。");
            return new ApplyResult
            {
                Success = true,
                Stage = ApplyStage.Verified,
                BeforeSha256 = edit.NewSha256,
                AfterSha256 = edit.NewSha256,
                Log = log,
            };
        }

        // 所有 addonlist.txt 写入者（主窗口、联机包安装、插件、工坊预下载、退订）共用这一把进程间锁。
        // 锁必须在读取 before 快照之前拿到，否则两个进程可以同时通过基线复核。
        using var writeLock = WriteLock.TryAcquire(ConfigLockTargetPath(_workDir), "addonlist");
        if (!writeLock.IsHeld)
        {
            return Fail(ApplyStage.Prepared,
                $"另一个进程正在写入 addonlist.txt（{writeLock.OwnerInfo}），本次未改动配置。",
                log, operationId, journalPath);
        }

        return ApplyWithLockHeld(installation, edit, requireGameStopped, cancellationToken, operationId);
    }

    /// <summary>
    /// 供已持有 <see cref="ConfigLockTargetPath"/> 的父事务（如 <c>ConflictOverrideService</c>）调用，
    /// 避免在同线程重入不可重入的操作系统独占锁。
    /// </summary>
    internal ApplyResult ApplyWithLockHeld(
        GameInstallation installation,
        AddonEditResult edit,
        bool requireGameStopped = false,
        CancellationToken cancellationToken = default,
        string? preAllocatedOperationId = null,
        LibraryFileTransaction? parent = null)
    {
        var log = new List<string>();
        var operationId = preAllocatedOperationId ?? $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..22];
        var target = installation.AddonListPath;

        var snapshotDir = Path.Combine(_workDir, "snapshots");
        var journalDir = Path.Combine(_workDir, "journal");
        var journalPath = Path.Combine(journalDir, $"{operationId}.json");

        if (cancellationToken.IsCancellationRequested)
        {
            return Fail(ApplyStage.Prepared, "操作已取消，未写入配置。", log, operationId, journalPath);
        }

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return Fail(ApplyStage.Prepared, "游戏正在运行；基础版只在退出后或下次启动前应用。", log, operationId, journalPath);
        }

        if (edit.Warnings.Count > 0)
        {
            return Fail(ApplyStage.Prepared,
                "配置无法安全编辑，本次未写入：" + string.Join("；", edit.Warnings),
                log, operationId, journalPath);
        }

        if (!edit.Changed)
        {
            log.Add("编辑结果没有变化，不写盘。");
            return new ApplyResult
            {
                Success = true,
                Stage = ApplyStage.Verified,
                BeforeSha256 = edit.NewSha256,
                AfterSha256 = edit.NewSha256,
                Log = log,
            };
        }

        if (LibraryFileTransaction.ConfigWriteBlocker(_workDir, installation.InstallRoot, parent) is { } blocked)
            return Fail(ApplyStage.Prepared, blocked, log, operationId, journalPath);

        bool beforeExists = File.Exists(target);
        byte[]? beforeBytes = null;
        string? beforeSha = null;
        string? beforeIdentity = null;
        long? beforeWriteTicks = null;

        try
        {
            if (beforeExists)
            {
                using var original = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                beforeBytes = File.ReadAllBytes(target);
                beforeSha = Convert.ToHexString(SHA256.HashData(beforeBytes));
                beforeIdentity = LocalStagingService.IdentityOf(target);
                beforeWriteTicks = File.GetLastWriteTimeUtc(original.SafeFileHandle).Ticks;
                log.Add($"原文件 {beforeBytes.Length} 字节，sha256={Short(beforeSha)}");
            }
            else
            {
                log.Add("原文件不存在；本次写入会新建。");
            }
        }
        catch (Exception ex)
        {
            return Fail(ApplyStage.Prepared, $"读取原文件失败：{ex.GetType().Name}: {ex.Message}", log, operationId, journalPath);
        }

        if (edit.BaselineSha256 is not null && edit.BaselineSha256 != beforeSha)
            return Fail(ApplyStage.Prepared, "配置在编辑后已改变，请刷新后重试。", log, operationId, journalPath);

        var journal = new ApplyJournal
        {
            OperationId = operationId,
            StartedUtc = DateTimeOffset.Now,
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot),
            TargetPath = target,
            Stage = ApplyStage.Prepared,
            BeforeExists = beforeExists,
            BeforeSha256 = beforeSha,
            BeforeLastWriteUtcTicks = beforeWriteTicks,
            AfterSha256 = edit.NewSha256,
            Log = log.ToArray(),
        };
        // 未能持久化恢复信息时，不能把目标写入继续当作成功。替换后失败走同一份快照回滚。
        ApplyResult? SaveProgress(ApplyJournal current)
        {
            if (WriteJournal(journalPath, current) is not { } error) return null;
            if (current.Stage is ApplyStage.Prepared or ApplyStage.SnapshotTaken)
                return Fail(current.Stage, error, log, operationId, journalPath);

            var replaced = current.Stage is ApplyStage.ConfigWritten or ApplyStage.Verified;
            return FailWithRollback(replaced ? ApplyStage.ConfigWritten : current.Stage, error, log, journalPath, current);
        }
        if (SaveProgress(journal) is { } prepareFailure) return prepareFailure;

        // 1) 快照
        string? snapshotPath = null;
        if (beforeExists && beforeBytes is not null)
        {
            snapshotPath = Path.Combine(snapshotDir, $"{operationId}.addonlist.txt");
            var pendingSnapshot = snapshotPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(snapshotDir);
                using (var output = new FileStream(pendingSnapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(beforeBytes);
                    output.Flush(flushToDisk: true);
                }
                var verify = File.ReadAllBytes(pendingSnapshot);
                if (Convert.ToHexString(SHA256.HashData(verify)) != beforeSha)
                {
                    return Fail(ApplyStage.Prepared, "快照写后校验不一致。", log, operationId, journalPath);
                }

                File.Move(pendingSnapshot, snapshotPath);
                log.Add($"快照已保存：{snapshotPath}");
            }
            catch (Exception ex)
            {
                return Fail(ApplyStage.Prepared, $"写快照失败：{ex.GetType().Name}: {ex.Message}", log, operationId, journalPath);
            }
            finally { TryDelete(pendingSnapshot); }
        }

        journal = journal with
        {
            Stage = ApplyStage.SnapshotTaken,
            SnapshotPath = snapshotPath,
            Log = log.ToArray(),
        };
        if (SaveProgress(journal) is { } snapshotFailure) return snapshotFailure;

        // 2) 暂存（同目录，保证同卷）
        var targetDir = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(targetDir))
        {
            return Fail(ApplyStage.SnapshotTaken, "目标目录无法解析。", log, operationId, journalPath);
        }

        var stagedPath = Path.Combine(targetDir, $".l4d2mods-{operationId}.tmp");
        var backup = beforeIdentity is null ? null : Path.Combine(targetDir, $".l4d2mods-{operationId}.bak");
        string? stagedIdentity = null;
        long stagedWriteTicks;

        try
        {
            if (backup is not null && (LibraryStamp.Read(backup) is not null || new FileInfo(backup).LinkTarget is not null))
                throw new IOException("替换备份路径已被占用。");
            // Allow identity lookup, but exclude replacement or modification until the stamp is recorded.
            using (var stream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                stagedIdentity = LocalStagingService.IdentityOf(stagedPath);
                stream.Write(edit.Bytes);
                stream.Flush(flushToDisk: true);
            }
            stagedWriteTicks = File.GetLastWriteTimeUtc(stagedPath).Ticks;
            log.Add($"已暂存 {edit.Bytes.Length} 字节 → {Path.GetFileName(stagedPath)}");
        }
        catch (Exception ex)
        {
            return FailWithRollback(ApplyStage.Staged, $"暂存失败：{ex.GetType().Name}: {ex.Message}",
                log, journalPath, stagedIdentity is null ? journal :
                    journal with { StagedPath = stagedPath, StagedFileIdentity = stagedIdentity });
        }

        journal = journal with
        {
            Stage = ApplyStage.Staged, StagedPath = stagedPath, StagedFileIdentity = stagedIdentity, Log = log.ToArray(),
            BeforeFileIdentity = beforeIdentity, ReplaceBackupPath = backup,
            AfterLastWriteUtcTicks = stagedWriteTicks,
        };
        if (SaveProgress(journal) is { } stageFailure) return stageFailure;

        // 3) 校验暂存内容
        try
        {
            var stagedDocument = new AddonListReader().Read(stagedPath);
            var stagedSha = stagedDocument.Sha256;
            if (!stagedDocument.Exists || stagedDocument.Problem is not null ||
                edit.Changes.Any(change => stagedDocument.Find(change.Key)?.Enabled != change.To) ||
                edit.RemovedKeys.Any(key => stagedDocument.Find(key) is not null))
            {
                return FailWithRollback(ApplyStage.Staged, stagedDocument.Problem ?? "暂存配置未包含预期的启停状态。",
                    log, journalPath, journal);
            }
            if (stagedSha != edit.NewSha256)
            {
                return FailWithRollback(ApplyStage.Staged, "暂存内容校验不一致，已保留现场。",
                    log, journalPath, journal);
            }

            log.Add($"暂存校验通过 sha256={Short(stagedSha)}");
        }
        catch (Exception ex)
        {
            return FailWithRollback(ApplyStage.Staged, $"读回暂存文件失败：{ex.GetType().Name}: {ex.Message}",
                log, journalPath, journal);
        }

        journal = journal with { Stage = ApplyStage.StagedVerified, Log = log.ToArray() };
        if (SaveProgress(journal) is { } checkFailure) return checkFailure;

        // 4) 写前基线复核 + 原子替换
        if (cancellationToken.IsCancellationRequested || (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2")))
        {
            return FailWithRollback(ApplyStage.StagedVerified, "写入已取消或游戏已启动，未替换配置。",
                log, journalPath, journal);
        }

        try
        {
            installation.VerifySessionForWrite();
            if (LibraryStamp.Read(stagedPath) != new LibraryStamp(edit.NewSha256, stagedIdentity)
                || File.GetLastWriteTimeUtc(stagedPath).Ticks != stagedWriteTicks)
                throw new IOException("暂存文件已被移走、替换或修改，未写入配置。");
            if (beforeExists)
            {
                var current = ConfigStamp.Read(target);
                if (current.Sha256 != beforeSha || current.LastWriteUtcTicks != beforeWriteTicks
                    || (beforeIdentity is not null && current.Identity != beforeIdentity))
                {
                    return FailWithRollback(ApplyStage.StagedVerified,
                        "写前复核发现配置内容、文件标识或修改时间已变化。已中止写入，请重新合并。",
                        log, journalPath, journal);
                }

                // 无稳定文件标识时只使用已核对的快照，不创建无法验证归属的额外备份。
                if (backup is not null && (LibraryStamp.Read(backup) is not null || new FileInfo(backup).LinkTarget is not null))
                    throw new IOException("替换备份路径已被占用。");
                File.Replace(stagedPath, target, backup, ignoreMetadataErrors: true);
            }
            else
            {
                if (File.Exists(target))
                {
                    return FailWithRollback(ApplyStage.StagedVerified,
                        "写前复核发现目标文件已由外部创建，已中止写入，请重新合并。",
                        log, journalPath, journal);
                }

                File.Move(stagedPath, target);
            }

            log.Add("已替换目标文件。");
        }
        catch (Exception ex)
        {
            return FailWithRollback(ApplyStage.StagedVerified, $"替换失败：{ex.GetType().Name}: {ex.Message}",
                log, journalPath, journal);
        }

        journal = journal with { Stage = ApplyStage.ConfigWritten, Log = log.ToArray() };
        if (SaveProgress(journal) is { } configFailure) return configFailure;

        // 5) 读回校验
        try
        {
            var after = ConfigStamp.Read(target);
            var afterSha = after.Sha256;

            if (!after.MatchesWrite(journal))
            {
                return FailWithRollback(ApplyStage.ConfigWritten,
                    "读回时配置内容、文件标识或修改时间已变化。",
                    log, journalPath, journal);
            }

            // 再解析一遍，确认写出来的还是合法 KV
            var reparsed = new AddonListReader().Read(target);
            if (!reparsed.Exists || reparsed.Problem is not null || reparsed.Sha256 != afterSha)
            {
                return FailWithRollback(ApplyStage.ConfigWritten, reparsed.Problem ?? "复核时目标配置已变化。",
                    log, journalPath, journal);
            }

            log.Add($"读回校验通过 sha256={Short(afterSha)}，条目 {reparsed.Entries.Count}");
        }
        catch (Exception ex)
        {
            return FailWithRollback(ApplyStage.ConfigWritten, $"读回校验异常：{ex.GetType().Name}: {ex.Message}",
                log, journalPath, journal);
        }

        journal = journal with
        {
            Stage = ApplyStage.Verified,
            FinishedUtc = DateTimeOffset.Now,
            Log = log.ToArray(),
        };
        if (SaveProgress(journal) is { } finalFailure) return finalFailure;
        // Until the journal closes, a failed write must be able to restore the
        // original file object so that undo of an earlier write remains valid.
        if (backup is not null)
        {
            try { DeleteVerifiedBackup(journal, target, _workDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.Add($"替换备份留待复查：{ex.Message}");
            }
        }

        return new ApplyResult
        {
            Success = true,
            Stage = ApplyStage.Verified,
            OperationId = operationId,
            JournalPath = journalPath,
            SnapshotPath = snapshotPath,
            BeforeSha256 = beforeSha,
            AfterSha256 = edit.NewSha256,
            Log = log,
        };
    }

    /// <summary>按 journal 回滚到快照状态。</summary>
    public ApplyResult Revert(string journalPath, CancellationToken cancellationToken = default, string? expectedTargetPath = null)
    {
        var log = new List<string>();

        if (!File.Exists(journalPath))
        {
            return Fail(ApplyStage.Failed, $"journal 不存在：{journalPath}", log, "-", journalPath);
        }

        if (cancellationToken.IsCancellationRequested || SteamLocator.IsProcessRunning("left4dead2"))
            return Fail(ApplyStage.Failed, "操作已取消或游戏正在运行，未撤销配置。", log, "-", journalPath);
        if (!IsPathWithinDirectory(journalPath, Path.Combine(_workDir, "journal")))
            return Fail(ApplyStage.Failed, "请使用当前工作区的写入记录。", log, "-", journalPath);

        using var writeLock = WriteLock.TryAcquire(ConfigLockTargetPath(_workDir), "addonlist-revert");
        if (!writeLock.IsHeld)
        {
            return Fail(ApplyStage.Failed,
                $"另一个进程正在写入 addonlist.txt（{writeLock.OwnerInfo}），本次未执行撤销。",
                log, "-", journalPath);
        }

        return RevertWithLockHeld(journalPath, expectedTargetPath, cancellationToken, userUndo: true);
    }

    /// <summary>
    /// 供已持有 <see cref="ConfigLockTargetPath"/> 的父事务或恢复器调用。
    /// 若传入 <paramref name="expectedTargetPath"/>，强制核验 journal 指向同一目标文件，防止路径越界。
    /// </summary>
    internal ApplyResult RevertWithLockHeld(
        string journalPath,
        string? expectedTargetPath = null,
        CancellationToken cancellationToken = default,
        bool userUndo = false,
        ConfigStamp? reviewedTarget = null,
        bool reviewedMissing = false)
    {
        var log = new List<string>();

        if (!File.Exists(journalPath))
        {
            return Fail(ApplyStage.Failed, $"journal 不存在：{journalPath}", log, "-", journalPath);
        }

        ApplyJournal? journal;
        try
        {
            journal = JsonSerializer.Deserialize<ApplyJournal>(File.ReadAllText(journalPath), JsonOptions);
        }
        catch (Exception ex)
        {
            return Fail(ApplyStage.Failed, $"journal 无法解析：{ex.Message}", log, "-", journalPath);
        }

        if (journal is null || string.IsNullOrWhiteSpace(journal.TargetPath))
        {
            return Fail(ApplyStage.Failed, "journal 为空或缺少目标路径。", log, "-", journalPath);
        }

        if (cancellationToken.IsCancellationRequested ||
            !string.Equals(Path.GetFileName(journal.TargetPath), "addonlist.txt", StringComparison.OrdinalIgnoreCase))
            return Fail(ApplyStage.Failed, "已取消或目标不是 addonlist.txt。", log, journal.OperationId, journalPath);

        if (expectedTargetPath is not null
            && !string.Equals(
                GameInstallation.NormalizeInstallRoot(journal.TargetPath),
                GameInstallation.NormalizeInstallRoot(expectedTargetPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ApplyStage.Failed, "journal 目标路径与当前安装不匹配，已拒绝越界回滚。", log, journal.OperationId, journalPath);
        }

        log.Add($"回滚操作 {journal.OperationId}（当前阶段 {journal.Stage}）");

        var target = journal.TargetPath;
        var targetDir = Path.GetDirectoryName(target);
        var snapshotDir = Path.Combine(_workDir, "snapshots");

        try
        {
            // 崩溃可能停在任意阶段：不仅 verified，config-written（已替换但未写回阶段）
            // 甚至 prepared/snapshot-taken/staged/staged-verified（替换成功但 journal 没来得及推进，或仅残留暂存）也要能恢复。
            var revertableStage = journal.Stage is ApplyStage.Prepared
                or ApplyStage.SnapshotTaken
                or ApplyStage.Staged
                or ApplyStage.StagedVerified
                or ApplyStage.ConfigWritten
                or ApplyStage.Verified
                or ApplyStage.Failed;
            if (!revertableStage)
            {
                return Fail(ApplyStage.Failed, "当前配置与写入记录不匹配，已保留磁盘状态。", log, journal.OperationId, journalPath);
            }

            // 未收口的日志可能落后于已经恢复的磁盘内容。只关闭未完成项，已完成的历史撤销仍须匹配写后摘要。
            var mayAlreadyBeRestored = journal.Stage != ApplyStage.Verified;
            var targetExists = File.Exists(target);
            if (reviewedMissing && targetExists)
                return Fail(ApplyStage.Failed, "确认后出现了新配置，已保留文件。", log, journal.OperationId, journalPath);
            if (reviewedTarget is not null && !targetExists)
                return Fail(ApplyStage.Failed, "配置在确认后已消失，请重新核对。", log, journal.OperationId, journalPath);
            if (!targetExists)
            {
                var neverCreated = !journal.BeforeExists && mayAlreadyBeRestored;
                if (!neverCreated)
                {
                    return Fail(ApplyStage.Failed, "目标文件不存在（可能被外部删除），已保留现场。", log, journal.OperationId, journalPath);
                }

                log.Add("目标文件从未创建，无需恢复。");
            }

            ConfigStamp? written = null;
            if (targetExists)
            {
                var current = ConfigStamp.Read(target);
                if (reviewedTarget is not null && current != reviewedTarget)
                    return Fail(ApplyStage.Failed, "配置在确认后已变化，请重新核对。", log, journal.OperationId, journalPath);
                if (mayAlreadyBeRestored && string.Equals(current.Sha256, journal.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    // 替换尚未发生（或 journal 落后于已回滚的文件状态），只需清理暂存。
                    log.Add("目标仍为写入前内容，无需恢复，只清理残留。");
                }
                else if (string.Equals(current.Sha256, journal.AfterSha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Recovery has its own freshly reviewed baseline. An ordinary undo must
                    // still refer to our original write, even for a same-byte replacement.
                    if (userUndo && !current.MatchesWrite(journal))
                        return Fail(ApplyStage.Failed, "配置文件标识或修改时间已变化，已保留外部更改。", log, journal.OperationId, journalPath)
                            with { ChangedSinceVerifiedApply = journal.Stage == ApplyStage.Verified, SameContentRewritten = true };
                    written = current;
                }
                else
                {
                    return Fail(ApplyStage.Failed, "配置在写入后已被修改，已取消撤销并保留外部更改。", log, journal.OperationId, journalPath)
                        with { ChangedSinceVerifiedApply = userUndo && journal.Stage == ApplyStage.Verified };
                }
            }

            // 普通撤销会覆盖恢复基线。父事务与恢复器仍须能够还原自己的配置。
            if (written is not null && userUndo)
            {
                var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(target)));
                if (string.IsNullOrWhiteSpace(root) || (journal.NormalizedInstallRoot is not null
                    && !string.Equals(GameInstallation.NormalizeInstallRoot(root), journal.NormalizedInstallRoot, StringComparison.OrdinalIgnoreCase)))
                    return Fail(ApplyStage.Failed, "无法核对撤销操作所属的游戏目录。", log, journal.OperationId, journalPath);
                if (LibraryFileTransaction.ConfigWriteBlocker(_workDir, root) is { } blocked)
                    return Fail(ApplyStage.Failed, blocked, log, journal.OperationId, journalPath);
            }
            if (written is not null && journal.BeforeExists)
            {
                if (journal.SnapshotPath is null
                    || !IsPathWithinDirectory(journal.SnapshotPath, snapshotDir)
                    || !File.Exists(journal.SnapshotPath))
                {
                    return Fail(ApplyStage.Failed, "快照缺失或路径越界，无法回滚。", log, journal.OperationId, journalPath);
                }

                if (string.IsNullOrEmpty(targetDir))
                {
                    return Fail(ApplyStage.Failed, "目标目录无法解析，无法回滚。", log, journal.OperationId, journalPath);
                }

                RestoreSnapshot(journal, written, cancellationToken, userUndo ? CanCommit : null);
                log.Add($"已恢复为 {Short(journal.BeforeSha256)}");
            }
            else if (written is not null)
            {
                if (cancellationToken.IsCancellationRequested || (userUndo && CanCommit?.Invoke() == false) || ConfigStamp.Read(target) != written)
                    return Fail(ApplyStage.Failed, "已取消或配置发生变化，未删除文件。", log, journal.OperationId, journalPath);
                // 原来不存在 → 删掉我们创建的文件
                if (File.Exists(target))
                {
                    File.Delete(target);
                    log.Add("原文件不存在，已删除本次创建的文件。");
                }
            }
        }
        catch (Exception ex)
        {
            return Fail(ApplyStage.Failed, $"回滚失败：{ex.GetType().Name}: {ex.Message}", log, journal.OperationId, journalPath);
        }

        if (!TryDeleteOwnedStaged(journal, journalPath, targetDir))
            log.Add("暂存文件无法确认归属或被占用，已保留现场。");

        var closeError = WriteJournal(journalPath, journal with
        {
            Stage = ApplyStage.RolledBack,
            FinishedUtc = DateTimeOffset.Now,
            Log = journal.Log.Concat(log).ToArray(),
        });

        return new ApplyResult
        {
            Success = closeError is null,
            Error = closeError is null ? null : $"配置已恢复，但恢复记录未能更新。{closeError}",
            Stage = ApplyStage.RolledBack,
            OperationId = journal.OperationId,
            JournalPath = journalPath,
            SnapshotPath = journal.SnapshotPath,
            BeforeSha256 = journal.BeforeSha256,
            AfterSha256 = journal.BeforeSha256,
            RolledBack = true,
            Log = log,
        };
    }

    /// <summary>
    /// 供已持有锁的恢复流程调用：当目标文件已确认匹配 AfterSha256 且仅剩未收口日志/暂存时，收口为 Verified 并清理受控暂存。
    /// </summary>
    internal bool FinalizeVerifiedWithLockHeld(string journalPath, string? expectedTargetPath = null)
    {
        var journal = ReadJournal(journalPath);
        if (journal is null || string.IsNullOrWhiteSpace(journal.TargetPath))
        {
            return false;
        }

        if (expectedTargetPath is not null
            && !string.Equals(
                GameInstallation.NormalizeInstallRoot(journal.TargetPath),
                GameInstallation.NormalizeInstallRoot(expectedTargetPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targetDir = Path.GetDirectoryName(journal.TargetPath);
        if (!TryDeleteOwnedStaged(journal, journalPath, targetDir)) return false;

        if (journal.Stage != ApplyStage.Verified)
        {
            return WriteJournal(journalPath, journal with
            {
                Stage = ApplyStage.Verified,
                FinishedUtc = journal.FinishedUtc ?? DateTimeOffset.Now,
                Log = journal.Log.Append("恢复校验确认目标配置已为目标摘要，已补齐收口。").ToArray(),
            }) is null;
        }

        return true;
    }

    // A startup fingerprint only detects changes after inspection. Match the original
    // writer's object and content first. Old journals cannot authorize file deletion.
    internal static bool OwnsStaged(ApplyJournal journal, string journalPath, string? targetDir)
    {
        var id = journal.OperationId;
        if (string.IsNullOrWhiteSpace(targetDir) || string.IsNullOrWhiteSpace(id)
            || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            || !string.Equals(Path.GetFileName(journalPath), id + ".json", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(journal.StagedPath, Path.Combine(targetDir, $".l4d2mods-{id}.tmp"), StringComparison.OrdinalIgnoreCase)
            || journal.Stage is ApplyStage.ConfigWritten or ApplyStage.Verified
            || string.IsNullOrEmpty(journal.StagedFileIdentity) || journal.AfterSha256 is not { Length: 64 })
            return false;
        try
        {
            return LibraryStamp.Read(journal.StagedPath!) == new LibraryStamp(journal.AfterSha256, journal.StagedFileIdentity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool TryDeleteOwnedStaged(ApplyJournal journal, string journalPath, string? targetDir)
    {
        if (!File.Exists(journal.StagedPath)) return true;
        if (!OwnsStaged(journal, journalPath, targetDir)) return false;
        TryDelete(journal.StagedPath);
        return !File.Exists(journal.StagedPath);
    }

    internal sealed record ConfigStamp(string Sha256, string? Identity, long LastWriteUtcTicks)
    {
        public static ConfigStamp Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("不自动修改重定向的配置文件。");
            return new ConfigStamp(Convert.ToHexString(SHA256.HashData(stream)), LocalStagingService.IdentityOf(path),
                File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks);
        }

        public bool MatchesWrite(ApplyJournal journal) =>
            string.Equals(Sha256, journal.AfterSha256, StringComparison.OrdinalIgnoreCase)
            && (journal.AfterLastWriteUtcTicks is null || (LastWriteUtcTicks == journal.AfterLastWriteUtcTicks
                && (journal.StagedFileIdentity is null || Identity == journal.StagedFileIdentity)));
    }

    // Never touch metadata on the live path. Even a verified target can be replaced by
    // another process immediately after promotion. Prepare and verify on the target volume.
    private static void RestoreSnapshot(ApplyJournal journal, ConfigStamp written, CancellationToken cancellationToken,
        Func<bool>? canCommit = null)
    {
        var target = journal.TargetPath;
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".l4d2mods-revert-{Guid.NewGuid():N}.tmp");
        var created = false;
        string? identity = null;
        try
        {
            using (var snapshot = new FileStream(journal.SnapshotPath!, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                created = true;
                identity = LocalStagingService.IdentityOf(temp);
                snapshot.CopyTo(output);
                output.Flush(flushToDisk: true);
                if (journal.BeforeLastWriteUtcTicks is long ticks)
                    File.SetLastWriteTimeUtc(output.SafeFileHandle, new DateTime(ticks, DateTimeKind.Utc));
            }

            var prepared = ConfigStamp.Read(temp);
            if (!string.Equals(prepared.Sha256, journal.BeforeSha256, StringComparison.OrdinalIgnoreCase)
                || (identity is not null && prepared.Identity != identity))
                throw new IOException("快照摘要或临时文件标识不符，已保留目标文件。");
            if (journal.BeforeLastWriteUtcTicks is long expected && prepared.LastWriteUtcTicks != expected)
                throw new IOException("无法精确恢复原修改时间，已保留目标文件。");
            if (cancellationToken.IsCancellationRequested || canCommit?.Invoke() == false || ConfigStamp.Read(target) != written)
                throw new IOException("已取消或配置发生变化，已保留磁盘内容。");
            File.Replace(temp, target, null, ignoreMetadataErrors: true);
            created = false;
            if (ConfigStamp.Read(target) != prepared)
                throw new IOException("回滚后文件、内容或修改时间与已验证的临时副本不一致。");
        }
        finally
        {
            if (created && (identity is null || LocalStagingService.IdentityOf(temp) == identity)) TryDelete(temp);
        }
    }

    private ApplyResult FailWithRollback(
        string stage,
        string error,
        List<string> log,
        string journalPath,
        ApplyJournal journal)
    {
        var target = journal.TargetPath;
        var snapshotPath = journal.SnapshotPath;
        log.Add($"失败：{error}");

        var rollbackSucceeded = false;
        // Before replacement there is nothing to restore; the current file may belong to an external writer.
        if (stage is ApplyStage.Staged or ApplyStage.StagedVerified)
        {
            if (!TryDeleteOwnedStaged(journal, journalPath, Path.GetDirectoryName(target)))
                log.Add("暂存文件无法确认归属或被占用，已保留现场。");
            try
            {
                rollbackSucceeded = journal.BeforeExists
                    ? journal.BeforeSha256 is not null && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))) == journal.BeforeSha256
                    : !File.Exists(target);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            log.Add("未替换目标配置，保留磁盘内容。");
        }
        else
        {
            try
            {
                if (File.Exists(target))
                {
                    var current = ConfigStamp.Read(target);
                    if (!current.MatchesWrite(journal))
                    {
                        log.Add("检测到目标文件已被外部并发修改，放弃用旧快照回滚以保留现场。");
                    }
                    else if (journal.BeforeExists)
                    {
                        if (journal.ReplaceBackupPath is { } backup && File.Exists(backup))
                        {
                            VerifyBackup(journal, target, _workDir);
                            var original = ConfigStamp.Read(backup);
                            if (original.Identity != journal.BeforeFileIdentity || original.Sha256 != journal.BeforeSha256
                                || original.LastWriteUtcTicks != journal.BeforeLastWriteUtcTicks
                                || ConfigStamp.Read(target) != current)
                                throw new IOException("配置或替换备份已变化，已保留现场。");
                            File.Replace(backup, target, null, ignoreMetadataErrors: true);
                            if (ConfigStamp.Read(target) != original)
                                throw new IOException("回滚后的配置与原文件不一致，请核对快照。");
                        }
                        else RestoreSnapshot(journal, current, CancellationToken.None);
                        rollbackSucceeded = true;
                        log.Add("已按快照回滚，并校验哈希与修改时间。");
                    }
                    else
                    {
                        File.Delete(target);
                        rollbackSucceeded = true;
                        log.Add("原本不存在，已删除中途产生的文件。");
                    }
                }
                else if (journal.BeforeExists)
                {
                    log.Add("目标文件不存在，无法回滚；原始现场未被覆盖。");
                }
                else
                {
                    rollbackSucceeded = true;
                }
            }
            catch (Exception ex)
            {
                log.Add($"回滚也失败了：{ex.GetType().Name}: {ex.Message}（快照仍在 {snapshotPath}）");
            }
        }

        if (File.Exists(journalPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<ApplyJournal>(File.ReadAllText(journalPath), JsonOptions);
                if (existing is not null)
                {
                    var closeError = WriteJournal(journalPath, existing with
                    {
                        Stage = rollbackSucceeded ? ApplyStage.RolledBack : ApplyStage.Failed,
                        FinishedUtc = DateTimeOffset.Now,
                        Error = error,
                        Log = log.ToArray(),
                    });
                    if (closeError is not null) log.Add(closeError);
                }
            }
            catch
            {
            }
        }

        return new ApplyResult
        {
            Success = false,
            Stage = stage,
            Error = error,
            OperationId = journal.OperationId,
            JournalPath = journalPath,
            SnapshotPath = snapshotPath,
            RolledBack = rollbackSucceeded,
            Log = log,
        };
    }

    // 仅清理本次原子替换移出的旧文件。独立快照仍保留，供日后撤销。
    internal static void VerifyBackup(ApplyJournal journal, string target, string work)
    {
        var id = journal.OperationId;
        if (string.IsNullOrWhiteSpace(id) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            !journal.BeforeExists || string.IsNullOrEmpty(journal.BeforeFileIdentity) ||
            journal.BeforeSha256 is not { Length: 64 } ||
            !string.Equals(journal.TargetPath, target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(journal.ReplaceBackupPath, Path.Combine(Path.GetDirectoryName(target)!, $".l4d2mods-{id}.bak"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(journal.SnapshotPath, Path.Combine(work, "snapshots", id + ".addonlist.txt"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("替换备份记录与安装位置不匹配。");
        if (LibraryStamp.Read(journal.ReplaceBackupPath!) != new LibraryStamp(journal.BeforeSha256, journal.BeforeFileIdentity)
            || LibraryStamp.Read(journal.SnapshotPath!)?.Digest != journal.BeforeSha256)
            throw new IOException("备份或配置快照已更改，保留原件。");
    }

    internal static void DeleteVerifiedBackup(ApplyJournal journal, string target, string work)
    {
        VerifyBackup(journal, target, work);
        File.Delete(journal.ReplaceBackupPath!);
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static ApplyResult Fail(
        string stage,
        string error,
        List<string> log,
        string operationId,
        string journalPath)
    {
        log.Add($"失败：{error}");
        return new ApplyResult
        {
            Success = false,
            Stage = stage,
            Error = error,
            OperationId = operationId,
            JournalPath = journalPath,
            Log = log,
        };
    }

    private string? WriteJournal(string path, ApplyJournal journal)
    {
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            temp = path + $".{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal, JsonOptions);
                BeforeJournalFlush?.Invoke(journal.Stage);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: journal.Stage != ApplyStage.Prepared);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return $"无法保存配置恢复记录，请检查数据目录的空间和写入权限。{ex.Message}";
        }
    }

    private static string Short(string? sha) =>
        string.IsNullOrEmpty(sha) ? "-" : sha.Length <= 12 ? sha : sha[..12];

    public static ApplyJournal? ReadJournal(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return JsonSerializer.Deserialize<ApplyJournal>(reader.ReadToEnd(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
