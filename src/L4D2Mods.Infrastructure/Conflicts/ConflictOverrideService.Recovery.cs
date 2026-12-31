using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Conflicts;

public sealed partial class ConflictOverrideService
{
    /// <summary>
    /// 按父操作日志执行幂等崩溃恢复（重新按规范锁序 Lock 1 → Lock 2 获取锁并实时核验磁盘三文件 SHA-256）。
    /// </summary>
    public OverrideRecoveryResult RecoverJournal(
        GameInstallation installation,
        string journalPath,
        bool requireGameStopped = true) =>
        RecoverJournalInternal(installation, journalPath, requireGameStopped, recoveryFaultInjector: null);

    internal OverrideRecoveryResult RecoverJournalInternal(
        GameInstallation installation,
        string journalPath,
        bool requireGameStopped,
        Action<RecoveryCheckpoint>? recoveryFaultInjector,
        RecoveryCandidate? reviewed = null)
    {
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedGameRunning,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                Message = "L4D2 正在运行，请先退出游戏后再执行恢复。",
            };
        }

        using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override-recover");
        if (!manifestLock.IsHeld)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedLockHeld,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                LockOwner = manifestLock.OwnerInfo,
                Message = $"另一个进程正在操作覆盖补丁（{manifestLock.OwnerInfo}），请稍后重试。",
            };
        }

        using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-recover-addonlist", installation.AddonListPath);
        if (!configLock.IsHeld)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedLockHeld,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                LockOwner = configLock.OwnerInfo,
                Message = $"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），请稍后重试。",
            };
        }

        return RecoverJournalWithLocksHeld(installation, journalPath, recoveryFaultInjector, reviewed: reviewed, requireGameStopped: requireGameStopped);
    }

    public static OverridePatchJournal? ReadOverrideJournal(string journalPath)
    {
        try
        {
            if (!File.Exists(journalPath))
            {
                return null;
            }

            using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return JsonSerializer.Deserialize<OverridePatchJournal>(reader.ReadToEnd(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal enum FileMatchRelation
    {
        MatchesBefore = 0,
        MatchesAfter = 1,
        MatchesBoth = 2,
        ExternalModified = 3,
    }

    internal sealed record OverrideJournalInspection
    {
        public string? Fingerprint { get; init; }
        public ApplyJournal? Child { get; init; }
        public required bool ParseSucceeded { get; init; }
        public OverridePatchJournal? Journal { get; init; }
        public required bool MatchesInstallation { get; init; }
        public required bool PathsConfined { get; init; }
        public string? ConfinementError { get; init; }
        public required bool HasLeftoverArtifacts { get; init; }
        public required bool BackupsVerifiedForRollback { get; init; }
        public string? BackupError { get; init; }
        public FileMatchRelation PatchRelation { get; init; }
        public FileMatchRelation ManifestRelation { get; init; }
        public FileMatchRelation ConfigRelation { get; init; }
        public IReadOnlyList<string> ExternalModifiedFiles { get; init; } = Array.Empty<string>();
    }

    internal OverrideJournalInspection InspectJournalCore(GameInstallation installation, string journalPath, OverridePatchJournal? journal = null)
    {
        journal ??= ReadOverrideJournal(journalPath);
        if (journal is null
            || journal.SchemaVersion != 1
            || string.IsNullOrWhiteSpace(journal.OperationId)
            || string.IsNullOrWhiteSpace(journal.NormalizedInstallRoot)
            || journal.Log is null || !Enum.IsDefined(journal.Kind)
            || journal.Stage is not (OverridePatchStage.Prepared or OverridePatchStage.Staged
                or OverridePatchStage.ConfigWritten or OverridePatchStage.PatchApplied
                or OverridePatchStage.ManifestWritten or OverridePatchStage.Completed
                or OverridePatchStage.RolledBack or OverridePatchStage.Failed)
            || journal.PatchBefore?.IsValid != true || journal.PatchAfter?.IsValid != true
            || journal.ManifestBefore?.IsValid != true || journal.ManifestAfter?.IsValid != true
            || journal.ConfigBefore?.IsValid != true || journal.ConfigAfter?.IsValid != true)
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = false,
                MatchesInstallation = true,
                PathsConfined = false,
                ConfinementError = "父操作日志损坏或缺少必需字段。",
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var expectedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        if (!string.Equals(journal.NormalizedInstallRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = true,
                Journal = journal,
                MatchesInstallation = false,
                PathsConfined = true,
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var confinementError = !string.Equals(Path.GetFullPath(journalPath),
            Path.Combine(OverrideJournalDirectory, journal.OperationId + ".json"), StringComparison.OrdinalIgnoreCase)
            ? "补丁日志与操作编号不匹配。" : ValidateJournalPathConfinement(journal, installation, _manifestPath);
        if (confinementError is not null)
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = true,
                Journal = journal,
                MatchesInstallation = true,
                PathsConfined = false,
                ConfinementError = confinementError,
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        var hasLeftovers = HasConfinedLeftoverArtifacts(journal, installation);
        // Closed history cannot authorize changing a live file. Avoid hashing the same
        // VPK for every previous edit when the user opens the recovery panel.
        if (journal.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack && !hasLeftovers)
            return new OverrideJournalInspection
            {
                ParseSucceeded = true, Journal = journal, MatchesInstallation = true, PathsConfined = true,
                HasLeftoverArtifacts = false, BackupsVerifiedForRollback = false,
            };

        var patchRel = ClassifyFileRelation(CaptureFileState(patchPath, out var patchId), journal.PatchBefore, journal.PatchAfter);
        var manifestRel = ClassifyFileRelation(CaptureFileState(_manifestPath, out var rulesId), journal.ManifestBefore, journal.ManifestAfter);
        var configRel = ClassifyFileRelation(CaptureFileState(installation.AddonListPath, out var configId), journal.ConfigBefore, journal.ConfigAfter);

        var external = new List<string>();
        if (patchRel == FileMatchRelation.ExternalModified) external.Add(PatchFileName);
        if (manifestRel == FileMatchRelation.ExternalModified) external.Add(Path.GetFileName(_manifestPath));
        if (configRel == FileMatchRelation.ExternalModified) external.Add("addonlist.txt");

        ApplyJournal? child = null;
        if (journal.ConfigChangePlanned && File.Exists(journal.ConfigChildJournalPath))
        {
            child = AddonListApplier.ReadJournal(journal.ConfigChildJournalPath!);
            if (child is null || child.OperationId != journal.ConfigChildOperationId ||
                child.BeforeExists != journal.ConfigBefore.Exists || child.BeforeSha256 != journal.ConfigBefore.Sha256 ||
                child.AfterSha256 != journal.ConfigAfter.Sha256 ||
                !string.Equals(child.TargetPath, installation.AddonListPath, StringComparison.OrdinalIgnoreCase) ||
                AddonListApplier.ReviewBarrier(child, installation.AddonListPath, _workDir) is not null)
                external.Add("addonlist.txt (需核对配置子操作和替换备份)");
        }

        if (journal.ConfigChangePlanned && configRel == FileMatchRelation.MatchesAfter &&
            child is null or { Stage: ApplyStage.NotApplied })
            external.Add("addonlist.txt (缺少对应的配置子操作)");
        var backupError = ValidateRollbackBackups(journal, child, patchRel, manifestRel, configRel);

        return new OverrideJournalInspection
        {
            ParseSucceeded = true,
            Journal = journal,
            MatchesInstallation = true,
            PathsConfined = true,
            Child = child,
            Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                journal, child, manifest = _manifestPath, patchRel, manifestRel, configRel, patchId, rulesId, configId,
            }))),
            HasLeftoverArtifacts = hasLeftovers,
            BackupsVerifiedForRollback = backupError is null,
            BackupError = backupError,
            PatchRelation = patchRel,
            ManifestRelation = manifestRel,
            ConfigRelation = configRel,
            ExternalModifiedFiles = external,
        };
    }

    internal OverrideRecoveryResult RecoverJournalWithLocksHeld(
        GameInstallation installation,
        string journalPath,
        Action<RecoveryCheckpoint>? recoveryFaultInjector,
        bool preferRollbackOnFailure = false,
        string? failureReason = null,
        RecoveryCandidate? reviewed = null,
        bool requireGameStopped = true)
    {
        void CheckRestore()
        {
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                throw new IOException("无法确认游戏已退出，已保留补丁和恢复记录。");
            if (!preferRollbackOnFailure) installation.VerifySessionForWrite();
        }

        var log = new List<string>();
        var inspection = InspectJournalCore(installation, journalPath);

        if (!inspection.ParseSucceeded || inspection.Journal is null)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                Message = inspection.ConfinementError ?? "父操作日志无法解析，已保留现场未作改动。",
            };
        }

        var journal = inspection.Journal;
        if (!inspection.MatchesInstallation)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = "日志归属的游戏目录与当前安装不一致，拒绝跨目录操作。",
            };
        }

        if (!inspection.PathsConfined)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = inspection.ConfinementError ?? "日志包含越界路径，已拒绝恢复并保留现场。",
            };
        }

        // 正常终态且无残留临时/备份文件：严格幂等零操作
        if (journal.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack
            && !inspection.HasLeftoverArtifacts)
        {
            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.AlreadyClean,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = "该操作已完成收口，无需额外恢复。",
            };
        }

        // 任一文件被外部修改：拒绝自动覆写，保留现场
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
            return new OverrideRecoveryResult
            {
                Success = false, Action = OverrideRecoveryAction.BlockedGameRunning, ChangedTargetFiles = false,
                CleanedUpArtifacts = false, OperationId = journal.OperationId,
                Message = "无法确认游戏已退出，请退出后重新核对恢复记录。",
            };

        if (inspection.ExternalModifiedFiles.Count > 0)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedExternalModification,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                ExternalModifiedFiles = inspection.ExternalModifiedFiles,
                Message = $"检测到外部改动（{string.Join("、", inspection.ExternalModifiedFiles)}），已停止自动恢复以保留现场。",
            };
        }

        // A mixed rollback restores the manifest and VPK first. Reject an outdated
        // confirmation before touching either, then recheck in the child operation.
        if (reviewed is not null &&
            (reviewed.ReviewFingerprint != inspection.Fingerprint || !reviewed.CanAutoRecover ||
             journal.ConfigChangePlanned && !reviewed.StillMatchesConfig(installation.AddonListPath)))
            return new OverrideRecoveryResult
            {
                Success = false, Action = OverrideRecoveryAction.BlockedExternalModification,
                ChangedTargetFiles = false, CleanedUpArtifacts = false, OperationId = journal.OperationId,
                ExternalModifiedFiles = ["addonlist.txt"],
                Message = "核对后补丁、规则或配置已变化，请重新检查后再确认。",
            };

        var allAtAfter = IsAtAfter(inspection.PatchRelation)
                         && IsAtAfter(inspection.ManifestRelation)
                         && IsAtAfter(inspection.ConfigRelation);
        var allAtBefore = IsAtBefore(inspection.PatchRelation)
                          && IsAtBefore(inspection.ManifestRelation)
                          && IsAtBefore(inspection.ConfigRelation);

        if (!preferRollbackOnFailure)
        {
            try { installation.VerifySessionForWrite(); }
            catch (IOException ex) { return RejectReview(ex.Message); }
        }

        OverrideRecoveryResult RejectReview(string reason) => new()
        {
            Success = false, Action = OverrideRecoveryAction.BlockedExternalModification,
            ChangedTargetFiles = false, CleanedUpArtifacts = false, OperationId = journal.OperationId, Message = reason,
        };

        OverrideRecoveryResult RemainingFiles(bool changed) => new()
        {
            Success = false, Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
            ChangedTargetFiles = changed, CleanedUpArtifacts = false, OperationId = journal.OperationId,
            Message = "已核对目标并关闭事务。部分残留文件被占用或无法证明归属，请人工核对后移走。",
        };

        // 情况 A：三文件均已处于本次写入的目标态（且并非由提交期异常强制回滚）→ 补齐收口 Completed + 清理残留
        if (allAtAfter && !preferRollbackOnFailure && journal.Stage != OverridePatchStage.RolledBack)
        {
            if (journal.ConfigChangePlanned && !string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath))
            {
                if (inspection.Child is null || !new AddonListApplier(_workDir).FinalizeVerifiedWithLockHeld(
                    journal.ConfigChildJournalPath, installation.AddonListPath, inspection.Child))
                    return new OverrideRecoveryResult
                    {
                        Success = false, Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                        ChangedTargetFiles = false, CleanedUpArtifacts = false, OperationId = journal.OperationId,
                        Message = "无法核对关联的配置操作，已保留现场。",
                    };
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            if (journal.Stage != OverridePatchStage.Completed)
            {
                log.Add("恢复核验确认三文件已全部匹配目标摘要，已补齐收口为 Completed。");
                WriteOverrideJournalAtomic(journalPath, journal with
                {
                    Stage = OverridePatchStage.Completed,
                    FinishedUtc = journal.FinishedUtc ?? DateTimeOffset.UtcNow,
                    Log = journal.Log.Concat(log).ToArray(),
                });
            }

            if (HasConfinedLeftoverArtifacts(journal, installation))
                return RemainingFiles(false);
            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.FinalizedCompleted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "已核验三文件均已完整生效，并清理残留临时文件。",
                Log = log,
            };
        }

        // 情况 B：三文件均仍处于写入前原态 → 仅清理残留并标记 RolledBack
        if (allAtBefore)
        {
            if (journal.ConfigChangePlanned
                && !string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath)
                && File.Exists(journal.ConfigChildJournalPath))
            {
                var child = inspection.Child;
                if (child is not null && child.Stage is not (ApplyStage.Verified or ApplyStage.RolledBack or ApplyStage.NotApplied))
                {
                    var childResult = new AddonListApplier(_workDir).RevertWithLockHeld(
                        journal.ConfigChildJournalPath,
                        installation.AddonListPath, reviewedTarget: reviewed?.ReviewedConfig,
                        reviewedMissing: reviewed is { ReviewedConfig: null }, requireGameStopped: requireGameStopped,
                        session: preferRollbackOnFailure ? null : installation, expectedJournal: child);
                    if (!childResult.Success)
                        return new OverrideRecoveryResult
                        {
                            Success = false, Action = OverrideRecoveryAction.BlockedExternalModification,
                            ChangedTargetFiles = false, CleanedUpArtifacts = false, OperationId = journal.OperationId,
                            Message = childResult.Error ?? "配置子操作未收口，已保留待核对文件。",
                        };
                }
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            if (journal.Stage != OverridePatchStage.RolledBack)
            {
                log.Add("恢复核验确认目标文件均处于写入前原态，已清理残留并标记为已回滚。");
                WriteOverrideJournalAtomic(journalPath, journal with
                {
                    Stage = OverridePatchStage.RolledBack,
                    FinishedUtc = journal.FinishedUtc ?? DateTimeOffset.UtcNow,
                    Error = failureReason ?? journal.Error,
                    Log = journal.Log.Concat(log).ToArray(),
                });
            }

            if (HasConfinedLeftoverArtifacts(journal, installation))
                return RemainingFiles(false);
            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.CleanedUpBefore,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "磁盘文件保持在写入前原状态，已清理未完成操作的临时残留。",
                Log = log,
            };
        }

        // 情况 C：混合半写态 → 回滚至 Before 之前，必须先核验全部所需备份完整且哈希吻合
        if (journal.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack ||
            reviewed is not null && reviewed.Status != RecoveryItemStatus.Recoverable)
            return RejectReview("本次仅确认清理，不能回滚文件。请重新检查。");
        if (!inspection.BackupsVerifiedForRollback)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = inspection.BackupError ?? "恢复所需的前镜像备份缺失或摘要不符，已保留现场未做部分回滚。",
            };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        var changedAnyTarget = false;

        try
        {
            // 1) 回滚清单（如当前为 After）
            if (inspection.ManifestRelation == FileMatchRelation.MatchesAfter)
            {
                RestoreFileFromBeforeBackup(_manifestPath, journal.ManifestBefore, journal.ManifestAfter, journal.ManifestBackupPath, CheckRestore);
                changedAnyTarget = true;
                log.Add("已按前镜像备份恢复规则清单。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterManifestRestored);
            }

            // 2) 回滚补丁 VPK（如当前为 After）
            if (inspection.PatchRelation == FileMatchRelation.MatchesAfter)
            {
                RestoreFileFromBeforeBackup(patchPath, journal.PatchBefore, journal.PatchAfter, journal.PatchBackupPath, CheckRestore);
                changedAnyTarget = true;
                log.Add("已按前镜像备份恢复补丁 VPK。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterPatchRestored);
            }

            // 3) 回滚 addonlist.txt（如计划了配置改动且当前为 After）
            if (journal.ConfigChangePlanned && inspection.ConfigRelation == FileMatchRelation.MatchesAfter)
            {
                var applier = new AddonListApplier(_workDir);
                var revertRes = applier.RevertWithLockHeld(journal.ConfigChildJournalPath!, installation.AddonListPath,
                    reviewedTarget: reviewed?.ReviewedConfig, reviewedMissing: reviewed is { ReviewedConfig: null }, requireGameStopped: requireGameStopped,
                    session: preferRollbackOnFailure ? null : installation, expectedJournal: inspection.Child);
                if (!revertRes.Success)
                {
                    throw new IOException($"addonlist.txt 子操作回滚失败：{revertRes.Error}");
                }

                changedAnyTarget = true;
                log.Add($"已通过子操作 {journal.ConfigChildOperationId} 恢复 addonlist.txt。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterConfigRestored);
            }

            // 4) 回滚后再次三文件全量核验 SHA-256
            var verifyPatch = CaptureFileState(patchPath);
            var verifyManifest = CaptureFileState(_manifestPath);
            var verifyConfig = CaptureFileState(installation.AddonListPath);
            if (!verifyPatch.Matches(journal.PatchBefore)
                || !verifyManifest.Matches(journal.ManifestBefore)
                || !verifyConfig.Matches(journal.ConfigBefore))
            {
                throw new IOException("回滚后三文件摘要复核未全部匹配写入前状态。");
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            log.Add("三文件已全部恢复到写入前摘要并清理临时备份。");

            WriteOverrideJournalAtomic(journalPath, journal with
            {
                Stage = OverridePatchStage.RolledBack,
                FinishedUtc = DateTimeOffset.UtcNow,
                Error = failureReason ?? journal.Error,
                Log = journal.Log.Concat(log).ToArray(),
            });

            if (HasConfinedLeftoverArtifacts(journal, installation))
                return RemainingFiles(changedAnyTarget);
            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.RolledBackToBefore,
                ChangedTargetFiles = changedAnyTarget,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "已将未完成的补丁操作安全回滚到修改前状态，三文件摘要复核一致。",
                Log = log,
            };
        }
        catch (SimulatedCrashException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Add($"回滚异常：{ex.GetType().Name}: {ex.Message}");
            WriteOverrideJournalAtomic(journalPath, journal with
            {
                Stage = OverridePatchStage.Failed,
                Error = ex.Message,
                Log = journal.Log.Concat(log).ToArray(),
            });

            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.Failed,
                ChangedTargetFiles = changedAnyTarget,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = $"恢复执行失败：{ex.Message}",
                Log = log,
            };
        }
    }

    private string? ValidateJournalPathConfinement(OverridePatchJournal journal, GameInstallation installation, string manifestPath)
    {
        if (journal.ManifestFileName is not null &&
            !string.Equals(journal.ManifestFileName, Path.GetFileName(manifestPath), StringComparison.OrdinalIgnoreCase))
            return "补丁日志与当前安装的规则清单不匹配。";
        if (string.IsNullOrWhiteSpace(journal.OperationId) || journal.OperationId.Length > 100
            || !journal.OperationId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            return $"操作 ID 非法或包含路径穿越字符：{journal.OperationId}";
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        if (!AddonListApplier.IsPathWithinDirectory(opArtifactsDir, OverrideJournalDirectory) ||
            Directory.Exists(opArtifactsDir) && File.GetAttributes(opArtifactsDir).HasFlag(FileAttributes.ReparsePoint))
        {
            return $"操作目录越界：{opArtifactsDir}";
        }

        var configJournalDir = Path.Combine(_workDir, "journal");

        if (!string.IsNullOrWhiteSpace(journal.PatchStagedPath))
        {
            if (!AddonListApplier.IsPathWithinDirectory(journal.PatchStagedPath, installation.AddonsRoot))
            {
                return $"暂存补丁路径越界：{journal.PatchStagedPath}";
            }

            var stagedName = Path.GetFileName(journal.PatchStagedPath);
            if (!string.Equals(journal.PatchStagedPath,
                Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{journal.OperationId}.staged.tmp"), StringComparison.OrdinalIgnoreCase))
            {
                return $"暂存补丁文件名不符合受控规范：{stagedName}";
            }
        }

        if (!string.IsNullOrWhiteSpace(journal.PatchBackupPath)
            && !string.Equals(journal.PatchBackupPath, Path.Combine(opArtifactsDir, "patch.before.bak"), StringComparison.OrdinalIgnoreCase))
        {
            return $"补丁备份路径越界：{journal.PatchBackupPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ManifestBackupPath)
            && !string.Equals(journal.ManifestBackupPath, Path.Combine(opArtifactsDir, "manifest.before.bak"), StringComparison.OrdinalIgnoreCase))
        {
            return $"清单备份路径越界：{journal.ManifestBackupPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ManifestStagedPath)
            && !string.Equals(journal.ManifestStagedPath, Path.Combine(opArtifactsDir, "manifest.after.tmp"), StringComparison.OrdinalIgnoreCase))
        {
            return $"暂存清单路径越界：{journal.ManifestStagedPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath))
        {
            if (string.IsNullOrWhiteSpace(journal.ConfigChildOperationId) ||
                !journal.ConfigChildOperationId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
                !string.Equals(journal.ConfigChildJournalPath, Path.Combine(configJournalDir, journal.ConfigChildOperationId + ".json"),
                    StringComparison.OrdinalIgnoreCase))
            {
                return $"配置子日志路径越界：{journal.ConfigChildJournalPath}";
            }
        }

        return null;
    }

    private string? ValidateRollbackBackups(
        OverridePatchJournal journal,
        ApplyJournal? child,
        FileMatchRelation patchRel,
        FileMatchRelation manifestRel,
        FileMatchRelation configRel)
    {
        if (manifestRel == FileMatchRelation.MatchesAfter && journal.ManifestBefore.Exists)
        {
            if (string.IsNullOrWhiteSpace(journal.ManifestBackupPath) || !File.Exists(journal.ManifestBackupPath))
            {
                return "规则清单前镜像备份缺失，无法安全回滚。";
            }

            if (!CaptureFileState(journal.ManifestBackupPath).Matches(journal.ManifestBefore))
            {
                return "规则清单前镜像备份摘要校验失败，无法安全回滚。";
            }
        }

        if (patchRel == FileMatchRelation.MatchesAfter && journal.PatchBefore.Exists)
        {
            if (string.IsNullOrWhiteSpace(journal.PatchBackupPath) || !File.Exists(journal.PatchBackupPath))
            {
                return "补丁 VPK 前镜像备份缺失，无法安全回滚。";
            }

            if (!CaptureFileState(journal.PatchBackupPath).Matches(journal.PatchBefore))
            {
                return "补丁 VPK 前镜像备份摘要校验失败，无法安全回滚。";
            }
        }

        if (journal.ConfigChangePlanned && configRel == FileMatchRelation.MatchesAfter)
        {
            if (child is null)
                return "配置子操作日志缺失或损坏，无法安全回滚 addonlist.txt。";

            if (child.BeforeExists)
            {
                var snapshotDir = Path.Combine(_workDir, "snapshots");
                if (string.IsNullOrWhiteSpace(child.SnapshotPath)
                    || !string.Equals(child.SnapshotPath, Path.Combine(snapshotDir, child.OperationId + ".addonlist.txt"), StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(child.SnapshotPath))
                {
                    return "addonlist.txt 回滚快照缺失或路径越界，无法安全回滚。";
                }

                var snapSha = CaptureFileState(child.SnapshotPath).Sha256;
                if (!string.Equals(snapSha, child.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return "addonlist.txt 回滚快照摘要校验失败，无法安全回滚。";
                }
            }
        }

        return null;
    }

    private bool HasConfinedLeftoverArtifacts(OverridePatchJournal journal, GameInstallation installation)
    {
        if (!string.IsNullOrWhiteSpace(journal.PatchStagedPath)
            && AddonListApplier.IsPathWithinDirectory(journal.PatchStagedPath, installation.AddonsRoot)
            && File.Exists(journal.PatchStagedPath))
        {
            return true;
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        if (Directory.Exists(opArtifactsDir))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(journal.PatchBackupPath) && File.Exists(journal.PatchBackupPath)) return true;
        if (!string.IsNullOrWhiteSpace(journal.ManifestBackupPath) && File.Exists(journal.ManifestBackupPath)) return true;
        if (!string.IsNullOrWhiteSpace(journal.ManifestStagedPath) && File.Exists(journal.ManifestStagedPath)) return true;

        return false;
    }

    internal bool HasOwnedArtifacts(OverridePatchJournal journal)
    {
        static bool Owned(string? path, string? id, FileStateDigest state) =>
            path is not null && !string.IsNullOrEmpty(id) && state.Sha256 is not null &&
            LibraryStamp.Read(path) == new LibraryStamp(state.Sha256, id);

        return Owned(journal.PatchStagedPath, journal.PatchStagedIdentity, journal.PatchAfter)
            || Owned(journal.ManifestStagedPath, journal.ManifestStagedIdentity, journal.ManifestAfter)
            || Owned(journal.PatchBackupPath, journal.PatchBackupIdentity, journal.PatchBefore)
            || Owned(journal.ManifestBackupPath, journal.ManifestBackupIdentity, journal.ManifestBefore);
    }

    private bool CleanupOperationArtifacts(OverridePatchJournal journal, GameInstallation installation)
    {
        var cleaned = false;
        void RemoveOwned(string? path, string expectedPath, FileStateDigest expected, string? identity)
        {
            // Legacy records may lack identity. Retain those artifacts instead of deleting an
            // external replacement that happens to share the name or a matching digest.
            if (string.IsNullOrEmpty(path) || !string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(identity) || !expected.Exists || expected.Sha256 is not { Length: 64 }) return;
            try
            {
                if (LibraryStamp.Read(path) != new LibraryStamp(expected.Sha256, identity)) return;
                File.Delete(path);
                cleaned = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        RemoveOwned(journal.PatchStagedPath,
            Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{journal.OperationId}.staged.tmp"),
            journal.PatchAfter, journal.PatchStagedIdentity);
        try
        {
            if (!Directory.Exists(opArtifactsDir) || File.GetAttributes(opArtifactsDir).HasFlag(FileAttributes.ReparsePoint))
                return cleaned;
            RemoveOwned(journal.PatchBackupPath, Path.Combine(opArtifactsDir, "patch.before.bak"), journal.PatchBefore, journal.PatchBackupIdentity);
            RemoveOwned(journal.ManifestBackupPath, Path.Combine(opArtifactsDir, "manifest.before.bak"), journal.ManifestBefore, journal.ManifestBackupIdentity);
            RemoveOwned(journal.ManifestStagedPath, Path.Combine(opArtifactsDir, "manifest.after.tmp"), journal.ManifestAfter, journal.ManifestStagedIdentity);
            Directory.Delete(opArtifactsDir, recursive: false);
            cleaned = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return cleaned;
    }

    private static void RestoreFileFromBeforeBackup(string targetPath, FileStateDigest expectedBefore,
        FileStateDigest expectedAfter, string? backupPath, Action ensureStopped)
    {
        void CheckRestoreTarget()
        {
            ensureStopped();
            if (!CaptureFileState(targetPath).Matches(expectedAfter))
                throw new IOException($"恢复期间文件已变化，未覆盖：{Path.GetFileName(targetPath)}");
        }

        if (!expectedBefore.Exists)
        {
            if (File.Exists(targetPath))
            {
                CheckRestoreTarget();
                File.Delete(targetPath);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
        {
            throw new IOException($"缺少前镜像备份：{backupPath}");
        }

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        var temp = targetPath + $".restore-{Guid.NewGuid():N}.tmp";
        try
        {
            CopyDurable(backupPath, temp);
            if (!CaptureFileState(temp).Matches(expectedBefore))
            {
                throw new IOException("临时恢复副本摘要校验失败。");
            }

            CheckRestoreTarget();
            if (File.Exists(targetPath))
            {
                File.Replace(temp, targetPath, null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, targetPath);
            }
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    internal static FileMatchRelation ClassifyFileRelation(
        FileStateDigest actual,
        FileStateDigest before,
        FileStateDigest after)
    {
        var matchesBefore = actual.Matches(before);
        var matchesAfter = actual.Matches(after);
        if (matchesBefore && matchesAfter) return FileMatchRelation.MatchesBoth;
        if (matchesAfter) return FileMatchRelation.MatchesAfter;
        if (matchesBefore) return FileMatchRelation.MatchesBefore;
        return FileMatchRelation.ExternalModified;
    }

    internal static bool IsAtAfter(FileMatchRelation relation) =>
        relation is FileMatchRelation.MatchesAfter or FileMatchRelation.MatchesBoth;

    internal static bool IsAtBefore(FileMatchRelation relation) =>
        relation is FileMatchRelation.MatchesBefore or FileMatchRelation.MatchesBoth;

    internal static FileStateDigest CaptureFileState(string path) => CaptureFileState(path, out _);

    private static FileStateDigest CaptureFileState(string path, out string? identity)
    {
        identity = null;
        if (!File.Exists(path))
        {
            return new FileStateDigest { Exists = false };
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        identity = LocalStagingService.IdentityOf(stream.SafeFileHandle);
        var sha = Convert.ToHexString(SHA256.HashData(stream));
        return new FileStateDigest
        {
            Exists = true,
            Sha256 = sha,
            Length = stream.Length,
        };
    }

    private static void WriteDurable(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private static void CopyDurable(string source, string path)
    {
        using var input = File.OpenRead(source);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(file);
        file.Flush(flushToDisk: true);
    }

    private static void WriteOverrideJournalAtomic(string path, OverridePatchJournal journal)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            WriteDurable(temp, JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }
}
