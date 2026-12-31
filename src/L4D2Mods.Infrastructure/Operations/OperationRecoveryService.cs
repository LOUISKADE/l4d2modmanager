using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Infrastructure.Operations;

public enum RecoveryItemKind
{
    OverridePatchTransaction = 0,
    AddonListOperation = 1,
    LibraryTransaction = 2,
    InspectionFailure = 3,
    LibraryPreparation = 4,
}

public enum RecoveryItemStatus
{
    Completed = 0,
    RolledBack = 1,
    Recoverable = 2,
    CleanupOnly = 3,
    ExternalModified = 4,
    IncompleteOrCorrupted = 5,
    ActiveInOtherProcess = 6,
}

public sealed record RecoveryCandidate
{
    public required string OperationId { get; init; }
    public required RecoveryItemKind Kind { get; init; }
    public required RecoveryItemStatus Status { get; init; }
    public required string JournalPath { get; init; }
    public string? ChildConfigJournalPath { get; init; }
    public string? ChildConfigOperationId { get; init; }
    public string? Stage { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public required string Summary { get; init; }
    public string? Detail { get; init; }
    public string? LockOwner { get; init; }
    public string? ReviewFile { get; init; }
    internal string? ReviewFingerprint { get; init; }
    // Parent journal ownership and the list that was reviewed are separate facts.
    internal AddonListApplier.ConfigStamp? ReviewedConfig { get; init; }
    public IReadOnlyList<string> ExternalModifiedFiles { get; init; } = Array.Empty<string>();

    public bool RequiresUserAttention => Status is RecoveryItemStatus.Recoverable
        or RecoveryItemStatus.CleanupOnly
        or RecoveryItemStatus.ExternalModified
        or RecoveryItemStatus.IncompleteOrCorrupted
        or RecoveryItemStatus.ActiveInOtherProcess;

    public bool MatchesReview(RecoveryCandidate previous) =>
        Kind == previous.Kind && OperationId == previous.OperationId && Status == previous.Status &&
        Stage == previous.Stage && StartedUtc == previous.StartedUtc && ReviewFingerprint == previous.ReviewFingerprint &&
        ChildConfigOperationId == previous.ChildConfigOperationId && ReviewedConfig == previous.ReviewedConfig &&
        string.Equals(JournalPath, previous.JournalPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ChildConfigJournalPath, previous.ChildConfigJournalPath, StringComparison.OrdinalIgnoreCase);

    public bool CanArchive => Kind == RecoveryItemKind.AddonListOperation &&
        Status == RecoveryItemStatus.ExternalModified && ReviewFingerprint is not null && !CanAutoRecover;

    public bool CanAutoRecover => Status is RecoveryItemStatus.Recoverable or RecoveryItemStatus.CleanupOnly;

    internal bool StillMatchesConfig(string path)
    {
        try { return CanAutoRecover && ReviewedConfig == OperationRecoveryService.ReadConfigForReview(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

public sealed record StartupRecoveryReport
{
    public required string NormalizedInstallRoot { get; init; }
    public required IReadOnlyList<RecoveryCandidate> AllInspected { get; init; }

    public IReadOnlyList<RecoveryCandidate> ActionableItems =>
        AllInspected.Where(i => i.RequiresUserAttention).ToList();

    public bool HasActionableItems => AllInspected.Any(i => i.RequiresUserAttention);
}

public sealed record RecoveryExecutionResult
{
    public required bool Success { get; init; }
    public required RecoveryItemStatus FinalStatus { get; init; }
    public required bool ChangedTargetFiles { get; init; }
    public required bool CleanedUpArtifacts { get; init; }
    public required bool RequiresRefresh { get; init; }
    public string? OperationId { get; init; }
    public string? Message { get; init; }
    public string? LockOwner { get; init; }
    public IReadOnlyList<string> ExternalModifiedFiles { get; init; } = Array.Empty<string>();
}

public sealed record BatchRecoveryResult
{
    public required int Attempted { get; init; }
    public required int Succeeded { get; init; }
    public required int Failed { get; init; }
    public required int SkippedManual { get; init; }
    public required bool RequiresRefresh { get; init; }
    public required IReadOnlyList<RecoveryExecutionResult> Results { get; init; }
}

/// <summary>
/// B2 启动只读自检与用户确认后幂等恢复接口，便于 Desktop 启动协调器注入替身单测。
/// </summary>
public interface IOperationRecoveryService
{
    StartupRecoveryReport InspectReadOnly(GameInstallation installation);

    RecoveryExecutionResult Recover(
        GameInstallation installation,
        RecoveryCandidate candidate,
        bool requireGameStopped = true);

    BatchRecoveryResult RecoverAllSafe(
        GameInstallation installation,
        bool requireGameStopped = true,
        IReadOnlyList<RecoveryCandidate>? reviewed = null);
}

/// <summary>
/// 统一只读扫描父补丁操作（<c>override-journal\*.json</c>）与独立配置操作（<c>journal\*.json</c>），
/// 合并父子记录、过滤其他安装、永不在启动时自动回滚；仅在用户确认后重新获取锁并核验实时磁盘摘要再幂等恢复。
/// </summary>
public sealed class OperationRecoveryService : IOperationRecoveryService
{
    private readonly string _workDir;
    private readonly string? _overrideManifestPath;
    private readonly AddonListApplier _applier;

    public OperationRecoveryService(string? workDirectory = null, string? overrideManifestPath = null)
    {
        _overrideManifestPath = overrideManifestPath is null ? null : Path.GetFullPath(overrideManifestPath);
        _workDir = Path.GetFullPath(workDirectory ?? Path.GetDirectoryName(_overrideManifestPath)
            ?? AddonListApplier.DefaultWorkDirectory);
        _applier = new AddonListApplier(_workDir);
    }

    // Derive paths locally. A journal may select a known legacy name but cannot supply a path.
    private ConflictOverrideService OverrideFor(GameInstallation game, OverridePatchJournal? journal)
    {
        if (_overrideManifestPath is not null) return new ConflictOverrideService(_overrideManifestPath, _workDir);
        var scoped = ConflictOverrideService.ResolveManifestPathForInstallation(game, _workDir);
        const string legacyName = "override_patch_manifest.json";
        var legacy = Path.Combine(_workDir, legacyName);
        var useLegacy = string.Equals(journal?.ManifestFileName, legacyName, StringComparison.OrdinalIgnoreCase)
            || journal?.ManifestFileName is null && !File.Exists(scoped) && File.Exists(legacy);
        return new ConflictOverrideService(useLegacy ? legacy : scoped, _workDir);
    }

    public string WorkDirectory => _workDir;

    public StartupRecoveryReport InspectReadOnly(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);

        try { return InspectJournals(installation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // If a parent journal directory could not be inspected, child configuration
            // records must not be offered as standalone rollback operations.
            return new StartupRecoveryReport
            {
                NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot),
                AllInspected = [new RecoveryCandidate
                {
                    OperationId = "inspection", JournalPath = _workDir, Kind = RecoveryItemKind.InspectionFailure,
                    Status = RecoveryItemStatus.IncompleteOrCorrupted, Summary = "恢复检查未完成",
                    Detail = $"无法完整读取恢复记录。请核对数据目录和访问权限后重新检查。{ex.Message}",
                }],
            };
        }
    }

    private StartupRecoveryReport InspectJournals(GameInstallation installation)
    {
        var normalizedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        var normalizedAddonListPath = GameInstallation.NormalizeInstallRoot(installation.AddonListPath);
        var inspected = new List<RecoveryCandidate>();

        void ReportFailure(string file, Exception error) => inspected.Add(new RecoveryCandidate
        {
            OperationId = Path.GetFileNameWithoutExtension(file), JournalPath = file,
            Kind = RecoveryItemKind.InspectionFailure, Status = RecoveryItemStatus.IncompleteOrCorrupted,
            Summary = "此项恢复检查未完成", Detail = error.Message,
        });

        var claimedChildOpIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedChildPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 先只读扫描父补丁操作日志（override-journal\*.json），认领关联的 addonlist 子日志避免重复展示与重复撤销
        var overrideDir = Path.Combine(_workDir, ConflictOverrideService.OverrideJournalFolderName);
        if (HasJournalDirectory(overrideDir))
        {
            foreach (var file in EnumerateJsonFiles(overrideDir))
            {
                try
                {
                    var candidate = InspectOverrideJournalFile(installation, file, claimedChildOpIds, claimedChildPaths);
                    if (candidate is not null) inspected.Add(candidate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    ReportFailure(file, ex);
                }
            }
        }

        foreach (var item in LibraryFileTransaction.Inspect(_workDir, installation))
        {
            inspected.Add(item);
            if (item.Kind == RecoveryItemKind.LibraryPreparation) continue;
            claimedChildOpIds.Add("library-" + item.OperationId);
            claimedChildPaths.Add(Path.Combine(_workDir, "journal", "library-" + item.OperationId + ".json"));
        }

        // 2. 再只读扫描独立的 addonlist 配置操作日志（journal\*.json）
        var configJournalDir = Path.Combine(_workDir, "journal");
        if (HasJournalDirectory(configJournalDir))
        {
            foreach (var file in EnumerateJsonFiles(configJournalDir))
            {
                try
                {
                    var fullFile = Path.GetFullPath(file);
                    var journal = AddonListApplier.ReadJournal(fullFile);
                    var claimed = claimedChildPaths.Contains(fullFile)
                        || journal is not null && claimedChildOpIds.Contains(journal.OperationId);
                    var backup = InspectReplaceBackup(installation, fullFile, journal);
                    if (backup is not null)
                        inspected.Add(claimed && backup.CanArchive ? backup with { ReviewFingerprint = null } : backup);
                    if (claimed) continue;
                    var candidate = InspectStandaloneConfigJournalFile(
                        installation, journal, normalizedAddonListPath, fullFile, claimedChildOpIds);
                    if (candidate is not null) inspected.Add(candidate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    ReportFailure(file, ex);
                }
            }
        }

        inspected.Sort((a, b) =>
        {
            var byAttention = b.RequiresUserAttention.CompareTo(a.RequiresUserAttention);
            if (byAttention != 0) return byAttention;
            var timeA = a.StartedUtc ?? DateTimeOffset.MinValue;
            var timeB = b.StartedUtc ?? DateTimeOffset.MinValue;
            var byTime = timeB.CompareTo(timeA);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.OperationId, b.OperationId);
        });

        return new StartupRecoveryReport
        {
            NormalizedInstallRoot = normalizedRoot,
            AllInspected = inspected,
        };
    }

    public RecoveryExecutionResult Recover(
        GameInstallation installation,
        RecoveryCandidate candidate,
        bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(candidate);

        try { installation.VerifySessionForWrite(); }
        catch (IOException ex)
        {
            return new RecoveryExecutionResult
            {
                Success = false, FinalStatus = RecoveryItemStatus.ExternalModified, ChangedTargetFiles = false,
                CleanedUpArtifacts = false, RequiresRefresh = true, Message = ex.Message,
            };
        }

        if (candidate.Kind == RecoveryItemKind.InspectionFailure)
            return new RecoveryExecutionResult
            {
                Success = false, FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted, ChangedTargetFiles = false,
                CleanedUpArtifacts = false, RequiresRefresh = false, Message = "请先重新检查恢复记录。",
            };
        if (candidate.Kind is RecoveryItemKind.LibraryTransaction or RecoveryItemKind.LibraryPreparation)
            return LibraryFileTransaction.Recover(_workDir, installation, candidate, requireGameStopped);

        if (candidate.Kind == RecoveryItemKind.OverridePatchTransaction)
        {
            var service = OverrideFor(installation, ConflictOverrideService.ReadOverrideJournal(candidate.JournalPath));
            var res = service.RecoverJournalInternal(installation, candidate.JournalPath, requireGameStopped,
                recoveryFaultInjector: null, reviewed: candidate);
            return new RecoveryExecutionResult
            {
                Success = res.Success,
                FinalStatus = MapOverrideActionToStatus(res.Action),
                ChangedTargetFiles = res.ChangedTargetFiles,
                CleanedUpArtifacts = res.CleanedUpArtifacts,
                RequiresRefresh = res.ChangedTargetFiles || (res.Action == OverrideRecoveryAction.BlockedExternalModification
                    && res.ExternalModifiedFiles.Contains("addonlist.txt")),
                OperationId = res.OperationId ?? candidate.OperationId,
                Message = res.Message,
                LockOwner = res.LockOwner,
                ExternalModifiedFiles = res.ExternalModifiedFiles,
            };
        }

        return RecoverStandaloneConfigJournal(installation, candidate, requireGameStopped);
    }

    public BatchRecoveryResult RecoverAllSafe(
        GameInstallation installation,
        bool requireGameStopped = true,
        IReadOnlyList<RecoveryCandidate>? reviewed = null)
    {
        var report = InspectReadOnly(installation);
        var actionable = report.ActionableItems;
        var results = new List<RecoveryExecutionResult>();
        var attempted = 0;
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;
        var requiresRefresh = false;

        foreach (var item in actionable)
        {
            if (!item.CanAutoRecover || (reviewed is not null && !reviewed.Any(item.MatchesReview)))
            {
                skipped++;
                continue;
            }

            attempted++;
            var res = Recover(installation, item, requireGameStopped);
            results.Add(res);
            requiresRefresh |= res.RequiresRefresh || res.ChangedTargetFiles;
            if (res.Success)
            {
                succeeded++;
            }
            else
            {
                failed++;
            }
        }

        return new BatchRecoveryResult
        {
            Attempted = attempted,
            Succeeded = succeeded,
            Failed = failed,
            SkippedManual = skipped,
            RequiresRefresh = requiresRefresh,
            Results = results,
        };
    }

    private RecoveryCandidate? InspectOverrideJournalFile(
        GameInstallation installation,
        string journalPath,
        HashSet<string> claimedChildOpIds,
        HashSet<string> claimedChildPaths)
    {
        var record = ConflictOverrideService.ReadOverrideJournal(journalPath);
        // Claim children before reading live targets. A sharing violation must
        // never turn a child into an independent rollback.
        if (!string.IsNullOrWhiteSpace(record?.ConfigChildOperationId))
        {
            claimedChildOpIds.Add(record.ConfigChildOperationId);
        }

        if (!string.IsNullOrWhiteSpace(record?.ConfigChildJournalPath))
        {
            try { claimedChildPaths.Add(Path.GetFullPath(record.ConfigChildJournalPath)); } catch { }
        }

        var service = OverrideFor(installation, record);
        var inspection = service.InspectJournalCore(installation, journalPath, record);
        if (!inspection.ParseSucceeded || inspection.Journal is null)
        {
            return new RecoveryCandidate
            {
                OperationId = Path.GetFileNameWithoutExtension(journalPath),
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = Path.GetFullPath(journalPath),
                Summary = "检测到损坏的补丁操作日志",
                Detail = inspection.ConfinementError ?? "JSON 日志无法解析或缺少关键字段，已保留原文件未改动。",
            };
        }

        var j = inspection.Journal;
        // 严格忽略其他安装目录的日志
        if (!inspection.MatchesInstallation)
        {
            return null;
        }

        var kindLabel = j.Kind switch
        {
            OverrideOperationKind.Create => "新建覆盖补丁",
            OverrideOperationKind.Update => "更新覆盖补丁",
            OverrideOperationKind.Clear => "清除覆盖补丁",
            _ => "覆盖补丁操作",
        };
        var childHint = j.ConfigChangePlanned && !string.IsNullOrWhiteSpace(j.ConfigChildOperationId)
            ? $"（已合并关联配置子操作 {j.ConfigChildOperationId}）"
            : string.Empty;

        // 1. 正常终态且无残留临时文件 → 正常历史记录，绝不当故障弹窗
        if (j.Stage == OverridePatchStage.Completed && !inspection.HasLeftoverArtifacts)
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.Completed,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                Summary = $"{kindLabel}已完成{childHint}",
            };
        }

        if (j.Stage == OverridePatchStage.RolledBack && !inspection.HasLeftoverArtifacts)
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.RolledBack,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                Summary = $"{kindLabel}已回滚{childHint}",
            };
        }

        // 2. 路径越界或不合法 → 拒绝操作
        if (!inspection.PathsConfined)
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                Summary = $"{kindLabel}日志路径异常{childHint}",
                Detail = inspection.ConfinementError,
            };
        }

