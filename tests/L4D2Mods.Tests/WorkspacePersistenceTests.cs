using System.Text;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class WorkspacePersistenceTests : IDisposable
{
    private readonly string _root;

    public WorkspacePersistenceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Truncated_non_empty_primary_recovers_from_bak_and_then_rolling_backup_and_preserves_all_corrupted()
    {
        var path = Path.Combine(_root, "workspace_state.json");
        var store = new WorkspaceStateStore(path);

        // Gen 1 (will land in rolling backup)
        store.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:gen1"] = false },
            IgnoredConflictKeys = new List<string> { "gen1|sound/a.wav" },
        });
        Thread.Sleep(25);

        // Gen 2 (will land in .bak after Gen 3)
        store.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:gen2"] = true, ["local:gen2b"] = false },
            IgnoredConflictKeys = new List<string> { "gen2|models/b.mdl" },
        });
        Thread.Sleep(25);

        // Gen 3 (primary)
        store.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:gen3"] = false },
            IgnoredConflictKeys = new List<string> { "gen3|materials/c.vmt" },
        });

        Assert.True(File.Exists(path + ".bak"));
        var rolledFiles = Directory.GetFiles(Path.Combine(_root, "backups"), "workspace_state.json.*.bak");
        Assert.True(rolledFiles.Length >= 2);

        // Case 1: Primary is non-empty truncated JSON -> must recover Gen 2 from .bak!
        File.WriteAllText(path, "{\"schemaVersion\":1,\"draftOverrides\":{\"workshop:gen3\":", new UTF8Encoding(false));
        var r1 = store.LoadWithStatus();
        Assert.Equal(BackupLoadStatus.RecoveredFromBak, r1.Status);
        Assert.NotNull(r1.Value);
        Assert.True(r1.Value!.DraftOverrides["workshop:gen2"]);
        Assert.False(r1.Value.DraftOverrides["local:gen2b"]);
        Assert.Contains("gen2|models/b.mdl", r1.Value.IgnoredConflictKeys);

        // Case 2: Both primary AND .bak are corrupted -> must recover newest valid rolling backup (Gen 2)!
        File.WriteAllText(path + ".bak", "{ \"broken\": ", new UTF8Encoding(false));
        var r2 = store.LoadWithStatus();
        Assert.Equal(BackupLoadStatus.RecoveredFromRollingBackup, r2.Status);
        Assert.NotNull(r2.Value);
        Assert.True(r2.Value!.DraftOverrides["workshop:gen2"]);
        Assert.Contains("gen2|models/b.mdl", r2.Value.IgnoredConflictKeys);

        // Case 3: ALL candidates corrupted -> must return AllCorrupted and leave files untouched!
        foreach (var rf in rolledFiles)
        {
            File.WriteAllText(rf, "NOT-JSON-AT-ALL", new UTF8Encoding(false));
        }
        var primaryBefore = File.ReadAllText(path);
        var r3 = store.LoadWithStatus();
        Assert.Equal(BackupLoadStatus.AllCorrupted, r3.Status);
        Assert.Null(r3.Value);
        Assert.Equal(primaryBefore, File.ReadAllText(path));

        // Case 4: Subsequent normal save restores full recoverability
        store.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:gen4"] = true },
            IgnoredConflictKeys = new List<string> { "gen4|sound/d.wav" },
        });
        var r4 = store.LoadWithStatus();
        Assert.Equal(BackupLoadStatus.Primary, r4.Status);
        Assert.True(r4.Value!.DraftOverrides["workshop:gen4"]);
    }

    [Fact]
    public void Legitimate_empty_workspace_is_distinguished_from_corrupted_or_missing()
    {
        var path = Path.Combine(_root, "empty_ws.json");
        var store = new WorkspaceStateStore(path);

        Assert.Equal(BackupLoadStatus.Missing, store.LoadWithStatus().Status);

        store.Save(new WorkspaceStateSnapshot());
        var loaded = store.LoadWithStatus();
        Assert.Equal(BackupLoadStatus.Primary, loaded.Status);
        Assert.NotNull(loaded.Value);
        Assert.Empty(loaded.Value!.DraftOverrides);
        Assert.Empty(loaded.Value.IgnoredConflictKeys);
    }

    [Fact]
    public void ProfileStore_creates_rolling_backups_and_recovers_from_truncated_primary()
    {
        var path = Path.Combine(_root, "profiles.json");
        var store = new ProfileStore(path);

        store.Upsert(new ModProfile
        {
            Id = "p1",
            Name = "联机方案一",
            Role = "coop",
            States = new Dictionary<string, bool> { [@"workshop\111.vpk"] = true },
        });
        store.Upsert(new ModProfile
        {
            Id = "p2",
            Name = "个人方案二",
            Role = "personal",
            States = new Dictionary<string, bool> { [@"workshop\222.vpk"] = false },
        });

        Assert.True(File.Exists(path + ".bak"));

        // Truncated non-empty JSON -> recovers from .bak
        File.WriteAllText(path, "[{\"id\":\"p2\",\"name\":", new UTF8Encoding(false));
        var res = store.LoadAllWithStatus();
        Assert.Equal(BackupLoadStatus.RecoveredFromBak, res.Status);
        Assert.NotNull(res.Value);
        Assert.Contains(res.Value!, p => p.Id == "p1" && p.Name == "联机方案一");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppDataPaths_honors_L4D2MODS_DATA_DIR_override(bool quoted)
    {
        var prev = Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
        var customDir = Path.Combine(_root, "custom-data");
        try
        {
            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", quoted ? $"\"{customDir}\"" : customDir);
            var res = AppDataPaths.ResolveRoot();
            Assert.Equal(Path.GetFullPath(customDir), res.RootDirectory);
            Assert.Equal("env-override", res.Mode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", prev);
        }
    }

    [Fact]
    public void ProfileStore_blocks_concurrent_write_when_lock_is_held()
    {
        var path = Path.Combine(_root, "locked_profiles.json");
        var store = new ProfileStore(path);
        using var held = L4D2Mods.Infrastructure.Indexing.WriteLock.TryAcquire(path, "other-instance");
        Assert.True(held.IsHeld);

        var ex = Assert.Throws<IOException>(() => store.Upsert(new ModProfile
        {
            Id = "p-blocked",
            Name = "并发测试方案",
            Role = "coop",
        }));
        Assert.Contains("另一个进程正在修改方案文件", ex.Message);
    }

    [Fact]
    public void Concurrent_save_from_stale_baseline_rejects_overwrite_and_returns_latest_disk_state()
    {
        var path = Path.Combine(_root, "concurrent_ws.json");
        var installRoot = Path.Combine(_root, "Games", "L4D2_Main");
        var storeA = new WorkspaceStateStore(path);
        var storeB = new WorkspaceStateStore(path);

        // 初始状态 V1
        var initLoad = storeA.LoadForInstallation(installRoot);
        var initSave = storeA.TrySaveForInstallation(
            installRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool> { ["workshop:shared"] = true },
                IgnoredConflictKeys = new List<string> { "k0" },
            },
            initLoad.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, initSave.Status);
        Assert.Equal(1, initSave.SavedSnapshot!.Revision);

        // 实例 A 和 B 同时读取版本 V1
        var loadA = storeA.LoadForInstallation(installRoot);
        var loadB = storeB.LoadForInstallation(installRoot);
        Assert.Equal(1, loadA.Baseline.Revision);
        Assert.Equal(1, loadB.Baseline.Revision);

        // 实例 B 改模组乙并先保存 -> 成功落盘 V2
        var desiredB = new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>(loadB.Snapshot!.DraftOverrides)
            {
                ["workshop:modB"] = false,
            },
            IgnoredConflictKeys = new List<string>(loadB.Snapshot.IgnoredConflictKeys) { "kB" },
        };
        var saveB = storeB.TrySaveForInstallation(installRoot, desiredB, loadB.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, saveB.Status);
        Assert.Equal(2, saveB.SavedSnapshot!.Revision);

        // 实例 A 基于旧基线 V1 改模组甲并后保存（默认严格乐观锁）-> 必须拒绝覆盖并返回磁盘最新态 V2
        var desiredA = new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>(loadA.Snapshot!.DraftOverrides)
            {
                ["workshop:modA"] = false,
            },
            IgnoredConflictKeys = new List<string>(loadA.Snapshot.IgnoredConflictKeys) { "kA" },
        };
        var saveA = storeA.TrySaveForInstallation(installRoot, desiredA, loadA.Baseline, WorkspaceSaveMode.RejectOnConflict);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, saveA.Status);
        Assert.NotNull(saveA.CurrentOnDisk);
        Assert.Equal(2, saveA.CurrentOnDisk!.Revision);
        Assert.False(saveA.CurrentOnDisk.DraftOverrides["workshop:modB"]);
        Assert.Contains("kB", saveA.CurrentOnDisk.IgnoredConflictKeys);
        Assert.NotNull(saveA.CurrentOnDiskBaseline);
        Assert.Equal(2, saveA.CurrentOnDiskBaseline!.Revision);

        // 磁盘上必须完整保留实例 B 的结果，未被 A 静默覆盖
        var diskAfter = storeA.LoadForInstallation(installRoot);
        Assert.Equal(2, diskAfter.Snapshot!.Revision);
        Assert.False(diskAfter.Snapshot.DraftOverrides["workshop:modB"]);
        Assert.DoesNotContain("workshop:modA", diskAfter.Snapshot.DraftOverrides.Keys);
        Assert.Contains("kB", diskAfter.Snapshot.IgnoredConflictKeys);
        Assert.DoesNotContain("kA", diskAfter.Snapshot.IgnoredConflictKeys);

        // 外部篡改文件内容但未递增 Revision -> 摘要比对仍能拦截并发冲突
        var rawJson = File.ReadAllText(path, Encoding.UTF8);
        File.WriteAllText(path, rawJson.Replace("\"workshop:modB\": false", "\"workshop:modB\": true", StringComparison.Ordinal), new UTF8Encoding(false));
        var staleAfterTamper = storeB.TrySaveForInstallation(
            installRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool> { ["workshop:modC"] = true },
            },
            saveB.NewBaseline!,
            WorkspaceSaveMode.RejectOnConflict);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, staleAfterTamper.Status);
        Assert.True(staleAfterTamper.CurrentOnDisk!.DraftOverrides["workshop:modB"]);
    }

    [Fact]
    public void ThreeWayMerge_merges_non_overlapping_changes_distinguishing_delete_false_and_unignore_and_blocks_true_conflict()
    {
        var path = Path.Combine(_root, "merge_ws.json");
        var installRoot = Path.Combine(_root, "Games", "L4D2_Merge");
        var storeA = new WorkspaceStateStore(path);
        var storeB = new WorkspaceStateStore(path);

        var init = storeA.LoadForInstallation(installRoot);
        var v1 = storeA.TrySaveForInstallation(
            installRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>
                {
                    ["workshop:keep"] = true,
                    ["workshop:del_by_local"] = true,
                    ["workshop:del_by_disk"] = false,
                    ["workshop:conflict_mod"] = true,
                },
                IgnoredConflictKeys = new List<string> { "k-keep", "k-unignore-local", "k-unignore-disk" },
            },
            init.Baseline);
        Assert.True(v1.Succeeded);

        var loadLocal = storeA.LoadForInstallation(installRoot);
        var loadDisk = storeB.LoadForInstallation(installRoot);

        // 先写方（Disk）：删除 del_by_disk、新增 disk_false=false、取消忽略 k-unignore-disk、新增忽略 k-disk
        var diskNext = new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>
            {
                ["workshop:keep"] = true,
                ["workshop:del_by_local"] = true,
                ["workshop:conflict_mod"] = true,
                ["workshop:disk_false"] = false,
            },
            IgnoredConflictKeys = new List<string> { "k-keep", "k-unignore-local", "k-disk" },
        };
        var saveDisk = storeB.TrySaveForInstallation(installRoot, diskNext, loadDisk.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, saveDisk.Status);

        // 后写方（Local）：删除 del_by_local、新增 local_false=false、取消忽略 k-unignore-local、新增忽略 k-local
        var localNext = new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>
            {
                ["workshop:keep"] = true,
                ["workshop:del_by_disk"] = false,
                ["workshop:conflict_mod"] = true,
                ["workshop:local_false"] = false,
            },
            IgnoredConflictKeys = new List<string> { "k-keep", "k-unignore-disk", "k-local" },
        };
        var mergedSave = storeA.TrySaveForInstallation(installRoot, localNext, loadLocal.Baseline, WorkspaceSaveMode.ThreeWayMerge);
        Assert.Equal(WorkspaceSaveStatus.MergedAndSaved, mergedSave.Status);
        Assert.Equal(3, mergedSave.SavedSnapshot!.Revision);

        var merged = mergedSave.SavedSnapshot;
        Assert.True(merged.DraftOverrides["workshop:keep"]);
        Assert.False(merged.DraftOverrides["workshop:disk_false"]);
        Assert.False(merged.DraftOverrides["workshop:local_false"]);
        Assert.DoesNotContain("workshop:del_by_local", merged.DraftOverrides.Keys);
        Assert.DoesNotContain("workshop:del_by_disk", merged.DraftOverrides.Keys);
        Assert.Equal(new[] { "k-disk", "k-keep", "k-local" }, merged.IgnoredConflictKeys);

        // 双方同时改同一个 MOD（一个改 false、一个删除）-> 真冲突，必须拦截并报告冲突键
        var load1 = storeA.LoadForInstallation(installRoot);
        var load2 = storeB.LoadForInstallation(installRoot);

        var d1 = new Dictionary<string, bool>(load1.Snapshot!.DraftOverrides) { ["workshop:conflict_mod"] = false };
        Assert.True(storeA.TrySaveForInstallation(installRoot, load1.Snapshot with { DraftOverrides = d1 }, load1.Baseline).Succeeded);

        var d2 = new Dictionary<string, bool>(load2.Snapshot!.DraftOverrides);
        d2.Remove("workshop:conflict_mod");
        var trueConflict = storeB.TrySaveForInstallation(installRoot, load2.Snapshot with { DraftOverrides = d2 }, load2.Baseline, WorkspaceSaveMode.ThreeWayMerge);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, trueConflict.Status);
        Assert.Contains("workshop:conflict_mod", trueConflict.ConflictingDraftKeys);
        Assert.False(trueConflict.CurrentOnDisk!.DraftOverrides["workshop:conflict_mod"]);
    }

    [Fact]
    public void Workspaces_are_isolated_by_normalized_install_root_without_cross_leak_or_spurious_conflict()
    {
        var path = Path.Combine(_root, "isolated_ws.json");
        var rootA = Path.Combine(_root, "SteamA", "Left 4 Dead 2");
        var rootB = Path.Combine(_root, "SteamB", "Left 4 Dead 2");
        var store = new WorkspaceStateStore(path);

        // A 和 B 同名本地文件与同工坊 ID，先同时加载空基线
        var loadA = store.LoadForInstallation(rootA);
        var loadB = store.LoadForInstallation(rootB);

        var saveA = store.TrySaveForInstallation(
            rootA,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>
                {
                    ["workshop:12345"] = false,
                    ["local:skin.vpk"] = true,
                },
                IgnoredConflictKeys = new List<string> { "v2|workshop:12345+local:skin.vpk|models|1111222233334444" },
            },
            loadA.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, saveA.Status);

        // B 读不到 A 的任何草稿或忽略项，且用自己的空基线保存不会与 A 冲突
        var reloadB = store.LoadForInstallation(rootB);
        Assert.Empty(reloadB.Snapshot!.DraftOverrides);
        Assert.Empty(reloadB.Snapshot.IgnoredConflictKeys);

        var saveB = store.TrySaveForInstallation(
            rootB,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>
                {
                    ["workshop:12345"] = true,
                    ["local:skin.vpk"] = false,
                },
            },
            loadB.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, saveB.Status);

        // 大小写与尾部分隔符差异映射到同一个安装目录
        var verifyA = store.LoadForInstallation(rootA.ToLowerInvariant().Replace('\\', '/') + "/");
        Assert.False(verifyA.Snapshot!.DraftOverrides["workshop:12345"]);
        Assert.True(verifyA.Snapshot.DraftOverrides["local:skin.vpk"]);
        Assert.Single(verifyA.Snapshot.IgnoredConflictKeys);

        var verifyB = store.LoadForInstallation(rootB.ToUpperInvariant() + "\\");
        Assert.True(verifyB.Snapshot!.DraftOverrides["workshop:12345"]);
        Assert.False(verifyB.Snapshot.DraftOverrides["local:skin.vpk"]);
        Assert.Empty(verifyB.Snapshot.IgnoredConflictKeys);
    }

    [Fact]
    public void Legacy_v1_flat_workspace_backs_up_and_preserves_unassigned_data_when_ambiguous_or_migrates_when_explicit()
    {
        var path = Path.Combine(_root, "legacy_multi_ws.json");
        var rootA = Path.Combine(_root, "MultiA", "L4D2");
        var rootB = Path.Combine(_root, "MultiB", "L4D2");
        var store = new WorkspaceStateStore(path);

        // 先写入旧版 v1 扁平格式
        store.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:legacy99"] = false },
            IgnoredConflictKeys = new List<string> { "workshop:legacy99+local:a.vpk|sound/a.wav" },
        });

        // 多安装场景（allowAutoAttributeLegacy: false）：不误套用到 B，完整暴露 LegacySnapshot，且读取零写入
        var loadB = store.LoadForInstallation(rootB, allowAutoAttributeLegacy: false);
        Assert.Empty(loadB.Snapshot!.DraftOverrides);
        Assert.True(loadB.HasUnassignedLegacyState);
        Assert.False(loadB.IsAttributedFromLegacy);
        Assert.False(loadB.LegacySnapshot!.DraftOverrides["workshop:legacy99"]);
        Assert.False(File.Exists(store.LegacyPreMigrationBackupPath));

        // 为 B 保存独立草稿时：必须先生成 .v1.legacy.bak 备份，且 v2 文档内仍保留 LegacyUnassigned
        var saveB = store.TrySaveForInstallation(
            rootB,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool> { ["workshop:b_only"] = true },
            },
            loadB.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, saveB.Status);
        Assert.True(File.Exists(store.LegacyPreMigrationBackupPath));

        // 加载 A 仍能看到保留下来的旧版数据，并可显式导入到 A（且不破坏 B）
        var loadA = store.LoadForInstallation(rootA, allowAutoAttributeLegacy: false);
        Assert.True(loadA.HasUnassignedLegacyState);
        Assert.False(loadA.LegacySnapshot!.DraftOverrides["workshop:legacy99"]);

        // 尝试无覆盖导入到已有非空状态的 B 必须拒绝覆盖
        var blockedImport = store.MigrateLegacyToInstallation(rootB, overwriteExisting: false);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, blockedImport.Status);

        // 显式导入到 A 成功，清理未归属标记且保留 B
        var importA = store.MigrateLegacyToInstallation(rootA, overwriteExisting: false);
        Assert.Equal(WorkspaceSaveStatus.Saved, importA.Status);
        Assert.False(importA.SavedSnapshot!.DraftOverrides["workshop:legacy99"]);

        var afterA = store.LoadForInstallation(rootA);
        Assert.False(afterA.HasUnassignedLegacyState);
        Assert.False(afterA.Snapshot!.DraftOverrides["workshop:legacy99"]);

        var afterB = store.LoadForInstallation(rootB);
        Assert.True(afterB.Snapshot!.DraftOverrides["workshop:b_only"]);

        // 单安装归属明确场景（allowAutoAttributeLegacy: true）：自动归属并在首次保存时备份并迁移
        var singlePath = Path.Combine(_root, "legacy_single_ws.json");
        var singleStore = new WorkspaceStateStore(singlePath);
        singleStore.Save(new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool> { ["workshop:solo1"] = true },
        });

        var singleLoad = singleStore.LoadForInstallation(rootA, allowAutoAttributeLegacy: true);
        Assert.True(singleLoad.IsAttributedFromLegacy);
        Assert.False(singleLoad.HasUnassignedLegacyState);
        Assert.True(singleLoad.Snapshot!.DraftOverrides["workshop:solo1"]);
        Assert.False(File.Exists(singleStore.LegacyPreMigrationBackupPath));

        var singleSave = singleStore.TrySaveForInstallation(
            rootA,
            singleLoad.Snapshot with
            {
                DraftOverrides = new Dictionary<string, bool>(singleLoad.Snapshot.DraftOverrides) { ["workshop:solo2"] = false },
            },
            singleLoad.Baseline);
        Assert.Equal(WorkspaceSaveStatus.Saved, singleSave.Status);
        Assert.True(File.Exists(singleStore.LegacyPreMigrationBackupPath));
        Assert.False(singleStore.LoadForInstallation(rootA).HasUnassignedLegacyState);
    }

    [Fact]
    public void V2_store_enforces_write_lock_corruption_guards_and_100_sequential_toggles()
    {
        var path = Path.Combine(_root, "v2_guard_ws.json");
        var installRoot = Path.Combine(_root, "GuardInstall");
        var store = new WorkspaceStateStore(path);

        // 100 次连续切换终态一致
        var baseline = store.LoadForInstallation(installRoot).Baseline;
        for (var i = 1; i <= 100; i++)
        {
            var res = store.TrySaveForInstallation(
                installRoot,
                new WorkspaceStateSnapshot
                {
                    DraftOverrides = new Dictionary<string, bool> { [$"workshop:{i % 10}"] = (i % 2 == 0) },
                },
                baseline);
            Assert.Equal(WorkspaceSaveStatus.Saved, res.Status);
            Assert.Equal(i, res.SavedSnapshot!.Revision);
            baseline = res.NewBaseline!;
        }

        var reloaded = store.LoadForInstallation(installRoot);
        Assert.Equal(100, reloaded.Snapshot!.Revision);
        Assert.True(reloaded.Snapshot.DraftOverrides["workshop:0"]);

        // 跨进程锁占用时拒绝写入且返回持有者信息
        using (var held = L4D2Mods.Infrastructure.Indexing.WriteLock.TryAcquire(path, "other-desktop"))
        {
            Assert.True(held.IsHeld);
            var blocked = store.TrySaveForInstallation(
                installRoot,
                reloaded.Snapshot,
                reloaded.Baseline,
                lockTimeout: TimeSpan.Zero);
            Assert.Equal(WorkspaceSaveStatus.LockUnavailable, blocked.Status);
            Assert.Contains("other-desktop", blocked.LockOwner);
        }

        // 主文件损坏回退 .bak；全部损坏时拒绝被空状态覆盖
        File.WriteAllText(path, "{\"SchemaVersion\":2,\"Installations\":{", new UTF8Encoding(false));
        var recovered = store.LoadForInstallation(installRoot);
        Assert.Equal(BackupLoadStatus.RecoveredFromBak, recovered.BackupStatus);
        Assert.Equal(99, recovered.Snapshot!.Revision);

        File.WriteAllText(path + ".bak", "BROKEN", new UTF8Encoding(false));
        foreach (var rolled in Directory.GetFiles(Path.Combine(_root, "backups"), "v2_guard_ws.json.*.bak"))
        {
            File.WriteAllText(rolled, "BROKEN", new UTF8Encoding(false));
        }

        var allCorrupted = store.LoadForInstallation(installRoot);
        Assert.True(allCorrupted.IsAllCorrupted);
        Assert.Null(allCorrupted.Snapshot);

        var primaryBefore = File.ReadAllText(path);
        var blockedEmpty = store.TrySaveForInstallation(
            installRoot,
            new WorkspaceStateSnapshot(),
            WorkspaceBaseline.Empty,
            allowOverwriteCorrupted: true);
        Assert.Equal(WorkspaceSaveStatus.CorruptedDiskBlocked, blockedEmpty.Status);
        Assert.Equal(primaryBefore, File.ReadAllText(path));

        var blockedNonEmptyNoFlag = store.TrySaveForInstallation(
            installRoot,
            new WorkspaceStateSnapshot { DraftOverrides = new Dictionary<string, bool> { ["workshop:new"] = true } },
            WorkspaceBaseline.Empty,
            allowOverwriteCorrupted: false);
        Assert.Equal(WorkspaceSaveStatus.CorruptedDiskBlocked, blockedNonEmptyNoFlag.Status);
        Assert.Equal(primaryBefore, File.ReadAllText(path));
    }
}
