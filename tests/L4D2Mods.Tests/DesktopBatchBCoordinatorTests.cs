using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DesktopBatchBCoordinatorTests : IDisposable
{
    private readonly string _root;

    public DesktopBatchBCoordinatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batchb-desk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private GameInstallation CreateInstallation(string name, string? addonListContent = null)
    {
        var installRoot = Path.Combine(_root, name);
        var gameDataRoot = Path.Combine(installRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameDataRoot, "addons", "workshop"));
        if (addonListContent is not null)
        {
            File.WriteAllText(Path.Combine(gameDataRoot, "addonlist.txt"), addonListContent, new UTF8Encoding(false));
        }

        return new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = installRoot,
            GameDataRoot = gameDataRoot,
            InstallDirectoryName = name,
            ManifestValid = true,
            IsUsable = true,
        };
    }

    [Fact]
    public void B2_NoUnfinishedOperations_and_normal_history_never_open_dialog_and_write_nothing()
    {
        var workDir = Path.Combine(_root, "work-clean");
        var install = CreateInstallation("CleanGame", "\"AddonList\"\n{\n\t\"a.vpk\"\t\"1\"\n}\n");
        var service = new OperationRecoveryService(workDir);
        var coordinator = new StartupRecoveryCoordinator(service);

        // 1) 空目录：零弹窗、零建目录/文件
        var emptyOutcome = coordinator.InspectForInstallation(install);
        Assert.False(emptyOutcome.HasActionableItems);
        Assert.False(emptyOutcome.ShouldOpenDialog);
        Assert.False(coordinator.IsDialogOpen);
        Assert.False(Directory.Exists(workDir));

        // 2) 正常完成的一次 AddonListApplier.Apply 历史记录：绝不当作故障弹窗
        var applier = new AddonListApplier(workDir);
        var current = new AddonListReader().Read(install.AddonListPath);
        var edit = new AddonListEditor().Compute(current, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["a.vpk"] = false });
        var applied = applier.Apply(install, edit, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.True(applied.Success);

        var normalHistoryOutcome = coordinator.InspectForInstallation(install);
        Assert.False(normalHistoryOutcome.HasActionableItems);
        Assert.False(normalHistoryOutcome.ShouldOpenDialog);
        Assert.False(coordinator.IsDialogOpen);
        Assert.Single(normalHistoryOutcome.Report.AllInspected);
        Assert.Equal(RecoveryItemStatus.Completed, normalHistoryOutcome.Report.AllInspected[0].Status);
    }

    [Fact]
    public void B2_Staged_ConfigWritten_and_MergedParentChild_open_dialog_cancel_touches_nothing_confirm_recovers_and_refreshes()
    {
        var workDir = Path.Combine(_root, "work-b2");
        var manifestPath = Path.Combine(workDir, "override_patch_manifest.json");
        var installA = CreateInstallation("GameA", "\"AddonList\"\n{\n\t\"win.vpk\"\t\"1\"\n}\n");
        var installB = CreateInstallation("GameB", "\"AddonList\"\n{\n\t\"other.vpk\"\t\"1\"\n}\n");

        // 在 A 创建胜出 VPK 并在 AfterConfigWritten 阶段模拟强杀（跳过 catch/finally）
        var winnerVpk = Path.Combine(installA.AddonsRoot, "win.vpk");
        VpkPatchWriter.WriteVpk1(winnerVpk, new Dictionary<string, byte[]>
        {
            ["materials/models/weapon/test.vmt"] = Encoding.UTF8.GetBytes("\"VertexLitGeneric\" { \"$basetexture\" \"weapon/tex\" }"),
        });

        var overrideSvc = new ConflictOverrideService(manifestPath, workDir);
        var preview = overrideSvc.BuildGroupPreview(
            new[] { "materials/models/weapon/test.vmt" },
            "local:win",
            winnerVpk,
            "WinMod",
            new[] { "LoseMod" });

        Assert.Throws<SimulatedCrashException>(() =>
            overrideSvc.ApplyOverrideInternal(
                installA,
                preview,
                requireGameStopped: false,
                cp =>
                {
                    if (cp == CommitCheckpoint.AfterConfigWritten)
                    {
                        throw new SimulatedCrashException("simulated crash after config written");
                    }
                }));

        var addonListBeforeCancel = File.ReadAllText(installA.AddonListPath);
        var recoverySvc = new OperationRecoveryService(workDir, manifestPath);
        var coordinator = new StartupRecoveryCoordinator(recoverySvc);

        // 1) 目录 B 体检：严格忽略属于 A 的未完成记录，零弹窗
        var outcomeB = coordinator.InspectForInstallation(installB);
        Assert.False(outcomeB.HasActionableItems);
        Assert.False(outcomeB.ShouldOpenDialog);

        // 2) 目录 A 体检：合并父补丁日志与 addonlist 子日志为单一条目，弹窗提示但不自动回滚
        var outcomeA = coordinator.InspectForInstallation(installA);
        Assert.True(outcomeA.HasActionableItems);
        Assert.True(outcomeA.ShouldOpenDialog);
        Assert.True(coordinator.IsDialogOpen);
        var item = Assert.Single(outcomeA.ActionableItems);
        Assert.Equal(RecoveryItemKind.OverridePatchTransaction, item.Candidate.Kind);
        Assert.Equal(RecoveryItemStatus.Recoverable, item.Candidate.Status);
        Assert.True(item.CanConfirmAction);
        Assert.True(item.HasMergedChildConfig);
        Assert.False(string.IsNullOrEmpty(item.Candidate.ChildConfigOperationId));
        Assert.Contains(item.Candidate.ChildConfigOperationId, item.MergedChildNotice);
        Assert.Contains("一并恢复", item.MergedChildNotice);
        var translated = StartupRecoveryCoordinator.DescribeCandidate(item.Candidate, english: true);
        Assert.Contains(item.Candidate.ChildConfigOperationId, translated.MergedChildNotice);
        Assert.Contains("restored in the same step", translated.MergedChildNotice);

        // 3) 用户点取消/稍后处理：绝不改动磁盘任何文件，同目录刷新不重复骚扰，但仍可手动重新打开
        coordinator.DismissDialog();
        Assert.False(coordinator.IsDialogOpen);
        Assert.True(coordinator.HasActionableItems);
        Assert.Equal(addonListBeforeCancel, File.ReadAllText(installA.AddonListPath));

        var refreshSameDir = coordinator.InspectForInstallation(installA, forceOpenIfActionable: false);
        Assert.True(refreshSameDir.HasActionableItems);
        Assert.False(refreshSameDir.ShouldOpenDialog);
        Assert.False(coordinator.IsDialogOpen);
        Assert.True(coordinator.OpenDialogIfActionable());
        Assert.True(coordinator.IsDialogOpen);

        // 4) 用户确认恢复：幂等回滚至操作前状态，指示刷新索引与基线，且自动关闭弹窗
        var recovered = coordinator.RecoverCandidate(installA, item.Candidate, requireGameStopped: false);
        Assert.True(recovered.Succeeded);
        Assert.True(recovered.ShouldRefreshLibraryAndBaseline);
        Assert.True(recovered.ShouldCloseDialog);
        Assert.Equal(0, recovered.RemainingActionableCount);
        Assert.False(coordinator.IsDialogOpen);
        Assert.False(File.Exists(Path.Combine(installA.AddonsRoot, ConflictOverrideService.PatchFileName)));
        Assert.DoesNotContain(ConflictOverrideService.PatchFileName, File.ReadAllText(installA.AddonListPath));
    }

    [Fact]
    public void B2_CleanupOnly_Corrupted_ExternalModified_and_ActiveInOtherProcess_are_distinctly_guarded()
    {
        var workDir = Path.Combine(_root, "work-states");
        var install = CreateInstallation("StateGame", "\"AddonList\"\n{\n\t\"a.vpk\"\t\"1\"\n}\n");
        var journalDir = Path.Combine(workDir, "journal");
        Directory.CreateDirectory(journalDir);

        // 1) 损坏日志 -> IncompleteOrCorrupted，禁止自动操作
        var corruptPath = Path.Combine(journalDir, "corrupt-op.json");
        File.WriteAllText(corruptPath, "{ not valid json", new UTF8Encoding(false));

        // 2) 外部已改动 + staged 残留 -> 使用真实服务检验
        var recoverySvc = new OperationRecoveryService(workDir);
        var coordinator = new StartupRecoveryCoordinator(recoverySvc);

        var corruptOutcome = coordinator.InspectForInstallation(install);
        Assert.True(corruptOutcome.HasActionableItems);
        Assert.True(corruptOutcome.ShouldOpenDialog);
        var corruptItem = Assert.Single(corruptOutcome.ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, corruptItem.Candidate.Status);
        Assert.False(corruptItem.CanConfirmAction);

        // 尝试对不可自动恢复项调用 RecoverCandidate -> 必须安全拦截且不删损坏日志
        var blocked = coordinator.RecoverCandidate(install, corruptItem.Candidate, requireGameStopped: false);
        Assert.False(blocked.Succeeded);
        Assert.False(blocked.ShouldRefreshLibraryAndBaseline);
        Assert.True(File.Exists(corruptPath));

        // 3) 用真实 AddonListApplier 产生合法日志，测他进程持锁 -> CleanupOnly -> ExternalModified
        File.Delete(corruptPath);
        var applier = new AddonListApplier(workDir);
        var originalConfigBytes = File.ReadAllBytes(install.AddonListPath);
        var edit = new AddonListEditor().Compute(
            new AddonListReader().Read(install.AddonListPath),
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["a.vpk"] = false });
        var applied = applier.Apply(install, edit, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);
        var realJournalPath = applied.JournalPath!;
        var realJournal = AddonListApplier.ReadJournal(realJournalPath)!;
        var realStagedPath = realJournal.StagedPath!;

        // 恢复磁盘原配置 + 留存合法暂存文件 + 将阶段改写为 staged
        File.WriteAllBytes(install.AddonListPath, originalConfigBytes);
        File.WriteAllText(realStagedPath, "staged-temp", new UTF8Encoding(false));
        File.WriteAllText(
            realJournalPath,
            File.ReadAllText(realJournalPath).Replace($"\"Stage\": \"{ApplyStage.Verified}\"", $"\"Stage\": \"{ApplyStage.Staged}\""),
            new UTF8Encoding(false));

        using (var heldLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(workDir), "other-instance"))
        {
            Assert.True(heldLock.IsHeld);
            var lockedOutcome = coordinator.InspectForInstallation(install);
            var lockedItem = Assert.Single(lockedOutcome.ActionableItems);
            Assert.Equal(RecoveryItemStatus.ActiveInOtherProcess, lockedItem.Candidate.Status);
            Assert.False(lockedItem.CanConfirmAction);
            Assert.Contains("other-instance", lockedItem.DetailText);
        }

        // 锁释放后，磁盘仍匹配 beforeSha256 -> CleanupOnly，允许安全清理残留暂存文件
        var cleanupOutcome = coordinator.InspectForInstallation(install);
        var cleanupItem = Assert.Single(cleanupOutcome.ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, cleanupItem.Candidate.Status);
        Assert.True(cleanupItem.CanConfirmAction);

        var cleaned = coordinator.RecoverCandidate(install, cleanupItem.Candidate, requireGameStopped: false);
        Assert.True(cleaned.Succeeded);
        Assert.False(File.Exists(realStagedPath));
        Assert.Equal(0, cleaned.RemainingActionableCount);

        // 4) config-written 后磁盘被外部修改 -> ExternalModified，拒绝自动覆盖且保留现场
        File.WriteAllText(
            realJournalPath,
            File.ReadAllText(realJournalPath).Replace($"\"Stage\": \"{ApplyStage.RolledBack}\"", $"\"Stage\": \"{ApplyStage.ConfigWritten}\""),
            new UTF8Encoding(false));
        File.AppendAllText(install.AddonListPath, "// modified externally\n");
        var extDiskBytes = File.ReadAllBytes(install.AddonListPath);

        var extOutcome = coordinator.InspectForInstallation(install);
        var extItem = Assert.Single(extOutcome.ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, extItem.Candidate.Status);
        Assert.False(extItem.CanConfirmAction);
        var extBlocked = coordinator.RecoverCandidate(install, extItem.Candidate, requireGameStopped: false);
        Assert.False(extBlocked.Succeeded);
        Assert.Equal(extDiskBytes, File.ReadAllBytes(install.AddonListPath));
    }

    [Fact]
    public void B2_FakeService_verifies_cancel_zero_calls_cross_dir_block_and_RecoverAllSafe_mixed_batch()
    {
        var installA = CreateInstallation("FakeA");
        var installB = CreateInstallation("FakeB");
        var fake = new FakeOperationRecoveryService();
        var coordinator = new StartupRecoveryCoordinator(fake);

        var recItem = new RecoveryCandidate
        {
            OperationId = "op-rec",
            Kind = RecoveryItemKind.OverridePatchTransaction,
            Status = RecoveryItemStatus.Recoverable,
            JournalPath = Path.Combine(_root, "op-rec.json"),
            ChildConfigOperationId = "cfg-child-1",
            Stage = "config-written",
            Summary = "补丁未完成",
        };
        var extItem = new RecoveryCandidate
        {
            OperationId = "op-ext",
            Kind = RecoveryItemKind.AddonListOperation,
            Status = RecoveryItemStatus.ExternalModified,
            JournalPath = Path.Combine(_root, "op-ext.json"),
            Stage = "config-written",
            ExternalModifiedFiles = new[] { "addonlist.txt" },
            Summary = "检测到外部改动",
        };

        fake.CurrentItems.Add(recItem);
        fake.CurrentItems.Add(extItem);

        var inspected = coordinator.InspectForInstallation(installA);
        Assert.True(inspected.ShouldOpenDialog);
        Assert.Equal(1, inspected.AutoRecoverableCount);
        Assert.Equal(1, inspected.ManualAttentionCount);

        // 取消不触发任何恢复写入
        coordinator.DismissDialog();
        Assert.Equal(0, fake.RecoverCalls);
        Assert.Equal(0, fake.RecoverAllSafeCalls);

        // 跨目录调用 RecoverCandidate / RecoverAllSafe 均被拦截
        var wrongDir = coordinator.RecoverCandidate(installB, recItem);
        Assert.False(wrongDir.Succeeded);
        Assert.Equal(0, fake.RecoverCalls);

        // 批量一键恢复：执行 op-rec，保留 op-ext 未改动，并指示刷新基线；重新打开后仍有剩余项时保持弹窗开启
        Assert.True(coordinator.OpenDialogIfActionable());
        var batchRes = coordinator.RecoverAllSafe(installA);
        Assert.True(batchRes.Succeeded);
        Assert.True(batchRes.ShouldRefreshLibraryAndBaseline);
        Assert.Equal(1, batchRes.RemainingActionableCount);
        Assert.True(coordinator.IsDialogOpen);
        Assert.Equal(1, fake.RecoverAllSafeCalls);
        Assert.Contains("保留 1 项", batchRes.ToastMessage);
    }

    [Fact]
    public void G5_FormatOverrideApplyToast_surfaces_warnings_honestly_without_hiding_as_green_success()
    {
        var cleanResult = new OverrideApplyResult
        {
            Success = true,
            TotalBundledFiles = 3,
            ActiveRuleCount = 1,
        };
        var (cleanMsg, cleanSev) = StartupRecoveryCoordinator.FormatOverrideApplyToast(cleanResult, "AK47高清");
        Assert.Equal("success", cleanSev);
        Assert.Contains("AK47高清", cleanMsg);
        Assert.DoesNotContain("历史规则提醒", cleanMsg);

        var warningResult = new OverrideApplyResult
        {
            Success = true,
            TotalBundledFiles = 5,
            ActiveRuleCount = 2,
            Warnings = new[] { "历史规则「旧音效」源 VPK 已缺失，已从现存补丁复用原提取文件" },
        };
        var (warnMsg, warnSev) = StartupRecoveryCoordinator.FormatOverrideApplyToast(warningResult, "AK47高清");
        Assert.Equal("warning", warnSev);
        Assert.Contains("1 条历史规则提醒", warnMsg);
        Assert.Contains("旧音效", warnMsg);
    }

    private sealed class FakeOperationRecoveryService : IOperationRecoveryService
    {
        public List<RecoveryCandidate> CurrentItems { get; } = new();
        public bool SimulatePartialFailure { get; init; }
        public int RecoverCalls { get; private set; }
        public int RecoverAllSafeCalls { get; private set; }

        public StartupRecoveryReport InspectReadOnly(GameInstallation installation) => new()
        {
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot),
            AllInspected = CurrentItems.ToList(),
        };

        public RecoveryExecutionResult Recover(GameInstallation installation, RecoveryCandidate candidate, bool requireGameStopped = true)
        {
            RecoverCalls++;
            if (SimulatePartialFailure) return new RecoveryExecutionResult
            {
                Success = false, ChangedTargetFiles = true, CleanedUpArtifacts = false, RequiresRefresh = true,
                FinalStatus = RecoveryItemStatus.ExternalModified, OperationId = candidate.OperationId,
                Message = "state changed during recovery",
            };
            CurrentItems.RemoveAll(i => i.OperationId == candidate.OperationId);
            return new RecoveryExecutionResult
            {
                Success = true,
                FinalStatus = RecoveryItemStatus.RolledBack,
                ChangedTargetFiles = true,
                CleanedUpArtifacts = true,
                RequiresRefresh = true,
                OperationId = candidate.OperationId,
                Message = "recovered",
            };
        }

        public BatchRecoveryResult RecoverAllSafe(GameInstallation installation, bool requireGameStopped = true,
            IReadOnlyList<RecoveryCandidate>? reviewed = null)
        {
            RecoverAllSafeCalls++;
            var auto = CurrentItems.Where(i => i.CanAutoRecover && (reviewed is null || reviewed.Any(i.MatchesReview))).ToList();
            var manual = CurrentItems.Count - auto.Count;
            foreach (var item in auto)
            {
                CurrentItems.Remove(item);
            }

            return new BatchRecoveryResult
            {
                Attempted = auto.Count,
                Succeeded = auto.Count,
                Failed = 0,
                SkippedManual = manual,
                RequiresRefresh = auto.Count > 0,
                Results = auto.Select(a => new RecoveryExecutionResult
                {
                    Success = true,
                    FinalStatus = RecoveryItemStatus.RolledBack,
                    ChangedTargetFiles = true,
                    CleanedUpArtifacts = true,
                    RequiresRefresh = true,
                    OperationId = a.OperationId,
                }).ToList(),
            };
        }
    }

    [Fact]
    public void Failed_recovery_that_changed_files_still_refreshes_the_loaded_library()
    {
        var game = CreateInstallation("mixed");
        var fake = new FakeOperationRecoveryService { SimulatePartialFailure = true };
        var item = new RecoveryCandidate
        {
            OperationId = "partial", Kind = RecoveryItemKind.LibraryTransaction,
            Status = RecoveryItemStatus.Recoverable, JournalPath = Path.Combine(_root, "partial.json"),
            Summary = "library",
        };
        fake.CurrentItems.Add(item);
        var coordinator = new StartupRecoveryCoordinator(fake);
        coordinator.InspectForInstallation(game);
        var outcome = coordinator.RecoverCandidate(game, item);
        Assert.False(outcome.Succeeded);
        Assert.True(outcome.ShouldRefreshLibraryAndBaseline);
        Assert.NotEqual("success", outcome.ToastSeverity);
        Assert.Equal(1, outcome.RemainingActionableCount);
    }

    [Fact]
    public void Batch_confirmation_never_includes_new_or_changed_recovery_items()
    {
        var game = CreateInstallation("batch-scope");
        var service = new FakeOperationRecoveryService();
        var original = new RecoveryCandidate
        {
            OperationId = "first", Kind = RecoveryItemKind.LibraryTransaction, Status = RecoveryItemStatus.CleanupOnly,
            JournalPath = Path.Combine(_root, "first.json"), Summary = "earlier",
        };
        service.CurrentItems.Add(original);
        var coordinator = new StartupRecoveryCoordinator(service);
        coordinator.InspectForInstallation(game);
        service.CurrentItems[0] = original with { Status = RecoveryItemStatus.Recoverable };
        service.CurrentItems.Add(original with { OperationId = "later", JournalPath = Path.Combine(_root, "later.json") });
        var result = coordinator.RecoverAllSafe(game);
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.RemainingActionableCount);
        Assert.True(coordinator.IsDialogOpen);
        Assert.True(coordinator.RecoverAllSafe(game).Succeeded);
        Assert.Empty(service.CurrentItems);
    }
}
