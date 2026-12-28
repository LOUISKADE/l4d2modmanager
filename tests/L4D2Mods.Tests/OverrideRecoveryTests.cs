using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// B1 跨文件事务崩溃恢复全矩阵测试：
/// 覆盖 Create / Update（改配置与不改配置） / Clear × 各阶段强杀与异常中断、
/// 恢复过程中再中断、外部篡改、备份缺失、路径越界、锁占用与双次恢复幂等性。
/// </summary>
public sealed class OverrideRecoveryTests : IDisposable
{
    private readonly string _root;
    private readonly string _workDir;
    private readonly string _manifestPath;
    private readonly GameInstallation _installation;
    private readonly string _modA;
    private readonly string _modB;

    public OverrideRecoveryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-b1-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_workDir);
        _manifestPath = Path.Combine(_workDir, "override_patch_manifest.json");

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"workshop\\111.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false));

        _modA = Path.Combine(_installation.WorkshopAddonsRoot, "111.vpk");
        _modB = Path.Combine(_installation.WorkshopAddonsRoot, "222.vpk");
        VpkPatchWriter.WriteVpk1(_modA, new Dictionary<string, byte[]>
        {
            ["materials/ui/a.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$color\" \"[1 0 0]\" }"),
        });
        VpkPatchWriter.WriteVpk1(_modB, new Dictionary<string, byte[]>
        {
            ["sound/weapons/b.wav"] = Encoding.UTF8.GetBytes("WAV-BYTES-B"),
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private string PatchPath => Path.Combine(_installation.AddonsRoot, ConflictOverrideService.PatchFileName);

    private (FileStateDigest Patch, FileStateDigest Manifest, FileStateDigest Config) CaptureTriple() => (
        ConflictOverrideService.CaptureFileState(PatchPath),
        ConflictOverrideService.CaptureFileState(_manifestPath),
        ConflictOverrideService.CaptureFileState(_installation.AddonListPath));

    private string FindLatestOverrideJournalPath()
    {
        var dir = Path.Combine(_workDir, ConflictOverrideService.OverrideJournalFolderName);
        return Directory.GetFiles(dir, "*.json")
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
            .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("manifest")]
    [InlineData("staging")]
    public void Safety352_concurrent_file_change_survives_override_commit(string target)
    {
        var service = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = service.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var foreign = "";
        var result = service.ApplyOverrideInternal(_installation, preview, false, stage =>
        {
            if (stage != CommitCheckpoint.AfterArtifactsStaged) return;
            var journal = ConflictOverrideService.ReadOverrideJournal(FindLatestOverrideJournalPath())!;
            foreign = target switch { "patch" => PatchPath, "manifest" => _manifestPath, _ => journal.PatchStagedPath! };
            File.WriteAllText(foreign, "external change");
        });
        Assert.False(result.Success);
        Assert.True(File.Exists(foreign));
        Assert.Equal("external change", File.ReadAllText(foreign));
    }

    [Fact]
    public void Safety352_cleanup_preserves_unrelated_files_and_changed_backups()
    {
        var service = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = service.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        string? userFile = null;
        string? changed = null;
        var result = service.ApplyOverrideInternal(_installation, preview, false, stage =>
        {
            if (stage != CommitCheckpoint.BeforeCleanup) return;
            var journal = ConflictOverrideService.ReadOverrideJournal(FindLatestOverrideJournalPath())!;
            changed = journal.ManifestStagedPath!;
            userFile = Path.Combine(Path.GetDirectoryName(changed)!, "my notes.txt");
            File.WriteAllText(userFile, "notes");
            File.WriteAllText(changed, "external");
        });
        Assert.True(result.Success, result.Error);
        Assert.Equal("notes", File.ReadAllText(userFile!));
        Assert.Equal("external", File.ReadAllText(changed!));
    }

    [Theory]
    [InlineData(nameof(CommitCheckpoint.AfterPreparedJournal))]
    [InlineData(nameof(CommitCheckpoint.AfterArtifactsStaged))]
    [InlineData(nameof(CommitCheckpoint.AfterConfigAppliedBeforeParentJournal))]
    [InlineData(nameof(CommitCheckpoint.AfterConfigWritten))]
    [InlineData(nameof(CommitCheckpoint.AfterPatchReplaced))]
    [InlineData(nameof(CommitCheckpoint.AfterManifestWritten))]
    [InlineData(nameof(CommitCheckpoint.BeforeCleanup))]
    public void Create_crash_at_every_checkpoint_recovers_consistently_and_is_idempotent(string crashAtName)
    {
        var crashAt = Enum.Parse<CommitCheckpoint>(crashAtName);
        var before = CaptureTriple();
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" });

        Assert.Throws<SimulatedCrashException>(() =>
            svc.ApplyOverrideInternal(_installation, preview, requireGameStopped: false, cp =>
            {
                if (cp == crashAt) throw new SimulatedCrashException($"crash at {cp}");
            }));

        var journalPath = FindLatestOverrideJournalPath();
        var journalBeforeRecover = ConflictOverrideService.ReadOverrideJournal(journalPath)!;

        // 模拟新进程启动后执行恢复
        var reopened = new ConflictOverrideService(_manifestPath, _workDir);
        var rec1 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(rec1.Success, rec1.Message);

        var afterRec1 = CaptureTriple();
        if (crashAt is CommitCheckpoint.AfterManifestWritten or CommitCheckpoint.BeforeCleanup)
        {
            Assert.Equal(OverrideRecoveryAction.FinalizedCompleted, rec1.Action);
            Assert.True(afterRec1.Patch.Matches(journalBeforeRecover.PatchAfter));
            Assert.True(afterRec1.Manifest.Matches(journalBeforeRecover.ManifestAfter));
            Assert.True(afterRec1.Config.Matches(journalBeforeRecover.ConfigAfter));
        }
        else
        {
            Assert.True(afterRec1.Patch.Matches(before.Patch));
            Assert.True(afterRec1.Manifest.Matches(before.Manifest));
            Assert.True(afterRec1.Config.Matches(before.Config));
        }

        // 不得残留任何受控临时文件
        Assert.Empty(Directory.GetFiles(_installation.AddonsRoot, ConflictOverrideService.StagedPatchPrefix + "*"));
        Assert.False(Directory.Exists(Path.Combine(_workDir, ConflictOverrideService.OverrideJournalFolderName, journalBeforeRecover.OperationId)));

        // 第二次恢复必须严格幂等（零改动）
        var journalTextAfterRec1 = File.ReadAllText(journalPath);
        var rec2 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(rec2.Success, rec2.Message);
        Assert.Equal(OverrideRecoveryAction.AlreadyClean, rec2.Action);
        Assert.False(rec2.ChangedTargetFiles);
        Assert.False(rec2.CleanedUpArtifacts);
        Assert.Equal(afterRec1, CaptureTriple());
        Assert.Equal(journalTextAfterRec1, File.ReadAllText(journalPath));
    }

    [Theory]
    [InlineData(nameof(CommitCheckpoint.AfterArtifactsStaged))]
    [InlineData(nameof(CommitCheckpoint.AfterPatchReplaced))]
    [InlineData(nameof(CommitCheckpoint.AfterManifestWritten))]
    [InlineData(nameof(CommitCheckpoint.BeforeCleanup))]
    public void Update_without_config_change_crash_recovers_consistently_and_is_idempotent(string crashAtName)
    {
        var crashAt = Enum.Parse<CommitCheckpoint>(crashAtName);
        // 先创建第一条规则，使 addonlist.txt 已登记补丁 → 第二次更新无需改配置（ConfigChangePlanned == false）
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var init = svc.ApplyOverride(
            _installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" }),
            requireGameStopped: false);
        Assert.True(init.Success, init.Error);

        var beforeUpdate = CaptureTriple();
        var previewB = svc.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "Mod B", new[] { "Other" });

        Assert.Throws<SimulatedCrashException>(() =>
            svc.ApplyOverrideInternal(_installation, previewB, requireGameStopped: false, cp =>
            {
                if (cp == crashAt) throw new SimulatedCrashException($"crash update at {cp}");
            }));

        var journalPath = FindLatestOverrideJournalPath();
        var j = ConflictOverrideService.ReadOverrideJournal(journalPath)!;
        Assert.Equal(OverrideOperationKind.Update, j.Kind);
        Assert.False(j.ConfigChangePlanned);
        Assert.Null(j.ConfigChildJournalPath);

        var reopened = new ConflictOverrideService(_manifestPath, _workDir);
        var rec1 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(rec1.Success, rec1.Message);

        var afterRec1 = CaptureTriple();
        if (crashAt is CommitCheckpoint.AfterManifestWritten or CommitCheckpoint.BeforeCleanup)
        {
            Assert.True(afterRec1.Patch.Matches(j.PatchAfter));
            Assert.True(afterRec1.Manifest.Matches(j.ManifestAfter));
            Assert.True(afterRec1.Config.Matches(beforeUpdate.Config));
        }
        else
        {
            Assert.True(afterRec1.Patch.Matches(beforeUpdate.Patch));
            Assert.True(afterRec1.Manifest.Matches(beforeUpdate.Manifest));
            Assert.True(afterRec1.Config.Matches(beforeUpdate.Config));
        }

        // 第二次恢复零变化
        var rec2 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.Equal(OverrideRecoveryAction.AlreadyClean, rec2.Action);
        Assert.False(rec2.ChangedTargetFiles);
        Assert.Equal(afterRec1, CaptureTriple());
    }

    [Theory]
    [InlineData(nameof(CommitCheckpoint.AfterArtifactsStaged))]
    [InlineData(nameof(CommitCheckpoint.AfterConfigAppliedBeforeParentJournal))]
    [InlineData(nameof(CommitCheckpoint.AfterConfigWritten))]
    [InlineData(nameof(CommitCheckpoint.AfterPatchReplaced))]
    [InlineData(nameof(CommitCheckpoint.AfterManifestWritten))]
    [InlineData(nameof(CommitCheckpoint.BeforeCleanup))]
    public void Clear_crash_at_every_checkpoint_recovers_consistently_and_is_idempotent(string crashAtName)
    {
        var crashAt = Enum.Parse<CommitCheckpoint>(crashAtName);
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        Assert.True(svc.ApplyOverride(
            _installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" }),
            requireGameStopped: false).Success);

        var beforeClear = CaptureTriple();
        Assert.True(beforeClear.Patch.Exists);

        Assert.Throws<SimulatedCrashException>(() =>
            svc.ClearAllOverridesInternal(_installation, requireGameStopped: false, cp =>
            {
                if (cp == crashAt) throw new SimulatedCrashException($"crash clear at {cp}");
            }));

        var journalPath = FindLatestOverrideJournalPath();
        var j = ConflictOverrideService.ReadOverrideJournal(journalPath)!;
        Assert.Equal(OverrideOperationKind.Clear, j.Kind);

        var reopened = new ConflictOverrideService(_manifestPath, _workDir);
        var rec1 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(rec1.Success, rec1.Message);

        var afterRec1 = CaptureTriple();
        if (crashAt is CommitCheckpoint.AfterManifestWritten or CommitCheckpoint.BeforeCleanup)
        {
            Assert.False(afterRec1.Patch.Exists);
            Assert.True(afterRec1.Manifest.Matches(j.ManifestAfter));
            Assert.True(afterRec1.Config.Matches(j.ConfigAfter));
        }
        else
        {
            Assert.True(afterRec1.Patch.Matches(beforeClear.Patch));
            Assert.True(afterRec1.Manifest.Matches(beforeClear.Manifest));
            Assert.True(afterRec1.Config.Matches(beforeClear.Config));
        }

        // 双次恢复幂等
        var rec2 = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.Equal(OverrideRecoveryAction.AlreadyClean, rec2.Action);
        Assert.False(rec2.ChangedTargetFiles);
        Assert.Equal(afterRec1, CaptureTriple());
    }

    [Fact]
    public void Normal_exception_during_commit_rolls_back_immediately_and_interrupted_recovery_is_repeatable()
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var before = CaptureTriple();
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" });

        // 1. 普通 IOException 在替换补丁后抛出 → in-process catch 立即完整回滚三文件
        var failed = svc.ApplyOverrideInternal(_installation, preview, requireGameStopped: false, cp =>
        {
            if (cp == CommitCheckpoint.AfterPatchReplaced) throw new IOException("模拟磁盘空间不足");
        });
        Assert.False(failed.Success);
        Assert.Contains("模拟磁盘空间不足", failed.Error);
        Assert.Equal(before, CaptureTriple());

        // 2. 强杀留在 AfterPatchReplaced，再模拟“恢复过程在恢复补丁后二次崩溃”，第三次运行恢复仍完整收口
        Assert.Throws<SimulatedCrashException>(() =>
            svc.ApplyOverrideInternal(_installation, preview, requireGameStopped: false, cp =>
            {
                if (cp == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("first crash");
            }));

        var journalPath = FindLatestOverrideJournalPath();
        var reopened = new ConflictOverrideService(_manifestPath, _workDir);
        Assert.Throws<SimulatedCrashException>(() =>
            reopened.RecoverJournalInternal(_installation, journalPath, requireGameStopped: false, rcp =>
            {
                if (rcp == RecoveryCheckpoint.AfterPatchRestored) throw new SimulatedCrashException("crash during recovery");
            }));

        // 补丁已恢复但 addonlist.txt 尚未回滚；再次运行恢复应补齐剩余步骤
        var recFinal = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(recFinal.Success, recFinal.Message);
        Assert.Equal(OverrideRecoveryAction.RolledBackToBefore, recFinal.Action);
        Assert.Equal(before, CaptureTriple());

        // 再跑一次严格零改动
        var recIdempotent = reopened.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.Equal(OverrideRecoveryAction.AlreadyClean, recIdempotent.Action);
        Assert.False(recIdempotent.ChangedTargetFiles);
    }

    [Fact]
    public void External_modifications_and_missing_backup_and_out_of_bounds_paths_and_lock_contention_are_safely_blocked()
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        Assert.True(svc.ApplyOverride(
            _installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" }),
            requireGameStopped: false).Success);

        // 1. 强杀在 Clear AfterPatchReplaced 后，再由外部修改 addonlist.txt → 恢复必须拒绝覆盖保留现场
        Assert.Throws<SimulatedCrashException>(() =>
            svc.ClearAllOverridesInternal(_installation, requireGameStopped: false, cp =>
            {
                if (cp == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("crash clear");
            }));
        var journalPath = FindLatestOverrideJournalPath();

        File.AppendAllText(_installation.AddonListPath, "// edited by game\n");
        var snapshotExternal = CaptureTriple();
        var extRes = svc.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.False(extRes.Success);
        Assert.Equal(OverrideRecoveryAction.BlockedExternalModification, extRes.Action);
        Assert.Contains("addonlist.txt", extRes.ExternalModifiedFiles);
        Assert.Equal(snapshotExternal, CaptureTriple());

        // 2. 外部覆盖补丁 VPK 同样被拦截
        var j = ConflictOverrideService.ReadOverrideJournal(journalPath)!;
        File.Copy(j.PatchBackupPath!, PatchPath, overwrite: true);
        File.WriteAllBytes(PatchPath, Encoding.UTF8.GetBytes("THIRD-PARTY-PATCH"));
        // 恢复 addonlist.txt 到 After 以便单独测补丁外部改动
        var childJournal = AddonListApplier.ReadJournal(j.ConfigChildJournalPath!)!;
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"workshop\\111.vpk\"\t\t\"1\"\n}\n", new UTF8Encoding(false));
        var extPatchRes = svc.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.False(extPatchRes.Success);
        Assert.Equal(OverrideRecoveryAction.BlockedExternalModification, extPatchRes.Action);
        Assert.Contains(ConflictOverrideService.PatchFileName, extPatchRes.ExternalModifiedFiles);

        // 3. 备份缺失：在新的中断场景中删掉 patch.before.bak → 必须拒绝部分回滚，绝不单方面改动配置
        var dir2 = Path.Combine(_root, "missing-bak-work");
        var manifest2 = Path.Combine(dir2, "override_patch_manifest.json");
        var svc2 = new ConflictOverrideService(manifest2, dir2);
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"workshop\\111.vpk\"\t\t\"1\"\n}\n", new UTF8Encoding(false));
        File.Delete(PatchPath);
        Assert.True(svc2.ApplyOverride(_installation, svc2.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" }), requireGameStopped: false).Success);
        Assert.Throws<SimulatedCrashException>(() =>
            svc2.ClearAllOverridesInternal(_installation, requireGameStopped: false, cp =>
            {
                if (cp == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("crash clear 2");
            }));
        var journal2Path = Directory.GetFiles(svc2.OverrideJournalDirectory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).First();
        var j2 = ConflictOverrideService.ReadOverrideJournal(journal2Path)!;
        File.Delete(j2.PatchBackupPath!);
        var configBeforeBlocked = File.ReadAllBytes(_installation.AddonListPath);
        var missingBakRes = svc2.RecoverJournal(_installation, journal2Path, requireGameStopped: false);
        Assert.False(missingBakRes.Success);
        Assert.Equal(OverrideRecoveryAction.BlockedIncompleteOrCorrupted, missingBakRes.Action);
        Assert.Equal(configBeforeBlocked, File.ReadAllBytes(_installation.AddonListPath));

        // 4. 恶意越界路径日志：绝不触碰受控目录外的目标文件
        var outsideFile = Path.Combine(_root, "outside_precious.txt");
        File.WriteAllText(outsideFile, "DO-NOT-TOUCH");
        var evilJournalPath = Path.Combine(svc2.OverrideJournalDirectory, "evil.json");
        var evilJournal = j2 with { PatchStagedPath = outsideFile };
        File.WriteAllText(evilJournalPath, JsonSerializer.Serialize(evilJournal));
        var evilRes = svc2.RecoverJournal(_installation, evilJournalPath, requireGameStopped: false);
        Assert.False(evilRes.Success);
        Assert.Equal(OverrideRecoveryAction.BlockedIncompleteOrCorrupted, evilRes.Action);
        Assert.True(File.Exists(outsideFile));
        Assert.Equal("DO-NOT-TOUCH", File.ReadAllText(outsideFile));

        // 5. 锁占用（无论是清单锁还是配置锁）均清晰拦截不破坏现场
        using (var heldConfig = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(dir2), "other-app"))
        {
            Assert.True(heldConfig.IsHeld);
            var lockRes = svc2.RecoverJournal(_installation, journal2Path, requireGameStopped: false);
            Assert.False(lockRes.Success);
            Assert.Equal(OverrideRecoveryAction.BlockedLockHeld, lockRes.Action);
            Assert.Contains("other-app", lockRes.LockOwner);

            var applyBlocked = svc2.ApplyOverride(
                _installation,
                svc2.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "Mod B", new[] { "Other" }),
                requireGameStopped: false);
            Assert.False(applyBlocked.Success);
            Assert.Contains("other-app", applyBlocked.Error);
        }
    }

    [Fact]
    public void Update_with_config_change_crash_rolls_back_all_three_files_and_is_idempotent()
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        Assert.True(svc.ApplyOverride(
            _installation,
            svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", new[] { "Other" }),
            requireGameStopped: false).Success);

        // 将 addonlist.txt 中补丁设为停用 "0"，使后续 Update 同时触发 ConfigChangePlanned = true
        var text = File.ReadAllText(_installation.AddonListPath, Encoding.UTF8);
        File.WriteAllText(
            _installation.AddonListPath,
            text.Replace($"\"{ConflictOverrideService.PatchFileName}\"\t\t\"1\"", $"\"{ConflictOverrideService.PatchFileName}\"\t\t\"0\""),
            new UTF8Encoding(false));

        var beforeUpdate = CaptureTriple();
        Assert.Throws<SimulatedCrashException>(() =>
            svc.ApplyOverrideInternal(
                _installation,
                svc.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "Mod B", new[] { "Other" }),
                requireGameStopped: false,
                cp =>
                {
                    if (cp == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("crash update with config");
                }));

        var journalPath = FindLatestOverrideJournalPath();
        var j = ConflictOverrideService.ReadOverrideJournal(journalPath)!;
        Assert.Equal(OverrideOperationKind.Update, j.Kind);
        Assert.True(j.ConfigChangePlanned);
        Assert.NotNull(j.ConfigChildJournalPath);

        var rec1 = svc.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.True(rec1.Success, rec1.Message);
        Assert.Equal(OverrideRecoveryAction.RolledBackToBefore, rec1.Action);
        Assert.Equal(beforeUpdate, CaptureTriple());

        var rec2 = svc.RecoverJournal(_installation, journalPath, requireGameStopped: false);
        Assert.Equal(OverrideRecoveryAction.AlreadyClean, rec2.Action);
        Assert.False(rec2.ChangedTargetFiles);
    }
}
