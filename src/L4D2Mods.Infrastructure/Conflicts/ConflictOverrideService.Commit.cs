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
    private (string OperationId, string JournalPath) CommitPatchWithLocksHeld(
        GameInstallation installation,
        string patchPath,
        OverrideOperationKind kind,
        IReadOnlyList<OverrideRuleRecord> rules,
        Dictionary<string, byte[]>? files,
        bool requireGameStopped,
        Action<CommitCheckpoint>? faultInjector,
        bool keepCurrentSwitch = false,
        LegacyPatchInfo? metadataRepair = null,
        OverrideTargetState? reviewedTargets = null)
    {
        faultInjector?.Invoke(CommitCheckpoint.BeforeTargetVerification);
        if (LibraryFileTransaction.ConfigWriteBlocker(_workDir, installation.InstallRoot) is { } blocker)
            throw new IOException(blocker);
        var reader = new AddonListReader();
        var config = reader.Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            throw new IOException(config.Problem ?? "缺少 addonlist.txt，无法登记补丁。");
        }

        var patchBefore = CaptureFileState(patchPath);
        var manifestBefore = CaptureFileState(_manifestPath);
        var configBefore = CaptureFileState(installation.AddonListPath);
        var originalPatchIdentity = patchBefore.Exists ? LocalStagingService.IdentityOf(patchPath) : null;
        var originalManifestIdentity = manifestBefore.Exists ? LocalStagingService.IdentityOf(_manifestPath) : null;
        if (reviewedTargets is not null && reviewedTargets != ReadOverrideTargets(installation))
            throw new IOException("生成补丁期间文件已变化，请刷新后重新核对。");
        if (configBefore.Sha256 != config.Sha256) throw new IOException("配置已有外部改动，请重新核对。");
        var sourceManifest = ResolveReadPath(reviewedTargets?.Patch);
        var legacy = sourceManifest != _manifestPath ? LibraryStamp.Read(sourceManifest) : null;
        if (metadataRepair is not null && (patchBefore.Sha256 != metadataRepair.PatchDigest ||
            (legacy?.Digest ?? manifestBefore.Sha256) != metadataRepair.ManifestDigest || originalPatchIdentity != metadataRepair.PatchIdentity ||
            (legacy?.Identity ?? originalManifestIdentity) != metadataRepair.ManifestIdentity))
            throw new IOException("旧版补丁或规则已变动，已停止修复。");

        var operationId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24];
        Directory.CreateDirectory(OverrideJournalDirectory);
        var artifactsDir = Path.Combine(OverrideJournalDirectory, operationId);
        Directory.CreateDirectory(artifactsDir);

        var journalPath = Path.Combine(OverrideJournalDirectory, $"{operationId}.json");
        var normalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        var log = new List<string>();

        // 1. 计算配置编辑计划与三文件目标摘要
        AddonEditResult? configEdit = null;
        var configChangePlanned = false;
        var configAfter = configBefore;

        if (!keepCurrentSwitch && (files is not null || config.Find(PatchFileName)?.Enabled == true))
        {
            // 新建覆盖补丁条目时强制置顶插入 addonlist.txt，确保其高于其他本地/工坊 MOD 优先级
            var computed = new AddonListEditor().Compute(
                config,
                new Dictionary<string, bool> { [PatchFileName] = files is not null },
                insertAtTop: files is not null);
            if (computed.Warnings.Count > 0)
            {
                throw new IOException("addonlist.txt 无法安全编辑：" + string.Join("；", computed.Warnings));
            }
            if (files is not null && config.Find(PatchFileName) is { } entry && entry != config.Entries[0])
            {
                var enabled = AddonListReader.Parse(config.Path, computed.Bytes);
                var top = new AddonListEditor().ComputeReorder(enabled, [PatchFileName]);
                if (top.Warnings.Count > 0) throw new IOException("无法验证补丁加载顺序。");
                if (top.Changed)
                    computed = top with { BaselineSha256 = config.Sha256, Changes = computed.Changes };
            }

            if (computed.Changed)
            {
                configEdit = computed;
                configChangePlanned = true;
                configAfter = new FileStateDigest
                {
                    Exists = true,
                    Sha256 = computed.NewSha256,
                    Length = computed.Bytes.Length,
                };
            }
        }

        // 2. 在本地暂存补丁与清单并计算目标摘要（此时尚未修改任何目标文件）
        string? patchStagedPath = null;
        FileStateDigest patchAfter;
        if (files is not null)
        {
            Directory.CreateDirectory(installation.AddonsRoot);
            patchStagedPath = Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{operationId}.staged.tmp");
            // Keep metadata out of the rule/preview resource counts. It is generated locally.
            var packageFiles = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase)
            {
                { "addoninfo.txt", OverrideAddonInfo() },
            };
            VpkPatchWriter.WriteVpk1(patchStagedPath, packageFiles);
            using (var staged = File.Open(patchStagedPath, FileMode.Open, FileAccess.Write, FileShare.Read))
                staged.Flush(flushToDisk: true);
            var verify = new ValvePakVpkReader().Read(patchStagedPath);
            if (!verify.Succeeded || verify.EntryCount != packageFiles.Count || string.IsNullOrWhiteSpace(verify.AddonInfoRaw))
            {
                TryDeleteFile(patchStagedPath);
                throw new IOException($"补丁校验失败：{verify.Error}");
            }

            patchAfter = CaptureFileState(patchStagedPath);
            log.Add($"已暂存并校验补丁 VPK（{files.Count} 个条目，sha256={Short(patchAfter.Sha256)}）");
        }
        else
        {
            patchAfter = new FileStateDigest { Exists = false };
            log.Add("目标为清除覆盖补丁 VPK。");
        }

        var manifestBytes = metadataRepair is null
            ? new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(rules, JsonOptions))
            : File.ReadAllBytes(sourceManifest);
        var manifestStagedPath = Path.Combine(artifactsDir, "manifest.after.tmp");
        WriteDurable(manifestStagedPath, manifestBytes);
        var manifestAfter = CaptureFileState(manifestStagedPath);

        // 3. 写前保存受控前镜像备份并校验摘要
        string? patchBackupPath = null;
        if (patchBefore.Exists)
        {
            patchBackupPath = Path.Combine(artifactsDir, "patch.before.bak");
            CopyDurable(patchPath, patchBackupPath);
            if (!CaptureFileState(patchBackupPath).Matches(patchBefore))
            {
                throw new IOException("补丁前镜像备份写后校验不一致，已中止写入。");
            }
        }

        string? manifestBackupPath = null;
        if (manifestBefore.Exists)
        {
            manifestBackupPath = Path.Combine(artifactsDir, "manifest.before.bak");
            CopyDurable(_manifestPath, manifestBackupPath);
            if (!CaptureFileState(manifestBackupPath).Matches(manifestBefore))
            {
                throw new IOException("规则清单前镜像备份写后校验不一致，已中止写入。");
            }
        }

        // 若计划改写 addonlist.txt，在写 Prepared/Staged 父日志前预分配子操作 ID 与子日志路径，
        // 确保即使在 ApplyWithLockHeld 落盘后、父日志推进到 ConfigWritten 前被强杀，重启仍能准确合并父子并安全回滚。
        string? plannedChildOpId = null;
        string? plannedChildJournalPath = null;
        if (configChangePlanned)
        {
            plannedChildOpId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..22];
            plannedChildJournalPath = Path.Combine(_workDir, "journal", $"{plannedChildOpId}.json");
        }

        var journal = new OverridePatchJournal
        {
            SchemaVersion = 1,
            ManifestFileName = Path.GetFileName(_manifestPath),
            OperationId = operationId,
            Kind = kind,
            NormalizedInstallRoot = normalizedInstallRoot,
            InstallRoot = installation.InstallRoot,
            Stage = OverridePatchStage.Prepared,
            StartedUtc = DateTimeOffset.UtcNow,
            PatchBefore = patchBefore,
            PatchAfter = patchAfter,
            ManifestBefore = manifestBefore,
            ManifestAfter = manifestAfter,
            ConfigBefore = configBefore,
            ConfigAfter = configAfter,
            ConfigChangePlanned = configChangePlanned,
            PatchBackupPath = patchBackupPath,
            PatchStagedPath = patchStagedPath,
            ManifestBackupPath = manifestBackupPath,
            ManifestStagedPath = manifestStagedPath,
            PatchStagedIdentity = patchStagedPath is null ? null : LocalStagingService.IdentityOf(patchStagedPath),
            PatchBackupIdentity = patchBackupPath is null ? null : LocalStagingService.IdentityOf(patchBackupPath),
            ManifestStagedIdentity = LocalStagingService.IdentityOf(manifestStagedPath),
            ManifestBackupIdentity = manifestBackupPath is null ? null : LocalStagingService.IdentityOf(manifestBackupPath),
            ConfigChildOperationId = plannedChildOpId,
            ConfigChildJournalPath = plannedChildJournalPath,
            Log = log.ToArray(),
        };
        WriteOverrideJournalAtomic(journalPath, journal);
        faultInjector?.Invoke(CommitCheckpoint.AfterPreparedJournal);

        journal = journal with
        {
            Stage = OverridePatchStage.Staged,
            Log = log.ToArray(),
        };
        WriteOverrideJournalAtomic(journalPath, journal);
        faultInjector?.Invoke(CommitCheckpoint.AfterArtifactsStaged);

        var applier = new AddonListApplier(_workDir);

        void CheckInputs(bool configApplied)
        {
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                throw new IOException("游戏已启动，已中止补丁写入。");
            installation.VerifySessionForWrite();
            if (legacy is not null && LibraryStamp.Read(sourceManifest) != legacy)
                throw new IOException("旧规则清单已变化，请刷新后重新核对。");
            if (LibraryStamp.Read(patchPath) != (patchBefore.Exists ? new LibraryStamp(patchBefore.Sha256!, originalPatchIdentity) : null)
                || LibraryStamp.Read(_manifestPath) != (manifestBefore.Exists ? new LibraryStamp(manifestBefore.Sha256!, originalManifestIdentity) : null)
                || !CaptureFileState(installation.AddonListPath).Matches(configApplied ? configAfter : configBefore)
                || patchStagedPath is not null && LibraryStamp.Read(patchStagedPath) != new LibraryStamp(patchAfter.Sha256!, journal.PatchStagedIdentity)
                || LibraryStamp.Read(manifestStagedPath) != new LibraryStamp(manifestAfter.Sha256!, journal.ManifestStagedIdentity))
                throw new IOException("补丁、清单或暂存文件已有外部改动，停止写入并保留现场。");
        }

        try
        {
            CheckInputs(configApplied: false);

            // 4. 改写 addonlist.txt（如需要）——使用锁已持有的内部路径避免同线程锁重入
            if (configChangePlanned && configEdit is not null)
            {
                var applyRes = applier.ApplyWithLockHeld(
                    installation,
                    configEdit,
                    requireGameStopped,
                    preAllocatedOperationId: plannedChildOpId);
                if (!applyRes.Success)
                {
                    throw new IOException(applyRes.Error ?? "写入 addonlist.txt 失败。");
                }

                if (reader.Read(installation.AddonListPath).Find(PatchFileName)?.Enabled != (files is not null))
                {
                    throw new IOException("无法确认补丁在 addonlist.txt 中的登记状态。");
                }

                faultInjector?.Invoke(CommitCheckpoint.AfterConfigAppliedBeforeParentJournal);

                log.Add($"已更新 addonlist.txt（子操作 {applyRes.OperationId}）");
                journal = journal with
                {
                    Stage = OverridePatchStage.ConfigWritten,
                    ConfigChildOperationId = applyRes.OperationId,
                    ConfigChildJournalPath = applyRes.JournalPath,
                    Log = log.ToArray(),
                };
                WriteOverrideJournalAtomic(journalPath, journal);
                faultInjector?.Invoke(CommitCheckpoint.AfterConfigWritten);
                CheckInputs(configApplied: true);
            }

            // 5. 替换或删除补丁 VPK（前镜像已安全备份在 override-journal\<opId>\patch.before.bak）
            if (files is null)
            {
                if (patchBefore.Exists)
                {
                    File.Delete(patchPath);
                }

                log.Add("已移除补丁 VPK。");
            }
            else
            {
                if (patchBefore.Exists)
                {
                    File.Replace(patchStagedPath!, patchPath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(patchStagedPath!, patchPath);
                }

                log.Add("已原子替换补丁 VPK。");
            }

            journal = journal with
            {
                Stage = OverridePatchStage.PatchApplied,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.AfterPatchReplaced);

            // 6. 原子写入规则清单
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                throw new IOException("游戏已启动，已停止更新补丁清单。");
            installation.VerifySessionForWrite();
            if (!CaptureFileState(patchPath).Matches(patchAfter) ||
                !CaptureFileState(installation.AddonListPath).Matches(configAfter))
                throw new IOException("替换补丁后文件发生外部变化，已停止更新规则。");
            if (metadataRepair is null || legacy is not null)
                SaveRulesFromBytes(manifestBytes, manifestBefore.Exists ? new LibraryStamp(manifestBefore.Sha256!, originalManifestIdentity) : null);
            log.Add(metadataRepair is null ? $"已更新规则清单（{rules.Count} 条规则）。" : "已保留原规则清单和启停配置。");
            journal = journal with
            {
                Stage = OverridePatchStage.ManifestWritten,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.AfterManifestWritten);

            // 7. 最终三文件全部落盘 SHA-256 核验通过后，才标记完成并清理备份/暂存
            var finalPatch = CaptureFileState(patchPath);
            var finalManifest = CaptureFileState(_manifestPath);
            var finalConfig = CaptureFileState(installation.AddonListPath);
            if (!finalPatch.Matches(patchAfter) || !finalManifest.Matches(manifestAfter) || !finalConfig.Matches(configAfter))
            {
                throw new IOException("三文件写后一致性核验未通过，正在尝试回滚。");
            }

            log.Add("三文件最终 SHA-256 核验全部通过。");
            journal = journal with
            {
                Stage = OverridePatchStage.Completed,
                FinishedUtc = DateTimeOffset.UtcNow,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.BeforeCleanup);

            CleanupOperationArtifacts(journal, installation);
            return (operationId, journalPath);
        }
        catch (SimulatedCrashException)
        {
            // 模拟进程强杀：跳过 catch/finally，原样留下磁盘半写现场与未收口日志供重启恢复验证
            throw;
        }
        catch (Exception ex)
        {
            var rollback = RecoverJournalWithLocksHeld(installation, journalPath, recoveryFaultInjector: null, preferRollbackOnFailure: true, failureReason: ex.Message, requireGameStopped: requireGameStopped);
            if (!rollback.Success)
            {
                throw new IOException($"补丁提交失败（{ex.Message}），自动回滚未完成：{rollback.Message}", ex);
            }

            throw;
        }
    }
}
