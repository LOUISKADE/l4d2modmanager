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

    [Theory]
    [InlineData("log")]
    [InlineData("stage")]
    [InlineData("kind")]
    [InlineData("digest")]
    public void Malformed_parent_never_mutates_patch_or_releases_child_for_separate_rollback(string field)
    {
        var original = CaptureTriple();
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", ["Other"]);
        Assert.Throws<SimulatedCrashException>(() =>
            svc.ApplyOverrideInternal(_installation, preview, requireGameStopped: false, checkpoint =>
            {
                if (checkpoint == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("stop");
            }));
        var path = FindLatestOverrideJournalPath();
        var valid = File.ReadAllText(path);
        var interrupted = CaptureTriple();
        var record = ConflictOverrideService.ReadOverrideJournal(path)!;
        var broken = field switch
        {
            "log" => record with { Log = null! },
            "stage" => record with { Stage = "unknown" },
            "kind" => record with { Kind = (OverrideOperationKind)99 },
            _ => record with { PatchAfter = record.PatchAfter with { Sha256 = "bad" } },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(broken));
        var recovery = new OperationRecoveryService(_workDir, _manifestPath);
        Assert.False(Assert.Single(recovery.InspectReadOnly(_installation).ActionableItems).CanAutoRecover);
        Assert.False(svc.RecoverJournal(_installation, path, requireGameStopped: false).Success);
        Assert.Equal(interrupted, CaptureTriple());
        Assert.Equal(JsonSerializer.Serialize(broken), File.ReadAllText(path));

        File.WriteAllText(path, valid);
        Assert.True(svc.RecoverJournal(_installation, path, requireGameStopped: false).Success);
        Assert.Equal(original, CaptureTriple());
        Assert.False(recovery.InspectReadOnly(_installation).HasActionableItems);
    }

    private string FindLatestOverrideJournalPath()
    {
        var dir = Path.Combine(_workDir, ConflictOverrideService.OverrideJournalFolderName);
        return Directory.GetFiles(dir, "*.json")
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
            .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy352_verified_metadata_repair_preserves_original_resources_manifest_and_switch(bool on)
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var applied = svc.ApplyOverride(_installation, preview, requireGameStopped: false);
        Assert.True(applied.Success, applied.Error);
        var reader = new ValvePakVpkReader();
        var info = reader.Read(PatchPath, TestContext.Current.CancellationToken);
        Assert.Contains("Safehouse - Mod Overrides", info.AddonInfoRaw);
        Assert.Equal(1, applied.TotalBundledFiles);
        Assert.Null(svc.InspectLegacyPatch(_installation));

        // Reconstruct the exact old on-disk format, including a completed per-install receipt.
        File.Copy(_modA, PatchPath, overwrite: true);
        var journal = ConflictOverrideService.ReadOverrideJournal(applied.JournalPath!)!;
        var oldHash = ConflictOverrideService.CaptureFileState(PatchPath);
        var record = journal with { PatchAfter = oldHash };
        File.WriteAllText(applied.JournalPath!, JsonSerializer.Serialize(record));
        if (!on)
            File.WriteAllText(_installation.AddonListPath, File.ReadAllText(_installation.AddonListPath)
                .Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
        var before = CaptureTriple();
        var oldPayload = File.ReadAllBytes(_modA);
        File.Delete(_modA); // metadata repair must never need the original download
        var proposal = Assert.IsType<LegacyPatchInfo>(svc.InspectLegacyPatch(_installation));
        Assert.True(proposal.Verified);
        Assert.Equal(before, CaptureTriple());
        var changed = svc.RepairLegacyPatch(_installation, proposal, requireGameStopped: false);
        Assert.True(changed.Success, changed.Error);
        var after = CaptureTriple();
        Assert.Equal(before.Manifest, after.Manifest);
        Assert.Equal(before.Config, after.Config);
        Assert.NotEqual(before.Patch, after.Patch);
        var names = reader.ListEntries(PatchPath, TestContext.Current.CancellationToken);
        Assert.Equal(["addoninfo.txt", "materials/ui/a.vmt"], names.Order(StringComparer.Ordinal));
        Assert.Equal(oldPayload, File.ReadAllBytes(Assert.Single(Directory.GetFiles(svc.PatchBackupDirectory))));
        Assert.Null(svc.InspectLegacyPatch(_installation));
        Assert.False(svc.RepairLegacyPatch(_installation, proposal, requireGameStopped: false).Success);
        Assert.Equal(after, CaptureTriple());
    }

    [Fact]
    public void Legacy352_clearing_an_orphan_is_reviewed_and_retains_the_original()
    {
        var service = new ConflictOverrideService(_manifestPath, _workDir);
        File.Copy(_modA, PatchPath, overwrite: false);
        var reviewed = service.ReadOverrideTargets(_installation);
        File.Copy(_modB, PatchPath, overwrite: true);
        var before = CaptureTriple();
        var blocked = service.ClearAllOverrides(_installation, requireGameStopped: false, reviewed);
        Assert.False(blocked.Success);
        Assert.Equal(before, CaptureTriple());
        var approved = service.ReadOverrideTargets(_installation);
        var cleared = service.ClearAllOverrides(_installation, requireGameStopped: false, approved);
        Assert.True(cleared.Success, cleared.Error);
        Assert.False(File.Exists(PatchPath));
        Assert.Equal(File.ReadAllBytes(_modB), File.ReadAllBytes(Assert.Single(Directory.GetFiles(service.PatchBackupDirectory))));
    }

    [Fact]
    public void Legacy352_new_override_is_first_and_removing_a_single_rule_never_reenables_a_disabled_patch()
    {
        var service = new ConflictOverrideService(_manifestPath, _workDir);
        var a = service.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var b = service.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "B", []);
        Assert.True(service.ApplyOverride(_installation, a, requireGameStopped: false).Success);
        var config = _installation.AddonListPath;
        File.WriteAllText(config, $"\"AddonList\"\n{{\n\"x.vpk\" \"1\"\n\"{ConflictOverrideService.PatchFileName}\" \"1\"\n}}\n");
        Assert.True(service.ApplyOverride(_installation, b, requireGameStopped: false).Success);
        var document = new L4D2Mods.Infrastructure.Configuration.AddonListReader().Read(config);
        Assert.Equal(ConflictOverrideService.PatchFileName, document.Entries[0].Key);
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"1\"", "\"0\"", StringComparison.Ordinal));
        var settings = File.ReadAllBytes(config);
        var result = service.RemoveRules(_installation, ["materials/ui/a.vmt"], requireGameStopped: false);
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.ActiveRuleCount);
        Assert.Equal(settings, File.ReadAllBytes(config));
    }

    [Fact]
    public void Legacy352_unowned_patch_or_changed_manifest_cannot_be_upgraded()
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var applied = svc.ApplyOverride(_installation, preview, requireGameStopped: false);
        Assert.True(applied.Success, applied.Error);
        File.Copy(_modA, PatchPath, overwrite: true);
        var notOwned = Assert.IsType<LegacyPatchInfo>(svc.InspectLegacyPatch(_installation));
        Assert.False(notOwned.Verified);
        Assert.False(svc.RepairLegacyPatch(_installation, notOwned with { Verified = true }, requireGameStopped: false).Success);
        var journal = ConflictOverrideService.ReadOverrideJournal(applied.JournalPath!)!;
        var record = journal with { PatchAfter = ConflictOverrideService.CaptureFileState(PatchPath) };
        File.WriteAllText(applied.JournalPath!, JsonSerializer.Serialize(record));
        var owned = Assert.IsType<LegacyPatchInfo>(svc.InspectLegacyPatch(_installation));
        Assert.True(owned.Verified);
        File.AppendAllText(_manifestPath, " ");
        var before = CaptureTriple();
        Assert.False(svc.RepairLegacyPatch(_installation, owned, requireGameStopped: false).Success);
        Assert.Equal(before, CaptureTriple());
        Assert.False(Directory.Exists(svc.PatchBackupDirectory));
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

    [Fact]
    public void Recovery_rechecks_the_patch_if_it_changed_while_the_manifest_was_restored()
    {
        var svc = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = svc.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "Mod A", ["Other"]);
        Assert.Throws<SimulatedCrashException>(() => svc.ApplyOverrideInternal(_installation, preview, false, step =>
        {
            if (step == CommitCheckpoint.AfterManifestWritten) throw new SimulatedCrashException("before finalization");
        }));
        var result = svc.RecoverJournalWithLocksHeld(_installation, FindLatestOverrideJournalPath(), step =>
        {
            if (step == RecoveryCheckpoint.AfterManifestRestored) File.WriteAllText(PatchPath, "external");
        }, preferRollbackOnFailure: true, requireGameStopped: false);
        Assert.False(result.Success);
        Assert.Equal("external", File.ReadAllText(PatchPath));
        Assert.True(new OperationRecoveryService(_workDir, _manifestPath).InspectReadOnly(_installation).HasActionableItems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scoped_create_update_clear_survive_restart_and_permit_the_next_operation(bool explicitPath)
    {
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var otherRoot = Path.Combine(_root, "second");
        var other = new GameInstallation
        {
            InstallRoot = otherRoot, SteamLibraryRoot = _root, GameDataRoot = Path.Combine(otherRoot, "left4dead2"),
            InstallDirectoryName = "second", IsUsable = true,
        };
        var otherPath = ConflictOverrideService.ResolveManifestPathForInstallation(other, _workDir);
        Assert.NotEqual(writer.ManifestPath, otherPath);
        File.WriteAllText(otherPath, "other installation");
        var a = writer.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var b = writer.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "B", []);
        void Stop(CommitCheckpoint step)
        {
            if (step == CommitCheckpoint.AfterManifestWritten) throw new SimulatedCrashException("restart");
        }

        foreach (var count in new[] { 1, 2, 0 })
        {
            if (count == 0)
                Assert.Throws<SimulatedCrashException>(() => writer.ClearAllOverridesInternal(_installation, false, Stop));
            else
                Assert.Throws<SimulatedCrashException>(() => writer.ApplyOverrideInternal(_installation, count == 1 ? a : b, false, Stop));
            var state = writer.ReadOverrideTargets(_installation);
            var recovery = new OperationRecoveryService(_workDir, explicitPath ? writer.ManifestPath : null);
            Assert.Empty(recovery.InspectReadOnly(other).ActionableItems);
            var item = Assert.Single(recovery.InspectReadOnly(_installation).ActionableItems);
            Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
            var result = recovery.Recover(_installation, item, false);
            Assert.True(result.Success, result.Message);
            Assert.False(result.ChangedTargetFiles);
            Assert.Equal(RecoveryItemStatus.Completed, result.FinalStatus);
            Assert.Equal(state, writer.ReadOverrideTargets(_installation));
            Assert.Equal(count, writer.LoadRules().Count);
            Assert.Equal(count != 0, File.Exists(PatchPath));
            var config = new L4D2Mods.Infrastructure.Configuration.AddonListReader().Read(_installation.AddonListPath);
            Assert.Equal(count != 0, config.Find(ConflictOverrideService.PatchFileName)?.Enabled);
            Assert.Empty(new OperationRecoveryService(_workDir).InspectReadOnly(_installation).ActionableItems);
            Assert.Equal("other installation", File.ReadAllText(otherPath));
            Assert.False(File.Exists(_manifestPath));
        }
        Assert.True(writer.ApplyOverride(_installation, a, false).Success);
    }

    [Fact]
    public void Legacy_rules_are_read_only_until_a_scoped_write_and_old_journals_reopen()
    {
        var old = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = old.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        Assert.True(old.ApplyOverride(_installation, preview, false).Success);
        var legacy = File.ReadAllBytes(_manifestPath);
        var scoped = ConflictOverrideService.ForInstallation(_installation, _workDir);
        Assert.Single(scoped.LoadRules());
        Assert.False(File.Exists(scoped.ManifestPath));
        var b = scoped.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "B", []);
        Assert.Throws<SimulatedCrashException>(() => scoped.ApplyOverrideInternal(_installation, b, false, step =>
        {
            if (step == CommitCheckpoint.AfterManifestWritten) throw new SimulatedCrashException("old version exit");
        }));
        var path = FindLatestOverrideJournalPath();
        var record = ConflictOverrideService.ReadOverrideJournal(path)!;
        File.WriteAllText(path, JsonSerializer.Serialize(record with { ManifestFileName = null }));
        var recovery = new OperationRecoveryService(_workDir);
        var candidate = Assert.Single(recovery.InspectReadOnly(_installation).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, candidate.Status);
        Assert.True(recovery.Recover(_installation, candidate, false).Success);
        Assert.Equal(legacy, File.ReadAllBytes(_manifestPath));
        Assert.Equal(2, scoped.LoadRules().Count);
    }

    [Fact]
    public void Cleanup_approval_cannot_be_used_for_a_later_rollback_without_a_config_child()
    {
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var a = writer.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var b = writer.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "B", []);
        Assert.True(writer.ApplyOverride(_installation, a, false).Success);
        var before = File.ReadAllBytes(PatchPath);
        Assert.Throws<SimulatedCrashException>(() => writer.ApplyOverrideInternal(_installation, b, false, step =>
        {
            if (step == CommitCheckpoint.AfterArtifactsStaged) throw new SimulatedCrashException("restart");
        }));
        var service = new OperationRecoveryService(_workDir);
        var cleanup = Assert.Single(service.InspectReadOnly(_installation).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, cleanup.Status);
        var record = ConflictOverrideService.ReadOverrideJournal(cleanup.JournalPath)!;
        Assert.False(record.ConfigChangePlanned);
        Assert.NotNull(LibraryFileTransaction.ConfigWriteBlocker(_workDir, _root));
        Assert.False(writer.ApplyOverride(_installation, b, false).Success);
        File.Move(record.PatchStagedPath!, PatchPath, overwrite: true);
        var state = writer.ReadOverrideTargets(_installation);
        var stale = service.Recover(_installation, cleanup, false);
        Assert.False(stale.Success);
        Assert.False(stale.ChangedTargetFiles);
        Assert.Equal(state, writer.ReadOverrideTargets(_installation));
        var reviewed = Assert.Single(service.InspectReadOnly(_installation).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, reviewed.Status);
        Assert.True(service.Recover(_installation, reviewed, false).Success);
        Assert.Equal(before, File.ReadAllBytes(PatchPath));
        Assert.Null(LibraryFileTransaction.ConfigWriteBlocker(_workDir, _root));
        Assert.True(writer.ApplyOverride(_installation, b, false).Success);
        Assert.Empty(service.InspectReadOnly(_installation).ActionableItems);
    }

    [Fact]
    public void A_legacy_artifact_without_an_identity_is_preserved_and_never_loops_as_successful_cleanup()
    {
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var a = writer.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        Assert.Throws<SimulatedCrashException>(() => writer.ApplyOverrideInternal(_installation, a, false, step =>
        {
            if (step == CommitCheckpoint.AfterManifestWritten) throw new SimulatedCrashException("old version");
        }));
        var path = FindLatestOverrideJournalPath();
        var record = ConflictOverrideService.ReadOverrideJournal(path)!;
        File.WriteAllText(path, JsonSerializer.Serialize(record with { ManifestStagedIdentity = null }));
        var service = new OperationRecoveryService(_workDir);
        var cleanup = Assert.Single(service.InspectReadOnly(_installation).ActionableItems);
        Assert.False(service.Recover(_installation, cleanup, false).Success);
        Assert.True(File.Exists(record.ManifestStagedPath));
        Assert.False(Assert.Single(service.InspectReadOnly(_installation).ActionableItems).CanAutoRecover);
        Assert.Equal(0, service.RecoverAllSafe(_installation, false).Attempted);
        Assert.Null(LibraryFileTransaction.ConfigWriteBlocker(_workDir, _root));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("different-before")]
    public void A_child_must_belong_to_the_reviewed_transaction_before_any_target_can_change(string fault)
    {
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var preview = writer.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var stop = fault == "missing" ? CommitCheckpoint.AfterManifestWritten : CommitCheckpoint.AfterPatchReplaced;
        Assert.Throws<SimulatedCrashException>(() => writer.ApplyOverrideInternal(_installation, preview, false, step =>
        {
            if (step == stop) throw new SimulatedCrashException("restart");
        }));
        var service = new OperationRecoveryService(_workDir);
        var item = Assert.Single(service.InspectReadOnly(_installation).ActionableItems);
        var childPath = item.ChildConfigJournalPath!;
        var child = AddonListApplier.ReadJournal(childPath)!;
        var state = writer.ReadOverrideTargets(_installation);
        Assert.False(writer.RecoverJournal(_installation.WithSessionCheck(() => false), item.JournalPath, false).Success);
        Assert.Equal(state, writer.ReadOverrideTargets(_installation));

        File.Move(childPath, childPath + ".saved");
        if (fault != "missing")
        {
            var different = fault == "foreign" ? child with { OperationId = "foreign" }
                : child with { BeforeSha256 = new string('F', 64) };
            File.WriteAllText(childPath, JsonSerializer.Serialize(different));
        }
        Assert.False(service.Recover(_installation, item, false).Success);
        Assert.Equal(state, writer.ReadOverrideTargets(_installation));
        Assert.DoesNotContain(service.InspectReadOnly(_installation).ActionableItems, i => i.CanAutoRecover);
        File.Move(childPath + ".saved", childPath, overwrite: true);
        Assert.Equal(1, service.RecoverAllSafe(_installation, false).Succeeded);
        Assert.Empty(service.InspectReadOnly(_installation).ActionableItems);
        Assert.Equal(fault == "missing", File.Exists(PatchPath));
    }

    [Fact]
    public void Updating_an_already_first_patch_preserves_unconfirmed_historical_names_byte_for_byte()
    {
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var a = writer.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        Assert.True(writer.ApplyOverride(_installation, a, false).Success);
        var path = _installation.AddonListPath;
        File.WriteAllText(path, File.ReadAllText(path).Replace("}", "\"武器.vpk\" \"0\"\n}"), new UTF8Encoding(false));
        var original = File.ReadAllBytes(path);
        var b = writer.BuildPreview("sound/weapons/b.wav", "workshop:222", _modB, "B", []);
        var update = writer.ApplyOverride(_installation, b, false);
        Assert.True(update.Success, update.Error);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(2, writer.LoadRules().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Scoped_metadata_repair_accepts_only_the_owning_installations_legacy_receipt(bool named)
    {
        var old = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = old.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        var result = old.ApplyOverride(_installation, preview, false);
        Assert.True(result.Success, result.Error);
        File.Copy(_modA, PatchPath, overwrite: true);
        var receipt = ConflictOverrideService.ReadOverrideJournal(result.JournalPath!)!;
        File.WriteAllText(result.JournalPath!, JsonSerializer.Serialize(receipt with
        {
            PatchAfter = ConflictOverrideService.CaptureFileState(PatchPath),
            ManifestFileName = named ? Path.GetFileName(_manifestPath) : null,
        }));
        var before = CaptureTriple();
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        var proposal = Assert.IsType<LegacyPatchInfo>(writer.InspectLegacyPatch(_installation));
        Assert.True(proposal.Verified);
        Assert.Equal(before, CaptureTriple());
        Assert.False(File.Exists(writer.ManifestPath));
        var repair = writer.RepairLegacyPatch(_installation, proposal, false);
        Assert.True(repair.Success, repair.Error);
        Assert.True(File.Exists(writer.ManifestPath));
        Assert.Equal(before.Manifest, CaptureTriple().Manifest);
        Assert.Equal(before.Config, CaptureTriple().Config);
        Assert.False(writer.RepairLegacyPatch(_installation, proposal, false).Success);
        Assert.Empty(new OperationRecoveryService(_workDir).InspectReadOnly(_installation).ActionableItems);
    }

    [Fact]
    public void Another_installation_with_a_copy_of_the_patch_cannot_claim_the_global_rules()
    {
        var original = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = original.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        Assert.True(original.ApplyOverride(_installation, preview, false).Success);
        var root = Path.Combine(_root, "other");
        var other = new GameInstallation
        {
            SteamLibraryRoot = _root, InstallRoot = root, GameDataRoot = Path.Combine(root, "left4dead2"),
            InstallDirectoryName = "other", IsUsable = true,
        };
        Directory.CreateDirectory(other.AddonsRoot);
        File.Copy(PatchPath, Path.Combine(other.AddonsRoot, ConflictOverrideService.PatchFileName));
        var otherWriter = ConflictOverrideService.ForInstallation(other, _workDir);
        Assert.Empty(otherWriter.LoadRules());
        Assert.False(File.Exists(otherWriter.ManifestPath));
        Assert.Single(ConflictOverrideService.ForInstallation(_installation, _workDir).LoadRules());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replacing_a_legacy_patch_after_open_invalidates_the_fallback_and_allows_fresh_review(bool sameBytes)
    {
        var old = new ConflictOverrideService(_manifestPath, _workDir);
        var preview = old.BuildPreview("materials/ui/a.vmt", "workshop:111", _modA, "A", []);
        Assert.True(old.ApplyOverride(_installation, preview, false).Success);
        var writer = ConflictOverrideService.ForInstallation(_installation, _workDir);
        Assert.Single(writer.LoadRules());
        var saved = PatchPath + ".previous";
        File.Move(PatchPath, saved);
        File.Copy(sameBytes ? saved : _modB, PatchPath);
        var before = CaptureTriple();
        Assert.Empty(writer.LoadRules());
        Assert.False(writer.ApplyOverride(_installation, preview, false).Success);
        Assert.Equal(before, CaptureTriple());
        Assert.False(File.Exists(writer.ManifestPath));
        File.Move(saved, PatchPath, overwrite: true);
        var fresh = ConflictOverrideService.ForInstallation(_installation, _workDir);
        Assert.Single(fresh.LoadRules());
        Assert.True(fresh.ApplyOverride(_installation, preview, false).Success);
    }
}