        // 3. 探测其他实例是否正在持锁处理
        if (WriteLock.TryInspectHolder(service.ManifestPath, out var manifestOwner))
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.ActiveInOtherProcess,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                LockOwner = manifestOwner,
                Summary = $"{kindLabel}正由其他实例处理中{childHint}",
                Detail = $"补丁写锁当前持有者：{manifestOwner}",
            };
        }

        if (WriteLock.TryInspectTarget(AddonListApplier.ConfigLockTargetPath(_workDir), installation.AddonListPath, out var configOwner))
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.ActiveInOtherProcess,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                LockOwner = configOwner,
                Summary = $"{kindLabel}关联配置正由其他实例写入中{childHint}",
                Detail = $"配置写锁当前持有者：{configOwner}",
            };
        }

        // A crash can leave owned files after the terminal journal write.
        // Unknown leftovers are for manual review, never a second rollback.
        if (j.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack &&
            inspection.HasLeftoverArtifacts && !service.HasOwnedArtifacts(j))
            return new RecoveryCandidate
            {
                OperationId = j.OperationId, Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.IncompleteOrCorrupted, Stage = j.Stage, StartedUtc = j.StartedUtc,
                JournalPath = journalPath, Summary = "补丁操作已结束，残留文件需要人工核对",
                Detail = "请核对暂存目录或备份后移走残留文件，再重新检查。不会回滚已经完成的补丁。",
                ReviewFile = Path.Combine(service.OverrideJournalDirectory, j.OperationId),
            };

        // 4. 外部改动检查
        if (inspection.ExternalModifiedFiles.Count > 0)
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.ExternalModified,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                ExternalModifiedFiles = inspection.ExternalModifiedFiles,
                Summary = $"{kindLabel}中断后检测到外部改动{childHint}",
                Detail = $"以下文件已偏离记录摘要：{string.Join("、", inspection.ExternalModifiedFiles)}。不会自动覆盖，请人工核对。",
            };
        }

        var allAtAfter = ConflictOverrideService.IsAtAfter(inspection.PatchRelation)
                         && ConflictOverrideService.IsAtAfter(inspection.ManifestRelation)
                         && ConflictOverrideService.IsAtAfter(inspection.ConfigRelation);
        var allAtBefore = ConflictOverrideService.IsAtBefore(inspection.PatchRelation)
                          && ConflictOverrideService.IsAtBefore(inspection.ManifestRelation)
                          && ConflictOverrideService.IsAtBefore(inspection.ConfigRelation);

        if (allAtAfter || allAtBefore)
        {
            var reason = allAtAfter
                ? "三文件均已匹配目标摘要，可安全补齐收口并清理临时文件。"
                : "三文件均保持写入前原态，可安全清理临时文件并关闭未完成日志。";
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.CleanupOnly,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                ReviewFingerprint = inspection.Fingerprint,
                ReviewedConfig = j.ConfigChangePlanned ? ReadConfigForReview(installation.AddonListPath) : null,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                Summary = $"{kindLabel}有待清理的残留日志/临时文件{childHint}",
                Detail = reason,
            };
        }

        // 5. 混合半写态：确认回滚备份是否完整
        if (!inspection.BackupsVerifiedForRollback)
        {
            return new RecoveryCandidate
            {
                OperationId = j.OperationId,
                Kind = RecoveryItemKind.OverridePatchTransaction,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = Path.GetFullPath(journalPath),
                ChildConfigJournalPath = j.ConfigChildJournalPath,
                ChildConfigOperationId = j.ConfigChildOperationId,
                Stage = j.Stage,
                StartedUtc = j.StartedUtc,
                Summary = $"{kindLabel}未完成且回滚依据不完整{childHint}",
                Detail = inspection.BackupError ?? "缺少有效前镜像备份，无法自动回滚，已保留现场。",
            };
        }

        return new RecoveryCandidate
        {
            OperationId = j.OperationId,
            Kind = RecoveryItemKind.OverridePatchTransaction,
            Status = RecoveryItemStatus.Recoverable,
            JournalPath = Path.GetFullPath(journalPath),
            ChildConfigJournalPath = j.ConfigChildJournalPath,
            ChildConfigOperationId = j.ConfigChildOperationId,
            ReviewFingerprint = inspection.Fingerprint,
            ReviewedConfig = j.ConfigChangePlanned ? ReadConfigForReview(installation.AddonListPath) : null,
            Stage = j.Stage,
            StartedUtc = j.StartedUtc,
            Summary = $"{kindLabel}上次未完成（阶段：{j.Stage}），可安全恢复{childHint}",
            Detail = "经实时 SHA-256 核对，相关备份均完整，确认后可幂等回滚至操作前状态。",
        };
    }

    internal static AddonListApplier.ConfigStamp? ReadConfigForReview(string path)
    {
        try { return AddonListApplier.ConfigStamp.Read(path); }
        catch (FileNotFoundException) { return null; }
    }

    // Bind a decision to the file seen during inspection, including for legacy journals.
    // Terminal cleanup only touches side files and does not need to read the live list.
    private static string ConfigReviewFingerprint(ApplyJournal journal, bool hasStaged,
        AddonListApplier.ConfigStamp? target = null)
    {
        var staged = hasStaged ? LibraryStamp.Read(journal.StagedPath!) : null;
        return Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { journal, staged, target })));
    }

    // Archiving keeps every data file, but ends the recovery prompt. Bind that
    // decision to the exact journal, target and both pieces of rollback evidence.
    private string? ArchiveFingerprint(GameInstallation game, string path, ApplyJournal journal)
    {
        var id = journal.OperationId;
        if (string.IsNullOrEmpty(id) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            !string.Equals(path, Path.Combine(_workDir, "journal", id + ".json"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(journal.TargetPath, game.AddonListPath, StringComparison.OrdinalIgnoreCase) ||
            HasConfinedConfigStaged(journal.StagedPath, game.GameDataRoot, out var unsafePath) || unsafePath)
            return null;
        var backup = Path.Combine(game.GameDataRoot, $".l4d2mods-{id}.bak");
        var snapshot = Path.Combine(_workDir, "snapshots", id + ".addonlist.txt");
        if (journal.ReplaceBackupPath is not null && !string.Equals(journal.ReplaceBackupPath, backup, StringComparison.OrdinalIgnoreCase)
            || journal.SnapshotPath is not null && !string.Equals(journal.SnapshotPath, snapshot, StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(Path.GetDirectoryName(snapshot)) &&
               File.GetAttributes(Path.GetDirectoryName(snapshot)!).HasFlag(FileAttributes.ReparsePoint))
            return null;
        return Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            journal, record = LibraryStamp.Read(path), target = ReadConfigForReview(game.AddonListPath),
            backup = LibraryStamp.Read(backup), snapshot = LibraryStamp.Read(snapshot),
        })));
    }

    private const string BackupCleanup = "replace-backup";

    private RecoveryCandidate? InspectReplaceBackup(GameInstallation game, string path, ApplyJournal? journal)
    {
        if (journal?.ReplaceBackupPath is null || journal.Stage is not (ApplyStage.Verified or ApplyStage.RolledBack)
            || !string.Equals(journal.TargetPath, game.AddonListPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(path), journal.OperationId + ".json", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(path), Path.Combine(_workDir, "journal"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(journal.ReplaceBackupPath), game.GameDataRoot, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(journal.ReplaceBackupPath)) return null;
        var item = new RecoveryCandidate
        {
            Kind = RecoveryItemKind.AddonListOperation, Stage = BackupCleanup,
            OperationId = journal.OperationId + "-backup", StartedUtc = journal.StartedUtc,
            JournalPath = path, Status = RecoveryItemStatus.CleanupOnly,
            Summary = "配置替换备份", Detail = "只清理已核对的替换副本，保留撤销快照和当前配置。",
        };
        try
        {
            AddonListApplier.VerifyBackup(journal, game.AddonListPath, _workDir);
            // An unidentifiable but matching backup remains on disk, never offered for automatic deletion.
            if (string.IsNullOrEmpty(journal.BeforeFileIdentity)) return null;
            return item with { ReviewFingerprint = ConfigReviewFingerprint(journal, false), ReviewFile = journal.ReplaceBackupPath };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return item with
            {
                Status = RecoveryItemStatus.ExternalModified, Detail = ex.Message,
                ReviewFile = journal.ReplaceBackupPath, ReviewFingerprint = ArchiveFingerprint(game, path, journal),
            };
        }
    }

    private RecoveryCandidate? InspectStandaloneConfigJournalFile(
        GameInstallation installation,
        ApplyJournal? journal,
        string normalizedAddonListPath,
        string journalPath,
        HashSet<string> claimedChildOpIds)
    {
        if (journal is null
            || string.IsNullOrWhiteSpace(journal.OperationId)
            || string.IsNullOrWhiteSpace(journal.TargetPath)
            || string.IsNullOrWhiteSpace(journal.Stage))
        {
            return new RecoveryCandidate
            {
                OperationId = Path.GetFileNameWithoutExtension(journalPath),
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = journalPath,
                Summary = "检测到损坏的 addonlist 配置操作日志",
                Detail = $"日志 {Path.GetFileName(journalPath)} 无法解析或缺少必需字段，已保留原文件未改动。",
            };
        }

        if (claimedChildOpIds.Contains(journal.OperationId))
        {
            return null;
        }

        // 按目标路径（及可选的 NormalizedInstallRoot）严格过滤其他安装目录
        string normalizedTarget;
        try
        {
            normalizedTarget = GameInstallation.NormalizeInstallRoot(journal.TargetPath);
        }
        catch
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                Summary = "配置操作日志的目标路径无效",
                Detail = $"无法规范化目标路径：{journal.TargetPath}",
            };
        }

        if (!string.Equals(normalizedTarget, normalizedAddonListPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var targetDir = Path.GetDirectoryName(installation.AddonListPath);
        var hasLeftoverStaged = HasConfinedConfigStaged(journal.StagedPath, targetDir, out var stagedUnsafe);

        // 1. 正常终态且无残留暂存 → 正常历史记录，零弹窗
        if (journal.Stage == ApplyStage.NotApplied && !hasLeftoverStaged && !stagedUnsafe) return null;

        if (journal.Stage == ApplyStage.Verified && !hasLeftoverStaged && !stagedUnsafe)
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.Completed,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                Summary = "addonlist.txt 写入已完成",
            };
        }

        if (journal.Stage == ApplyStage.RolledBack && !hasLeftoverStaged && !stagedUnsafe)
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.RolledBack,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                Summary = "addonlist.txt 写入已回滚",
            };
        }

        if (stagedUnsafe)
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.IncompleteOrCorrupted,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                Summary = "配置操作日志包含越界暂存路径",
                Detail = $"已拒绝处理受控目录外的暂存路径：{journal.StagedPath}",
            };
        }

        // 2. 探测配置写锁是否由其他实例持有
        if (WriteLock.TryInspectTarget(AddonListApplier.ConfigLockTargetPath(_workDir), installation.AddonListPath, out var lockOwner))
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.ActiveInOtherProcess,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                LockOwner = lockOwner,
                Summary = "addonlist.txt 配置写入正由其他实例处理中",
                Detail = $"写锁持有者：{lockOwner}",
            };
        }

        if (hasLeftoverStaged && !AddonListApplier.OwnsStaged(journal, journalPath, targetDir))
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId, Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.ExternalModified, JournalPath = journalPath,
                Stage = journal.Stage, StartedUtc = journal.StartedUtc, ReviewFile = journal.StagedPath,
                Summary = "配置暂存文件归属不明",
                Detail = "暂存文件与写入记录不符或缺少原始身份信息，已保留。请核对并移走文件后重新检查。",
            };
        }

        // A verified apply has consumed the staged file. Only rollback can
        // leave a verified, owned temporary file at the original path.
        if (journal.Stage == ApplyStage.RolledBack && hasLeftoverStaged)
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.CleanupOnly,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                ReviewFingerprint = ConfigReviewFingerprint(journal, hasLeftoverStaged),
                Summary = "已完成的 addonlist.txt 写入存在残留暂存文件",
                Detail = "目标配置已完整收口，仅需清理残留的临时暂存文件。",
            };
        }

        // 3. 未完成阶段：实时核对磁盘 addonlist.txt 摘要
        var actual = ReadConfigForReview(installation.AddonListPath);
        RecoveryCandidate External(string reason) => new()
        {
            OperationId = journal.OperationId, Kind = RecoveryItemKind.AddonListOperation,
            Status = RecoveryItemStatus.ExternalModified, JournalPath = journalPath, Stage = journal.Stage,
            StartedUtc = journal.StartedUtc, ExternalModifiedFiles = ["addonlist.txt"],
            Summary = "配置操作需手动核对，禁止自动覆盖", Detail = reason,
            ReviewFingerprint = hasLeftoverStaged ? null : ArchiveFingerprint(installation, journalPath, journal),
            ReviewedConfig = actual,
        };
        if (AddonListApplier.ReviewBarrier(journal, installation.AddonListPath, _workDir) is { } reason)
            return External(reason);
        var matchesBefore = MatchesConfigDigest(actual, journal.BeforeExists, journal.BeforeSha256);
        var matchesAfter = MatchesConfigDigest(actual, expectedExists: true, journal.AfterSha256);

        if (matchesBefore)
        {
            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.CleanupOnly,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                ReviewFingerprint = ConfigReviewFingerprint(journal, hasLeftoverStaged, actual),
                Summary = $"addonlist.txt 写入在 {journal.Stage} 阶段中断（原配置未改动）",
                Detail = "磁盘配置仍与写入前一致，确认后仅清理暂存并关闭日志。",
            };
        }

        if (matchesAfter)
        {
            if (journal.BeforeExists)
            {
                var snapshotDir = Path.Combine(_workDir, "snapshots");
                if (string.IsNullOrWhiteSpace(journal.SnapshotPath)
                    || !AddonListApplier.IsPathWithinDirectory(journal.SnapshotPath, snapshotDir)
                    || !File.Exists(journal.SnapshotPath))
                {
                    return new RecoveryCandidate
                    {
                        OperationId = journal.OperationId,
                        Kind = RecoveryItemKind.AddonListOperation,
                        Status = RecoveryItemStatus.IncompleteOrCorrupted,
                        JournalPath = journalPath,
                        Stage = journal.Stage,
                        StartedUtc = journal.StartedUtc,
                        Summary = "未完成的 addonlist.txt 操作缺少回滚快照",
                        Detail = "快照文件缺失或路径越界，无法安全回滚。",
                    };
                }

                var snap = ConflictOverrideService.CaptureFileState(journal.SnapshotPath);
                if (!string.Equals(snap.Sha256, journal.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new RecoveryCandidate
                    {
                        OperationId = journal.OperationId,
                        Kind = RecoveryItemKind.AddonListOperation,
                        Status = RecoveryItemStatus.IncompleteOrCorrupted,
                        JournalPath = journalPath,
                        Stage = journal.Stage,
                        StartedUtc = journal.StartedUtc,
                        Summary = "未完成的 addonlist.txt 操作快照摘要不符",
                        Detail = "快照已被损坏或篡改，已保留当前配置未作改动。",
                    };
                }
            }

            return new RecoveryCandidate
            {
                OperationId = journal.OperationId,
                Kind = RecoveryItemKind.AddonListOperation,
                Status = RecoveryItemStatus.Recoverable,
                JournalPath = journalPath,
                Stage = journal.Stage,
                StartedUtc = journal.StartedUtc,
                ReviewFingerprint = ConfigReviewFingerprint(journal, hasLeftoverStaged, actual),
                Summary = $"addonlist.txt 写入未完成（阶段：{journal.Stage}），可安全回滚",
                Detail = "经实时 SHA-256 核对，磁盘配置为本次写入内容且快照完整，确认后可安全回滚到写入前状态。",
            };
        }

        return External("当前清单与写入前后版本均不一致，已保留外部修改。");
    }

    // Explicit acknowledgement only. Keep the complete journal, displaced version and snapshot.
    // This never applies to child transactions, active writers or unverified staging files.
    public bool ArchiveReviewedConflict(GameInstallation game, RecoveryCandidate reviewed)
    {
        try
        {
            if (!reviewed.CanArchive || !InspectReadOnly(game).ActionableItems.Any(c => c.CanArchive && c.MatchesReview(reviewed)))
                return false;
            using var gate = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "archive-config", game.AddonListPath);
            if (!gate.IsHeld || !SteamLocator.IsGameConfirmedStopped()) return false;
            game.VerifySessionForWrite();
            var path = reviewed.JournalPath;
            var journal = AddonListApplier.ReadJournal(path);
            if (journal is null || ArchiveFingerprint(game, path, journal) != reviewed.ReviewFingerprint)
                return false;
            File.Move(path, path + ".reviewed");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private RecoveryExecutionResult RecoverStandaloneConfigJournal(
        GameInstallation installation,
        RecoveryCandidate candidate,
        bool requireGameStopped)
    {
        var journalPath = candidate.JournalPath;
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.Recoverable,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                Message = "L4D2 正在运行，请先退出游戏后再执行恢复。",
            };
        }

        using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "startup-recover-addonlist", installation.AddonListPath);
        if (!configLock.IsHeld)
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.ActiveInOtherProcess,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                LockOwner = configLock.OwnerInfo,
                Message = $"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），请稍后重试。",
            };
        }

        var journal = AddonListApplier.ReadJournal(journalPath);
        if (journal is null || string.IsNullOrWhiteSpace(journal.TargetPath))
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                Message = "配置操作日志损坏或无法解析，已保留现场。",
            };
        }

        if (candidate.Stage == BackupCleanup)
        {
            var rejected = new RecoveryExecutionResult
            {
                Success = false, FinalStatus = RecoveryItemStatus.ExternalModified,
                OperationId = candidate.OperationId, RequiresRefresh = true,
                ChangedTargetFiles = false, CleanedUpArtifacts = false,
                Message = "替换备份已变化或正在使用，请复查。",
            };
            var current = InspectReplaceBackup(installation, journalPath, journal);
            if (current is null || !current.CanAutoRecover || !current.MatchesReview(candidate)) return rejected;
            try
            {
                installation.VerifySessionForWrite();
                AddonListApplier.DeleteVerifiedBackup(journal, installation.AddonListPath, _workDir);
                return rejected with
                {
                    Success = true, FinalStatus = RecoveryItemStatus.Completed,
                    CleanedUpArtifacts = true, RequiresRefresh = false,
                    Message = "已清理配置替换副本，保留当前配置与撤销快照。",
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return rejected with { Message = ex.Message };
            }
        }

        var normalizedAddonListPath = GameInstallation.NormalizeInstallRoot(installation.AddonListPath);
        string normalizedTarget;
        try
        {
            normalizedTarget = GameInstallation.NormalizeInstallRoot(journal.TargetPath);
        }
        catch
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                OperationId = journal.OperationId,
                Message = "日志目标路径无效，已拒绝恢复。",
            };
        }

        if (!string.Equals(normalizedTarget, normalizedAddonListPath, StringComparison.OrdinalIgnoreCase))
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                OperationId = journal.OperationId,
                Message = "日志目标路径与当前游戏目录不匹配，拒绝跨目录操作。",
            };
        }

        var targetDir = Path.GetDirectoryName(installation.AddonListPath);
        var hasLeftoverStaged = HasConfinedConfigStaged(journal.StagedPath, targetDir, out var stagedUnsafe);
        if (stagedUnsafe)
        {
            return new RecoveryExecutionResult
            {
                Success = false,
                FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                RequiresRefresh = false,
                OperationId = journal.OperationId,
                Message = "日志包含越界暂存路径，已拒绝处理。",
            };
        }

        var stale = new RecoveryExecutionResult
        {
            Success = false, ChangedTargetFiles = false, CleanedUpArtifacts = false,
            RequiresRefresh = true, OperationId = journal.OperationId,
            FinalStatus = RecoveryItemStatus.ExternalModified, Message = "配置或暂存记录已变化，请重新检查后再确认。",
        };
        // 已收尾且无残留时重试无需做任何写入。其他情况只能执行刚刚确认的操作。
        var closed = journal.Stage is ApplyStage.Verified or ApplyStage.RolledBack;
        AddonListApplier.ConfigStamp? actual = null;
        var matchesBefore = false;
        if (journal.Stage == ApplyStage.NotApplied || (!closed && AddonListApplier.ReviewBarrier(journal, installation.AddonListPath, _workDir) is not null)) return stale;
        if (hasLeftoverStaged || !closed)
        {
            try
            {
                if (!candidate.CanAutoRecover || candidate.OperationId != journal.OperationId ||
                    (hasLeftoverStaged && !AddonListApplier.OwnsStaged(journal, journalPath, targetDir)))
                    return stale;
                if (!closed)
                {
                    actual = ReadConfigForReview(installation.AddonListPath);
                    matchesBefore = MatchesConfigDigest(actual, journal.BeforeExists, journal.BeforeSha256);
                    if (!matchesBefore && !MatchesConfigDigest(actual, expectedExists: true, journal.AfterSha256))
                        return stale with
                        {
                            ExternalModifiedFiles = ["addonlist.txt"],
                            RequiresRefresh = false,
                            Message = "addonlist.txt 已被外部修改，已取消自动回滚以保留现场。",
                        };
                }
                if (candidate.ReviewFingerprint != ConfigReviewFingerprint(journal, hasLeftoverStaged, actual))
                    return stale;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return stale with { Message = $"无法复查配置或暂存文件。{ex.Message}" };
            }
        }

        // 终态幂等处理
        if (closed)
        {
            if (!hasLeftoverStaged)
            {
                return new RecoveryExecutionResult
                {
                    Success = true,
                    FinalStatus = journal.Stage == ApplyStage.Verified ? RecoveryItemStatus.Completed : RecoveryItemStatus.RolledBack,
                    ChangedTargetFiles = false,
                    CleanedUpArtifacts = false,
                    RequiresRefresh = false,
                    OperationId = journal.OperationId,
                    Message = "该配置操作已完成收口，无需重复恢复。",
                };
            }

            if (!AddonListApplier.TryDeleteOwnedStaged(journal, journalPath, targetDir))
                return stale with { Message = "暂存文件已发生变化或被占用，请重新检查。" };
            return new RecoveryExecutionResult
            {
                Success = true,
                FinalStatus = journal.Stage == ApplyStage.Verified ? RecoveryItemStatus.Completed : RecoveryItemStatus.RolledBack,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = true,
                RequiresRefresh = false,
                OperationId = journal.OperationId,
                Message = "已清理已完成配置操作的残留暂存文件。",
            };
        }

        if (matchesBefore)
        {
            var cleanupRes = _applier.RevertWithLockHeld(journalPath, installation.AddonListPath,
                reviewedTarget: actual, reviewedMissing: actual is null, requireGameStopped: requireGameStopped, session: installation, expectedJournal: journal);
            return new RecoveryExecutionResult
            {
                Success = cleanupRes.Success,
                FinalStatus = cleanupRes.Success ? RecoveryItemStatus.RolledBack : RecoveryItemStatus.IncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = hasLeftoverStaged,
                RequiresRefresh = false,
                OperationId = journal.OperationId,
                Message = cleanupRes.Success ? "磁盘配置保持原态，已清理残留暂存并关闭未完成日志。" : cleanupRes.Error,
            };
        }

        // 清理临时文件的确认不能升级成对游戏配置的回滚。
        if (candidate.Status != RecoveryItemStatus.Recoverable) return stale;
        // matchesAfter：调用锁内回滚恢复原配置
        var revert = _applier.RevertWithLockHeld(journalPath, installation.AddonListPath, reviewedTarget: actual, requireGameStopped: requireGameStopped, session: installation, expectedJournal: journal);
        return new RecoveryExecutionResult
        {
            Success = revert.Success,
            FinalStatus = revert.Success ? RecoveryItemStatus.RolledBack : RecoveryItemStatus.IncompleteOrCorrupted,
            ChangedTargetFiles = revert.RolledBack,
            CleanedUpArtifacts = revert.Success && hasLeftoverStaged,
            RequiresRefresh = revert.RolledBack,
            OperationId = journal.OperationId,
            Message = revert.Success ? "已将未完成的 addonlist.txt 写入安全回滚到操作前快照。" : revert.Error,
        };
    }

    private static bool MatchesConfigDigest(AddonListApplier.ConfigStamp? actual, bool expectedExists, string? expectedSha256) =>
        expectedExists
            ? actual is not null && string.Equals(actual.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase)
            : actual is null;

    private static bool HasConfinedConfigStaged(string? stagedPath, string? targetDir, out bool isUnsafe)
    {
        isUnsafe = false;
        if (string.IsNullOrWhiteSpace(stagedPath))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetDir) || !AddonListApplier.IsPathWithinDirectory(stagedPath, targetDir))
        {
            isUnsafe = true;
            return false;
        }

        var fileName = Path.GetFileName(stagedPath);
        if (!fileName.StartsWith(".l4d2mods-", StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            isUnsafe = true;
            return false;
        }

        return File.Exists(stagedPath);
    }

    private static RecoveryItemStatus MapOverrideActionToStatus(OverrideRecoveryAction action) => action switch
    {
        OverrideRecoveryAction.AlreadyClean => RecoveryItemStatus.Completed,
        OverrideRecoveryAction.FinalizedCompleted => RecoveryItemStatus.Completed,
        OverrideRecoveryAction.CleanedUpBefore => RecoveryItemStatus.RolledBack,
        OverrideRecoveryAction.RolledBackToBefore => RecoveryItemStatus.RolledBack,
        OverrideRecoveryAction.BlockedExternalModification => RecoveryItemStatus.ExternalModified,
        OverrideRecoveryAction.BlockedIncompleteOrCorrupted => RecoveryItemStatus.IncompleteOrCorrupted,
        OverrideRecoveryAction.BlockedLockHeld => RecoveryItemStatus.ActiveInOtherProcess,
        _ => RecoveryItemStatus.IncompleteOrCorrupted,
    };

    internal static bool HasJournalDirectory(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
                throw new IOException($"恢复目录被文件占用：{Path.GetFileName(path)}");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static IEnumerable<string> EnumerateJsonFiles(string directory) =>
        Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase);
}
