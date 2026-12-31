using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// B2 启动只读自检与确认后恢复测试：
/// 覆盖无未完成项零弹窗、零写盘、父子记录合并、过滤其他安装、
/// staged/config-written/残留清理/损坏日志/外部篡改/他进程持锁、取消不动盘与确认后刷新。
/// </summary>
public sealed class StartupRecoveryTests : IDisposable
{
    private readonly string _root;
    private readonly string _workDir;
    private readonly string _manifestPath;
    private readonly GameInstallation _installA;
    private readonly GameInstallation _installB;

    public StartupRecoveryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-b2-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_root, "shared-work");
        _manifestPath = Path.Combine(_workDir, "override_patch_manifest.json");

        _installA = CreateInstall("GameA");
        _installB = CreateInstall("GameB");
    }

    private GameInstallation CreateInstall(string name)
    {
        var installRoot = Path.Combine(_root, name);
        var gameData = Path.Combine(installRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        var install = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = installRoot,
            GameDataRoot = gameData,
            InstallDirectoryName = name,
            ManifestValid = true,
            IsUsable = true,
        };
        File.WriteAllText(install.AddonListPath, "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"0\"\n\t\"b.vpk\"\t\t\"1\"\n}\n", new UTF8Encoding(false));
        return install;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Clean_workdir_and_normal_completed_history_produce_zero_actionable_items_and_zero_writes()
    {
        var recovery = new OperationRecoveryService(_workDir, _manifestPath);

        // 1. 全新空工作目录：只读体检零写入、不建目录、不建锁文件、零待办
        var emptyReport = recovery.InspectReadOnly(_installA);
        Assert.False(emptyReport.HasActionableItems);
        Assert.Empty(emptyReport.AllInspected);
        Assert.False(Directory.Exists(_workDir));

        // 2. 正常完成的 addonlist 写入 + 撤销 + 正常完成的补丁应用与清除 → 均属正常历史，绝不当作故障弹窗
        var applier = new AddonListApplier(_workDir);
        var edit = new AddonListEditor().Compute(
            new AddonListReader().Read(_installA.AddonListPath),
            new Dictionary<string, bool> { ["a.vpk"] = true });
        var applyRes = applier.Apply(_installA, edit, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.True(applyRes.Success, applyRes.Error);
        var revertRes = applier.Revert(applyRes.JournalPath!, TestContext.Current.CancellationToken);
        Assert.True(revertRes.Success, revertRes.Error);

        var modVpk = Path.Combine(_installA.WorkshopAddonsRoot, "7001.vpk");
        VpkPatchWriter.WriteVpk1(modVpk, new Dictionary<string, byte[]>
        {
            ["materials/ui/x.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 1 1]\" }"),
        });
        var overrideSvc = new ConflictOverrideService(_manifestPath, _workDir);
        Assert.True(overrideSvc.ApplyOverride(
            _installA,
            overrideSvc.BuildPreview("materials/ui/x.vmt", "workshop:7001", modVpk, "Mod X", new[] { "Other" }),
            requireGameStopped: false).Success);
        Assert.True(overrideSvc.ClearAllOverrides(_installA, requireGameStopped: false).Success);

        var report = recovery.InspectReadOnly(_installA);
        Assert.False(report.HasActionableItems);
        Assert.Empty(report.ActionableItems);
        Assert.Contains(report.AllInspected, i => i.Status == RecoveryItemStatus.Completed);
        Assert.Contains(report.AllInspected, i => i.Status == RecoveryItemStatus.RolledBack);
    }

    [Fact]
    public void Parent_override_and_child_config_journal_are_merged_and_other_installation_is_ignored()
    {
        var modA = Path.Combine(_installA.WorkshopAddonsRoot, "8001.vpk");
        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 0 0]\" }"),
        });

        var configABefore = File.ReadAllBytes(_installA.AddonListPath);
        var overrideSvc = new ConflictOverrideService(_manifestPath, _workDir);

        // 在 Install A 上制造 AfterConfigWritten 强杀（同时产生父日志 + addonlist 子日志）
        Assert.Throws<SimulatedCrashException>(() =>
            overrideSvc.ApplyOverrideInternal(
                _installA,
                overrideSvc.BuildPreview("materials/ui/a.vmt", "workshop:8001", modA, "Mod A", new[] { "Other" }),
                requireGameStopped: false,
                cp =>
                {
                    if (cp == CommitCheckpoint.AfterConfigWritten) throw new SimulatedCrashException("crash after config");
                }));

        var recovery = new OperationRecoveryService(_workDir, _manifestPath);

        // 1. 切换到 Install B 时必须完全忽略 Install A 的未完成记录
        var reportB = recovery.InspectReadOnly(_installB);
        Assert.False(reportB.HasActionableItems);
        Assert.Empty(reportB.AllInspected);

        // 2. 在 Install A 上必须合并展示为【唯一 1 条】父补丁记录（附带 ChildConfigOperationId），绝不重复展示子记录
        var reportA = recovery.InspectReadOnly(_installA);
        var candidate = Assert.Single(reportA.ActionableItems);
        Assert.Equal(RecoveryItemKind.OverridePatchTransaction, candidate.Kind);
        Assert.Equal(RecoveryItemStatus.Recoverable, candidate.Status);
        Assert.NotNull(candidate.ChildConfigOperationId);
        Assert.NotNull(candidate.ChildConfigJournalPath);
        Assert.True(candidate.CanAutoRecover);

        // 3. 启动体检只读、用户“取消”时不调 Recover → 磁盘文件原封不动
        var configDuringPending = File.ReadAllBytes(_installA.AddonListPath);
        Assert.NotEqual(configABefore, configDuringPending);
        var reportAgain = recovery.InspectReadOnly(_installA);
        Assert.Single(reportAgain.ActionableItems);
        Assert.Equal(configDuringPending, File.ReadAllBytes(_installA.AddonListPath));

        // 4. 用户确认恢复 → 回滚配置并通知需要刷新索引与基线，再次体检归零
        var exec = recovery.Recover(_installA, candidate, requireGameStopped: false);
        Assert.True(exec.Success, exec.Message);
        Assert.True(exec.ChangedTargetFiles);
        Assert.True(exec.RequiresRefresh);
        Assert.Equal(configABefore, File.ReadAllBytes(_installA.AddonListPath));

        var afterRecover = recovery.InspectReadOnly(_installA);
        Assert.False(afterRecover.HasActionableItems);

        // 5. 重复调用 Recover 严格幂等
        var exec2 = recovery.Recover(_installA, candidate, requireGameStopped: false);
        Assert.True(exec2.Success, exec2.Message);
        Assert.False(exec2.ChangedTargetFiles);
        Assert.False(exec2.RequiresRefresh);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Losing_the_original_file_flag_must_not_turn_restore_into_delete(bool missing)
    {
        var original = File.ReadAllBytes(_installA.AddonListPath);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(_installA.AddonListPath),
            new Dictionary<string, bool> { ["a.vpk"] = true });
        var applied = new AddonListApplier(_workDir).Apply(_installA, edit, false, TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);
        var path = applied.JournalPath!;
        var record = AddonListApplier.ReadJournal(path)! with { Stage = ApplyStage.ConfigWritten };
        var node = JsonSerializer.SerializeToNode(record)!.AsObject();
        if (missing) node.Remove(nameof(ApplyJournal.BeforeExists));
        else node[nameof(ApplyJournal.BeforeExists)] = false;
        File.WriteAllText(path, node.ToJsonString());
        var service = new OperationRecoveryService(_workDir, _manifestPath);
        var broken = Assert.Single(service.InspectReadOnly(_installA).ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, broken.Status);
        Assert.False(service.Recover(_installA, broken, requireGameStopped: false).Success);
        Assert.Equal(edit.Bytes, File.ReadAllBytes(_installA.AddonListPath));

        File.WriteAllText(path, JsonSerializer.Serialize(record));
        var fresh = Assert.Single(service.InspectReadOnly(_installA).ActionableItems);
        Assert.True(service.Recover(_installA, fresh, requireGameStopped: false).Success);
        Assert.Equal(original, File.ReadAllBytes(_installA.AddonListPath));
    }

    [Theory]
    [InlineData("log")]
    [InlineData("stage")]
    public void Broken_config_record_cannot_authorize_a_previously_reviewed_rollback(string field)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_workDir, "journal"));
        var path = Path.Combine(dir.FullName, "interrupted.json");
        var written = File.ReadAllBytes(_installA.AddonListPath);
        var record = new ApplyJournal
        {
            OperationId = "interrupted", StartedUtc = DateTimeOffset.UtcNow, TargetPath = _installA.AddonListPath,
            Stage = ApplyStage.ConfigWritten, BeforeExists = false,
            AfterSha256 = new AddonListReader().Read(_installA.AddonListPath).Sha256,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(record));
        var service = new OperationRecoveryService(_workDir, _manifestPath);
        var reviewed = Assert.Single(service.InspectReadOnly(_installA).ActionableItems);
        Assert.True(reviewed.CanAutoRecover);

        var broken = field == "log" ? record with { Log = null! } : record with { Stage = "unknown" };
        File.WriteAllText(path, JsonSerializer.Serialize(broken));
        Assert.False(service.Recover(_installA, reviewed, requireGameStopped: false).Success);
        Assert.False(Assert.Single(service.InspectReadOnly(_installA).ActionableItems).CanAutoRecover);
        Assert.Equal(written, File.ReadAllBytes(_installA.AddonListPath));
        Assert.Equal(JsonSerializer.Serialize(broken), File.ReadAllText(path));

        File.WriteAllText(path, JsonSerializer.Serialize(record));
        var fresh = Assert.Single(service.InspectReadOnly(_installA).ActionableItems);
        Assert.True(service.Recover(_installA, fresh, requireGameStopped: false).Success);
        Assert.False(File.Exists(_installA.AddonListPath));
        Assert.False(service.InspectReadOnly(_installA).HasActionableItems);
    }

    [Fact]
    public void Standalone_config_journals_cover_staged_config_written_leftover_corrupted_external_and_active_lock()
    {
        var applier = new AddonListApplier(_workDir);
        var recovery = new OperationRecoveryService(_workDir, _manifestPath);
        var originalConfig = File.ReadAllBytes(_installA.AddonListPath);

        // 构造一次真实应用以便取得合法的 journal 与快照
        var edit = new AddonListEditor().Compute(
            new AddonListReader().Read(_installA.AddonListPath),
            new Dictionary<string, bool> { ["a.vpk"] = true });
        var applied = applier.Apply(_installA, edit, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);
        var journalPath = applied.JournalPath!;

        // 场景 A：模拟 config-written 阶段中断 + 锁占用探测
        var configWrittenJson = File.ReadAllText(journalPath).Replace($"\"Stage\": \"{ApplyStage.Verified}\"", $"\"Stage\": \"{ApplyStage.ConfigWritten}\"");
        File.WriteAllText(journalPath, configWrittenJson, new UTF8Encoding(false));

        using (var otherLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "another-instance"))
        {
            Assert.True(otherLock.IsHeld);
            var lockedReport = recovery.InspectReadOnly(_installA);
            var lockedItem = Assert.Single(lockedReport.ActionableItems);
            Assert.Equal(RecoveryItemStatus.ActiveInOtherProcess, lockedItem.Status);
            Assert.False(lockedItem.CanAutoRecover);
            Assert.Contains("another-instance", lockedItem.LockOwner);
        }

        // 锁释放后变为 Recoverable
        var recReport = recovery.InspectReadOnly(_installA);
        var recItem = Assert.Single(recReport.ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, recItem.Status);
        Assert.True(recItem.CanAutoRecover);

        // 场景 B：恢复 config-written → 精确回到原配置
        var unchanged = File.ReadAllBytes(_installA.AddonListPath);
        var newSinceReview = recovery.RecoverAllSafe(_installA, requireGameStopped: false, reviewed: []);
        Assert.Equal(0, newSinceReview.Attempted);
        var moreThanReviewed = recovery.RecoverAllSafe(_installA, requireGameStopped: false,
            reviewed: [recItem with { Status = RecoveryItemStatus.CleanupOnly }]);
        Assert.Equal(0, moreThanReviewed.Attempted);
        Assert.Equal(unchanged, File.ReadAllBytes(_installA.AddonListPath));
        var recExec = recovery.Recover(_installA, recItem, requireGameStopped: false);
        Assert.True(recExec.Success, recExec.Message);
        Assert.True(recExec.ChangedTargetFiles);
        Assert.True(recExec.RequiresRefresh);
        Assert.Equal(originalConfig, File.ReadAllBytes(_installA.AddonListPath));
        Assert.False(recovery.InspectReadOnly(_installA).HasActionableItems);

        // 场景 C：模拟 staged 阶段中断（原配置未改、残留 .tmp 文件）→ CleanupOnly，清理暂存不改配置
        var again = applier.Apply(_installA, edit, false, TestContext.Current.CancellationToken);
        Assert.True(again.Success, again.Error);
        var stagedTmp = AddonListApplier.ReadJournal(again.JournalPath!)!.StagedPath!;
        File.Move(_installA.AddonListPath, stagedTmp);
        File.WriteAllBytes(_installA.AddonListPath, originalConfig);
        var stagedJson = File.ReadAllText(again.JournalPath!).Replace($"\"Stage\": \"{ApplyStage.Verified}\"", $"\"Stage\": \"{ApplyStage.Staged}\"");
        File.WriteAllText(again.JournalPath!, stagedJson, new UTF8Encoding(false));

        var stagedReport = recovery.InspectReadOnly(_installA);
        var stagedItem = Assert.Single(stagedReport.ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, stagedItem.Status);
        Assert.True(stagedItem.CanAutoRecover);

        var cleanExec = recovery.Recover(_installA, stagedItem, requireGameStopped: false);
        Assert.True(cleanExec.Success, cleanExec.Message);
        Assert.False(cleanExec.ChangedTargetFiles);
        Assert.True(cleanExec.CleanedUpArtifacts);
        Assert.False(File.Exists(stagedTmp));
        Assert.Equal(originalConfig, File.ReadAllBytes(_installA.AddonListPath));

        // 场景 D：损坏日志 → IncompleteOrCorrupted 且保留原损坏文件
        var brokenJournalPath = Path.Combine(_workDir, "journal", "corrupted-op.json");
        File.WriteAllText(brokenJournalPath, "{ \"OperationId\": \"broken\", ", new UTF8Encoding(false));

        var brokenReport = recovery.InspectReadOnly(_installA);
        var brokenItem = Assert.Single(brokenReport.ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, brokenItem.Status);
        Assert.False(brokenItem.CanAutoRecover);
        Assert.Equal("{ \"OperationId\": \"broken\", ", File.ReadAllText(brokenJournalPath));

        // 批量 RecoverAllSafe 必须跳过不可自动恢复项且不删损坏日志
        var batch = recovery.RecoverAllSafe(_installA, requireGameStopped: false);
        Assert.Equal(0, batch.Attempted);
        Assert.Equal(1, batch.SkippedManual);
        Assert.True(File.Exists(brokenJournalPath));

        // 场景 E：替换已经完成，之后在暂存位置新建的其他文件必须保留。
        File.Delete(brokenJournalPath);
        var edit2 = new AddonListEditor().Compute(
            new AddonListReader().Read(_installA.AddonListPath),
            new Dictionary<string, bool> { ["a.vpk"] = true });
        var applied2 = applier.Apply(_installA, edit2, requireGameStopped: false, TestContext.Current.CancellationToken);
        Assert.True(applied2.Success, applied2.Error);
        var j2 = AddonListApplier.ReadJournal(applied2.JournalPath!)!;
        File.WriteAllText(j2.StagedPath!, "LEFTOVER-TMP");

        var leftoverReport = recovery.InspectReadOnly(_installA);
        var leftoverItem = Assert.Single(leftoverReport.ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, leftoverItem.Status);
        Assert.False(leftoverItem.CanAutoRecover);
        var cleanLeftover = recovery.Recover(_installA, leftoverItem, requireGameStopped: false);
        Assert.False(cleanLeftover.Success);
        Assert.False(cleanLeftover.ChangedTargetFiles);
        Assert.False(cleanLeftover.CleanedUpArtifacts);
        Assert.Equal("LEFTOVER-TMP", File.ReadAllText(j2.StagedPath!));
        File.Delete(j2.StagedPath!);

        // 场景 F：config-written 后外部修改了 addonlist.txt → ExternalModified，拒绝覆盖保留现场
        File.WriteAllText(
            applied2.JournalPath!,
            File.ReadAllText(applied2.JournalPath!).Replace($"\"Stage\": \"{ApplyStage.Verified}\"", $"\"Stage\": \"{ApplyStage.ConfigWritten}\""),
            new UTF8Encoding(false));
        File.AppendAllText(_installA.AddonListPath, "// edited externally\n");
        var externalBytes = File.ReadAllBytes(_installA.AddonListPath);

        var extReport = recovery.InspectReadOnly(_installA);
        var extItem = Assert.Single(extReport.ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, extItem.Status);
        Assert.False(extItem.CanAutoRecover);
        var extExec = recovery.Recover(_installA, extItem, requireGameStopped: false);
        Assert.False(extExec.Success);
        Assert.Equal(RecoveryItemStatus.ExternalModified, extExec.FinalStatus);
        Assert.Equal(externalBytes, File.ReadAllBytes(_installA.AddonListPath));
    }

    [Fact]
    public void WriteLock_TryInspectHolder_does_not_create_lock_file_and_detects_active_holder()
    {
        var lockTarget = Path.Combine(_root, "probe-lock-dir", "target");
        Assert.False(WriteLock.TryInspectHolder(lockTarget, out var owner1));
        Assert.Null(owner1);
        Assert.False(Directory.Exists(Path.GetDirectoryName(lockTarget)!));

        using (var held = WriteLock.TryAcquire(lockTarget, "holder-proc"))
        {
            Assert.True(held.IsHeld);
            Assert.True(WriteLock.TryInspectHolder(lockTarget, out var owner2));
            Assert.Contains("holder-proc", owner2);
        }

        Assert.False(WriteLock.TryInspectHolder(lockTarget, out var owner3));
        Assert.Null(owner3);
    }

    [Fact]
    public void Crash_after_config_apply_before_parent_journal_update_still_merges_and_recovers_idempotently()
    {
        var modA = Path.Combine(_installA.WorkshopAddonsRoot, "8099.vpk");
        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/edge.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[0 1 1]\" }"),
        });

        var configBefore = File.ReadAllBytes(_installA.AddonListPath);
        var overrideSvc = new ConflictOverrideService(_manifestPath, _workDir);

        // 精准复现崩溃窗口：ApplyWithLockHeld 已替换 addonlist.txt 并落盘子日志，但在父日志推进到 ConfigWritten 前被强杀
        Assert.Throws<SimulatedCrashException>(() =>
            overrideSvc.ApplyOverrideInternal(
                _installA,
                overrideSvc.BuildPreview("materials/ui/edge.vmt", "workshop:8099", modA, "Mod Edge", new[] { "Other" }),
                requireGameStopped: false,
                cp =>
                {
                    if (cp == CommitCheckpoint.AfterConfigAppliedBeforeParentJournal)
                    {
                        throw new SimulatedCrashException("crash between child apply and parent journal update");
                    }
                }));

        var parentJournalPath = Directory.GetFiles(overrideSvc.OverrideJournalDirectory, "*.json").Single();
        var parentJournal = ConflictOverrideService.ReadOverrideJournal(parentJournalPath)!;
        Assert.Equal(OverridePatchStage.Staged, parentJournal.Stage);
        Assert.False(string.IsNullOrWhiteSpace(parentJournal.ConfigChildOperationId));
        Assert.True(File.Exists(parentJournal.ConfigChildJournalPath));

        // 重启只读体检必须合并为唯一 1 条 Recoverable（绝不拆成 2 条，更不卡死在 IncompleteOrCorrupted）
        var recovery = new OperationRecoveryService(_workDir, _manifestPath);
        var report = recovery.InspectReadOnly(_installA);
        Assert.Single(report.AllInspected);
        var item = Assert.Single(report.ActionableItems);
        Assert.Equal(RecoveryItemKind.OverridePatchTransaction, item.Kind);
        Assert.Equal(RecoveryItemStatus.Recoverable, item.Status);
        Assert.True(item.CanAutoRecover);
        Assert.Equal(parentJournal.ConfigChildOperationId, item.ChildConfigOperationId);

        // 确认恢复 → 回滚 addonlist.txt 并清理残留
        var rec1 = recovery.Recover(_installA, item, requireGameStopped: false);
        Assert.True(rec1.Success, rec1.Message);
        Assert.True(rec1.ChangedTargetFiles);
        Assert.True(rec1.RequiresRefresh);
        Assert.Equal(configBefore, File.ReadAllBytes(_installA.AddonListPath));
        Assert.False(recovery.InspectReadOnly(_installA).HasActionableItems);

        // 第二次恢复严格幂等（零改动）
        var rec2 = recovery.Recover(_installA, item, requireGameStopped: false);
        Assert.True(rec2.Success, rec2.Message);
        Assert.False(rec2.ChangedTargetFiles);
        Assert.False(rec2.CleanedUpArtifacts);
        Assert.False(rec2.RequiresRefresh);
        Assert.Equal(configBefore, File.ReadAllBytes(_installA.AddonListPath));
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("override-journal")]
    [InlineData("library-journal")]
    public void Blocked_journal_directory_is_never_reported_as_a_clean_inspection(string name)
    {
        Directory.CreateDirectory(_workDir);
        var occupied = Path.Combine(_workDir, name);
        File.WriteAllText(occupied, "keep me");
        var service = new OperationRecoveryService(_workDir);
        var pending = Assert.Single(service.InspectReadOnly(_installA).ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, pending.Status);
        Assert.False(pending.CanAutoRecover);
        Assert.Contains("未完成", pending.Summary);
        Assert.False(service.Recover(_installA, pending, requireGameStopped: false).Success);
        Assert.Equal(0, service.RecoverAllSafe(_installA, requireGameStopped: false).Attempted);
        Assert.Equal("keep me", File.ReadAllText(occupied));
        File.Move(occupied, occupied + ".saved");
        Assert.False(service.InspectReadOnly(_installA).HasActionableItems);
    }
}
