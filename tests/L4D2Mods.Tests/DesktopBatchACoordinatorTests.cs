using System.Collections.ObjectModel;
using L4D2Mods.Core.Collections;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DesktopBatchACoordinatorTests : IDisposable
{
    private readonly string _root;

    public DesktopBatchACoordinatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batcha-desk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private GameInstallation CreateInstallation(string name)
    {
        var installRoot = Path.Combine(_root, name);
        var gameDataRoot = Path.Combine(installRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameDataRoot, "addons", "workshop"));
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

    private static ModEntry MakeModEntry(string key, string name, bool? enabled, string installRoot) => new()
    {
        StableKey = key,
        Source = key.StartsWith("workshop:", StringComparison.Ordinal) ? ModSource.Workshop : ModSource.Local,
        WorkshopId = key.StartsWith("workshop:", StringComparison.Ordinal) ? key["workshop:".Length..] : null,
        DisplayName = name,
        AddonListKey = name + ".vpk",
        Shape = ModPackageShape.SingleFile,
        Enabled = enabled,
        Members = new[]
        {
            new ModMember
            {
                AbsolutePath = Path.Combine(installRoot, "left4dead2", "addons", name + ".vpk"),
                RelativeName = name + ".vpk",
                Role = "vpk",
                Bytes = 2048,
                LastWriteUtc = DateTimeOffset.UnixEpoch,
            },
        },
        Vpk = new VpkSummary { EntryCount = 4, HasMissions = false },
    };

    private static ConflictReport MakeConflictReport(
        int enabledMods,
        int analyzedMods,
        params ResourceConflict[] conflicts) => new()
    {
        TotalMods = enabledMods,
        EnabledMods = enabledMods,
        AnalyzedMods = analyzedMods,
        TotalEntries = conflicts.Length * 2,
        Conflicts = conflicts,
        Elapsed = TimeSpan.FromMilliseconds(12),
    };

    private static ResourceConflict MakeConflict(
        string entryPath,
        string topLevel,
        string modAKey,
        string modBKey,
        bool sameContent = false) => new()
    {
        EntryPath = entryPath,
        TopLevel = topLevel,
        SameContent = sameContent,
        IsMetadata = false,
        Providers = new[]
        {
            new ConflictProvider { StableKey = modAKey, DisplayName = modAKey, Crc32 = 0x11111111, Length = 100 },
            new ConflictProvider { StableKey = modBKey, DisplayName = modBKey, Crc32 = sameContent ? 0x11111111u : 0x22222222u, Length = 100 },
        },
    };

    // ==================== A1: READ-ONLY EXACT INDEX & OPERATION TARGET GUARD ====================

    [Fact]
    public void A1_ReadOnly_dual_install_selects_B_and_unindexed_C_clears_ui_while_preserving_persisted_draft()
    {
        var dbPath = Path.Combine(_root, "catalog.db");
        var wsPath = Path.Combine(_root, "workspace_state.json");
        var installA = CreateInstallation("GameA");
        var installB = CreateInstallation("GameB");
        var installC = CreateInstallation("GameC");

        // 预先为目录 C 保存一份持久化草稿，确保后续在只读无索引态绝不被冲掉
        var wsStore = new WorkspaceStateStore(wsPath);
        var savedC = wsStore.TrySaveForInstallation(
            installC.InstallRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:c-draft"] = false },
                IgnoredConflictKeys = new List<string> { "v2|a+b|models|0123456789abcdef" },
            },
            WorkspaceBaseline.Empty);
        Assert.True(savedC.Succeeded);

        using (var writer = new IndexStore(dbPath, requireWriteAccess: true))
        {
            writer.Initialize();
            var idA = writer.EnsureInstallation(installA);
            var idB = writer.EnsureInstallation(installB);
            writer.Upsert(idA, MakeModEntry("local:mod-a", "mod_a", true, installA.InstallRoot), "fp-a", epoch: 1);
            writer.Upsert(idB, MakeModEntry("local:mod-b", "mod_b", true, installB.InstallRoot), "fp-b", epoch: 2);

            // 写实例持锁期间打开只读实例
            using var reader = new IndexStore(dbPath, requireWriteAccess: false);
            Assert.True(reader.IsReadOnly);
            reader.Initialize();

            // 1) 选择目录 B：精准返回 B 的模组，绝不回退首条目录 A
            var matchedB = reader.TryFindInstallationId(installB);
            Assert.NotNull(matchedB);
            var resB = OperationTargetGuard.ResolveReadOnlyIndexResult(installB, matchedB, reader.Query(matchedB!.Value));
            Assert.True(resB.HasTrustedSnapshot);
            var modB = Assert.Single(resB.Mods);
            Assert.Equal("local:mod-b", modB.StableKey);

            // 2) 切换到未入库的目录 C：不回退 A/B，明确提示且要求清空上一目录 UI 并保留持久化草稿
            var matchedC = reader.TryFindInstallationId(installC);
            Assert.Null(matchedC);
            var resC = OperationTargetGuard.ResolveReadOnlyIndexResult(installC, matchedC, Array.Empty<CachedMod>());
            Assert.False(resC.HasTrustedSnapshot);
            Assert.Empty(resC.Mods);
            Assert.Equal(OperationTargetGuard.ReadOnlyMissingIndexMessage, resC.MissingIndexMessage);
            Assert.True(resC.ShouldClearPreviousUiSnapshot);
            Assert.True(resC.ShouldPreservePersistedDraft);

            // 验证目录 C 的持久化草稿完好无损
            var reloadC = wsStore.LoadForInstallation(installC.InstallRoot);
            Assert.False(reloadC.Snapshot!.DraftOverrides["local:c-draft"]);
            Assert.Contains("v2|a+b|models|0123456789abcdef", reloadC.Snapshot.IgnoredConflictKeys);
        }

        // 3) 写锁释放后写入 C，再刷新可正常读取 C
        using (var writer2 = new IndexStore(dbPath, requireWriteAccess: true))
        {
            writer2.Initialize();
            var idC = writer2.EnsureInstallation(installC);
            writer2.Upsert(idC, MakeModEntry("local:mod-c", "mod_c", true, installC.InstallRoot), "fp-c", epoch: 3);
            var resCNow = OperationTargetGuard.ResolveReadOnlyIndexResult(installC, idC, writer2.Query(idC));
            Assert.True(resCNow.HasTrustedSnapshot);
            Assert.Equal("local:mod-c", Assert.Single(resCNow.Mods).StableKey);
        }
    }

    [Fact]
    public void A1_TargetGuard_blocks_untrusted_snapshot_directory_mismatch_and_prefix_path_collision()
    {
        var installA = CreateInstallation("L4D2");
        var installA2 = CreateInstallation("L4D2_Backup");
        var guard = new OperationTargetGuard();

        guard.CommitTrustedSnapshot(installA, installA.AddonListPath, isIndexReadOnly: false, indexReadOnlyReason: null);
        guard.RecordLastJournal(installA);
        guard.RecordLoadedPack(installA);
        guard.RecordPendingOverride(installA);
        guard.RecordPendingSync(installA);

        Assert.True(guard.ValidateGameMutation("应用更改", requireBaselineMatch: true).Allowed);
        Assert.True(OperationTargetGuard.ValidateModPathForInstallation(
            installA,
            Path.Combine(installA.AddonsRoot, "ok.vpk"),
            "ok").Allowed);

        // 前缀相近目录 L4D2_Backup 不得被当成 L4D2 内部路径
        var crossPath = OperationTargetGuard.ValidateModPathForInstallation(
            installA,
            Path.Combine(installA2.AddonsRoot, "evil.vpk"),
            "evil");
        Assert.False(crossPath.Allowed);

        // 切目录到 L4D2_Backup 但尚无索引快照 -> 所有写入、套用、导出与旧目录上下文全部阻止
        var switched = guard.BeginInstallationContext(installA2);
        Assert.True(switched);
        Assert.False(guard.HasTrustedSnapshot);
        Assert.Null(guard.LastJournalInstallRoot);
        Assert.Null(guard.LoadedPackInstallRoot);
        Assert.Null(guard.PendingOverrideInstallRoot);
        Assert.Null(guard.PendingSyncInstallRoot);

        guard.MarkNoTrustedSnapshot(installA2, isIndexReadOnly: true, indexReadOnlyReason: OperationTargetGuard.ReadOnlyMissingIndexMessage);
        var blockedApply = guard.ValidateGameMutation("应用更改", requireBaselineMatch: true);
        Assert.False(blockedApply.Allowed);
        Assert.Contains("尚无可用索引", blockedApply.Reason);

        var blockedExport = guard.ValidateExport("导出联机包");
        Assert.False(blockedExport.Allowed);

        // 即使手工传入旧目录 A 的 artifact root 也会被目录不匹配拦截
        guard.CommitTrustedSnapshot(installA2, installA2.AddonListPath, isIndexReadOnly: false, indexReadOnlyReason: null);
        var mismatchRevert = guard.ValidateGameMutation(
            "撤销上次写入",
            scopedArtifactInstallRoot: OperationTargetGuard.NormalizePath(installA.InstallRoot),
            scopedArtifactLabel: "上次写入快照",
            requireScopedArtifactPresent: true);
        Assert.False(mismatchRevert.Allowed);
        Assert.Contains("其他游戏目录", mismatchRevert.Reason);

        // 基线路径指向 A 的 addonlist.txt 时也拒绝写入 B
        guard.CommitTrustedSnapshot(installA2, installA.AddonListPath, isIndexReadOnly: false, indexReadOnlyReason: null);
        var mismatchBaseline = guard.ValidateGameMutation("应用更改", requireBaselineMatch: true);
        Assert.False(mismatchBaseline.Allowed);
        Assert.Contains("基线", mismatchBaseline.Reason);
    }

    [Fact]
    public void A1_TargetGuard_separates_index_readonly_from_game_directory_unwritable()
    {
        var install = CreateInstallation("GameRO");
        var guard = new OperationTargetGuard();

        // 场景 1：仅索引库只读（另一进程持 SQLite 锁），但当前目录有可信快照、游戏目录未报不可写
        guard.CommitTrustedSnapshot(install, install.AddonListPath, isIndexReadOnly: true, indexReadOnlyReason: "lock held");
        Assert.True(guard.IsIndexReadOnly);
        Assert.True(guard.ValidateReadOnlyView("浏览模组").Allowed);
        Assert.True(guard.ValidateExport("导出联机包").Allowed);
        Assert.True(guard.ValidateGameMutation("应用更改", requireBaselineMatch: true).Allowed);

        // 场景 2：探测出游戏目录本身不可写 -> 阻止写游戏目录，但不无故禁用只读查看与只读导出
        guard.UpdateGameDirectoryWriteCapability(install, WriteCapability.ReadOnly, "Access denied");
        Assert.True(guard.ValidateReadOnlyView("浏览模组与预检").Allowed);
        Assert.True(guard.ValidateExport("导出联机包").Allowed);
        var blockedWrite = guard.ValidateGameMutation("应用更改", requireBaselineMatch: true);
        Assert.False(blockedWrite.Allowed);
        Assert.Contains("游戏目录不可写", blockedWrite.Reason);
    }

    // ==================== A2: DRAFT PREVIEW RACES, STALE INVALIDATION & REPORT SEPARATION ====================

    [Fact]
    public async Task A2_FirstSent_LastArrived_discards_older_preview_and_old_finally_never_clears_newer_IsBusy()
    {
        var install = CreateInstallation("RaceGame");
        var busy = new BusyOperationCoordinator();
        var coordinator = new DraftConflictPreviewCoordinator();
        coordinator.CommitDiskReport(
            install,
            MakeConflictReport(2, 2),
            new Dictionary<string, List<string>>(StringComparer.Ordinal),
            patchModDiskEnabled: false);

        var analyzer = new ControlledConflictAnalyzer();
        var overrides1 = new Dictionary<string, bool>(StringComparer.Ordinal) { ["m1"] = true, ["m2"] = true };
        var overrides2 = new Dictionary<string, bool>(StringComparer.Ordinal) { ["m1"] = true, ["m3"] = true };
        var titles = new Dictionary<string, string>(StringComparer.Ordinal) { ["m1"] = "M1", ["m2"] = "M2", ["m3"] = "M3" };

        // 1) 请求 #1 发出（忽略取消令牌，模拟同步 ValvePak 稍晚才返回）
        var ct = TestContext.Current.CancellationToken;
        var req1Tcs = analyzer.EnqueueControlledCall(honorCancellation: false);
        var task1 = coordinator.RunPreviewAsync(install, overrides1, titles, patchModDraftEnabled: false, analyzer, busy, ct);
        await analyzer.WaitForCallCountAsync(1);
        Assert.True(busy.IsBusy);

        // 启动后修改调用方传入的原始字典，验证后台拿到的是不可变副本
        overrides1["m1"] = false;
        Assert.True(analyzer.CapturedCalls[0].EnabledOverrides!["m1"]);

        // 2) 请求 #2 发出（取代 #1）
        var req2Tcs = analyzer.EnqueueControlledCall(honorCancellation: true);
        var task2 = coordinator.RunPreviewAsync(install, overrides2, titles, patchModDraftEnabled: false, analyzer, busy, ct);
        await analyzer.WaitForCallCountAsync(2);
        Assert.True(busy.IsBusy);
        Assert.Equal(2, busy.ActiveCount);

        // 2a) 先验证旧任务 #1 在 #2 仍在运行时先退出，其 finally 绝不能把 #2 的 IsBusy 清零
        var staleReport1 = MakeConflictReport(2, 2, MakeConflict("models/old.mdl", "models", "m1", "m2"));
        req1Tcs.SetResult(staleReport1);
        var res1 = await task1;
        Assert.Equal(DraftPreviewOutcome.DiscardedStale, res1.Outcome);
        Assert.True(busy.IsBusy); // #2 仍在跑，绝不能被 #1 的 finally 清除！
        Assert.Equal(ConflictReportSource.Disk, coordinator.ActiveReport!.Source);

        // 2b) 请求 #2 完成 -> 生效并释放忙碌态
        var freshReport2 = MakeConflictReport(2, 2, MakeConflict("sound/new.wav", "sound", "m1", "m3"));
        req2Tcs.SetResult(freshReport2);
        var res2 = await task2;
        Assert.Equal(DraftPreviewOutcome.Applied, res2.Outcome);
        Assert.False(busy.IsBusy);
        Assert.Equal(ConflictReportSource.DraftPreview, coordinator.ActiveReport!.Source);
        Assert.Equal("sound/new.wav", Assert.Single(coordinator.ActiveReport.Report.Conflicts).EntryPath);

        // 3) 反向顺序（真正先发后至）：#3 先发，#4 后发但先完成，#3 最后到达 -> #3 必须被丢弃，保留 #4
        var req3Tcs = analyzer.EnqueueControlledCall(honorCancellation: false);
        var task3 = coordinator.RunPreviewAsync(install, overrides1, titles, patchModDraftEnabled: false, analyzer, busy, ct);
        await analyzer.WaitForCallCountAsync(3);

        var req4Tcs = analyzer.EnqueueControlledCall(honorCancellation: true);
        var task4 = coordinator.RunPreviewAsync(install, overrides2, titles, patchModDraftEnabled: true, analyzer, busy, ct);
        await analyzer.WaitForCallCountAsync(4);

        var report4 = MakeConflictReport(2, 2, MakeConflict("materials/win4.vmt", "materials", "m1", "m3"));
        req4Tcs.SetResult(report4);
        var res4 = await task4;
        Assert.Equal(DraftPreviewOutcome.Applied, res4.Outcome);
        Assert.Equal("materials/win4.vmt", Assert.Single(coordinator.ActiveReport!.Report.Conflicts).EntryPath);

        var report3Late = MakeConflictReport(2, 2, MakeConflict("models/late3.mdl", "models", "m1", "m2"));
        req3Tcs.SetResult(report3Late);
        var res3 = await task3;
        Assert.Equal(DraftPreviewOutcome.DiscardedStale, res3.Outcome);
        Assert.Equal("materials/win4.vmt", Assert.Single(coordinator.ActiveReport!.Report.Conflicts).EntryPath);
        Assert.True(coordinator.ActiveReport.PatchModEnabledInReport);
        Assert.False(busy.IsBusy);
    }

    [Fact]
    public async Task A2_SwitchDirectory_SwitchProfile_and_Cancel_discard_stale_preview_and_keep_new_busy()
    {
        var installA = CreateInstallation("DirA");
        var installB = CreateInstallation("DirB");
        var busy = new BusyOperationCoordinator();
        var coordinator = new DraftConflictPreviewCoordinator();
        var analyzer = new ControlledConflictAnalyzer();

        coordinator.CommitDiskReport(installA, MakeConflictReport(1, 1), new Dictionary<string, List<string>>(), false);

        // 1) 预检进行中切换目录到 B + B 的扫描接管 IsBusy
        var ct = TestContext.Current.CancellationToken;
        var tcsDirSwitch = analyzer.EnqueueControlledCall(honorCancellation: false);
        var previewTask = coordinator.RunPreviewAsync(
            installA,
            new Dictionary<string, bool> { ["a"] = true },
            new Dictionary<string, string> { ["a"] = "A" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(1);

        var scanLeaseB = busy.Acquire("load-index", "正在扫描 DirB…");
        coordinator.BeginLibraryTransition(installB.InstallRoot);

        tcsDirSwitch.SetResult(MakeConflictReport(2, 2, MakeConflict("models/from_a.mdl", "models", "a", "b")));
        var switchOutcome = await previewTask;
        Assert.Equal(DraftPreviewOutcome.DiscardedStale, switchOutcome.Outcome);
        Assert.True(busy.IsBusy);
        Assert.Equal("正在扫描 DirB…", busy.BusyMessage);
        Assert.Equal(ConflictReportSource.Disk, coordinator.ActiveReport!.Source);
        busy.Release(scanLeaseB);
        Assert.False(busy.IsBusy);

        // 2) 预检进行中套用方案修改草稿 -> 丢弃旧结果
        coordinator.CommitDiskReport(installB, MakeConflictReport(1, 1), new Dictionary<string, List<string>>(), false);
        var tcsProfile = analyzer.EnqueueControlledCall(honorCancellation: false);
        var profilePreviewTask = coordinator.RunPreviewAsync(
            installB,
            new Dictionary<string, bool> { ["b1"] = true },
            new Dictionary<string, string> { ["b1"] = "B1" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(2);

        coordinator.NotifyEffectiveDraftChanged();
        tcsProfile.SetResult(MakeConflictReport(2, 2, MakeConflict("sound/stale.wav", "sound", "b1", "b2")));
        var profileOutcome = await profilePreviewTask;
        Assert.Equal(DraftPreviewOutcome.DiscardedStale, profileOutcome.Outcome);
        Assert.Equal(ConflictReportSource.Disk, coordinator.ActiveReport!.Source);

        // 3) 显式取消预检（遵守取消令牌）且新任务已获取忙碌令牌时，不清除新任务 IsBusy
        var tcsCancel = analyzer.EnqueueControlledCall(honorCancellation: true);
        var cancelPreviewTask = coordinator.RunPreviewAsync(
            installB,
            new Dictionary<string, bool> { ["b1"] = true },
            new Dictionary<string, string> { ["b1"] = "B1" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(3);

        var newerLease = busy.Acquire("apply-draft", "正在应用更改…");
        coordinator.CancelActivePreview();
        var cancelOutcome = await cancelPreviewTask;
        Assert.Equal(DraftPreviewOutcome.Cancelled, cancelOutcome.Outcome);
        Assert.True(busy.IsBusy);
        Assert.Equal("正在应用更改…", busy.BusyMessage);
        busy.Release(newerLease);
        Assert.False(busy.IsBusy);
        _ = tcsCancel;
    }

    [Fact]
    public async Task A2_ModifyDraft_after_success_marks_stale_and_skipped_broken_mod_cannot_claim_no_conflicts()
    {
        var install = CreateInstallation("StaleGame");
        var busy = new BusyOperationCoordinator();
        var coordinator = new DraftConflictPreviewCoordinator();
        var analyzer = new ControlledConflictAnalyzer();

        coordinator.CommitDiskReport(install, MakeConflictReport(2, 2), new Dictionary<string, List<string>>(), false);

        // 1) 预检全部通过（0 冲突、0 跳过）-> 绿色成功态
        var ct = TestContext.Current.CancellationToken;
        var tcsOk = analyzer.EnqueueControlledCall(honorCancellation: true);
        var previewTask = coordinator.RunPreviewAsync(
            install,
            new Dictionary<string, bool> { ["m1"] = true, ["m2"] = true },
            new Dictionary<string, string> { ["m1"] = "M1", ["m2"] = "M2" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(1);
        tcsOk.SetResult(MakeConflictReport(enabledMods: 2, analyzedMods: 2));
        var okResult = await previewTask;

        Assert.Equal(DraftPreviewOutcome.Applied, okResult.Outcome);
        Assert.Equal("success", okResult.ToastSeverity);
        Assert.False(coordinator.IsDraftPreviewStale);
        var freshBanner = coordinator.BuildBannerPresentation();
        Assert.Equal("OK", freshBanner.EmptyStateGlyph);
        Assert.Equal("#8BC34A", freshBanner.EmptyStateGlyphFg);

        // 2) 手动预检成功后再改草稿 -> 立即标出「草稿已变化，请重新预检」，不再保留绿色状态或 OK 状态
        var becameStale = coordinator.NotifyEffectiveDraftChanged();
        Assert.True(becameStale);
        Assert.True(coordinator.IsDraftPreviewStale);
        var staleBanner = coordinator.BuildBannerPresentation();
        Assert.True(staleBanner.IsVisible);
        Assert.True(staleBanner.IsStaleDraftPreview);
        Assert.Contains("草稿已变化，请重新预检", staleBanner.Text);
        Assert.Equal("#FBBF24", staleBanner.ForegroundHex);
        Assert.Contains("草稿已变化", staleBanner.EmptyStateText);
        Assert.Equal("WARN", staleBanner.EmptyStateGlyph);
        Assert.Equal("#FBBF24", staleBanner.EmptyStateGlyphFg);

        // 3) 存在跳过坏包（Enabled=3, Analyzed=2, Conflicts=0）-> 绝不能给绿色成功、OK 状态或宣称无冲突
        var tcsBroken = analyzer.EnqueueControlledCall(honorCancellation: true);
        var brokenTask = coordinator.RunPreviewAsync(
            install,
            new Dictionary<string, bool> { ["m1"] = true, ["m2"] = true, ["bad"] = true },
            new Dictionary<string, string> { ["m1"] = "M1", ["m2"] = "M2", ["bad"] = "Bad" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(2);
        tcsBroken.SetResult(MakeConflictReport(enabledMods: 3, analyzedMods: 2));
        var brokenResult = await brokenTask;

        Assert.Equal(DraftPreviewOutcome.Applied, brokenResult.Outcome);
        Assert.Equal("warning", brokenResult.ToastSeverity);
        Assert.Contains("1 个启用包未能检查", brokenResult.ToastMessage);
        Assert.Contains("不能宣称无冲突", brokenResult.ToastMessage);

        var brokenBanner = coordinator.BuildBannerPresentation();
        Assert.True(brokenBanner.IsVisible);
        Assert.Contains("1 个启用包未能检查", brokenBanner.Text);
        Assert.Contains("无法确认无冲突", brokenBanner.Text);
        Assert.Contains("不能确认无冲突", brokenBanner.EmptyStateText);
        Assert.Equal("WARN", brokenBanner.EmptyStateGlyph);
        Assert.Equal("#FBBF24", brokenBanner.EmptyStateGlyphFg);
    }

    [Fact]
    public async Task A2_Disk_vs_Draft_opposite_override_patch_states_and_ignore_preserves_report_source_and_migrates_legacy_keys()
    {
        var install = CreateInstallation("PatchStateGame");
        var busy = new BusyOperationCoordinator();
        var coordinator = new DraftConflictPreviewCoordinator();
        var analyzer = new ControlledConflictAnalyzer();

        var conflict = MakeConflict("models/weapons/rifle_b.mdl", "models", "modA", "modB");
        var report = MakeConflictReport(2, 2, conflict);
        var rules = new[]
        {
            new OverrideRuleRecord
            {
                ConflictPath = "models/weapons/rifle_b.mdl",
                WinnerStableKey = "modA",
                WinnerDisplayName = "Mod A",
                LoserDisplayNames = new[] { "Mod B" },
                BundledFiles = new[] { "models/weapons/rifle_b.mdl" },
                CreatedUtc = DateTimeOffset.UtcNow,
            },
        };

        // 1) 补丁磁盘启用（DiskEnabled=true），草稿停用（DraftEnabled=false）
        var diskState = coordinator.CommitDiskReport(install, report, report.BuildResourcePathsByMod(), patchModDiskEnabled: true);
        var diskMap = ConflictGrouping.BuildActiveOverrideMap(rules, diskState.PatchModEnabledInReport);
        var diskGroups = ConflictGrouping.GroupConflicts(diskState.Report, diskMap);
        Assert.True(Assert.Single(diskGroups).IsOverridden);

        var ct = TestContext.Current.CancellationToken;
        var tcsDraftOff = analyzer.EnqueueControlledCall(honorCancellation: true);
        var draftTaskOff = coordinator.RunPreviewAsync(
            install,
            new Dictionary<string, bool> { ["modA"] = true, ["modB"] = true, ["patch"] = false },
            new Dictionary<string, string> { ["modA"] = "Mod A", ["modB"] = "Mod B" },
            patchModDraftEnabled: false,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(1);
        tcsDraftOff.SetResult(report);
        var draftOffRes = await draftTaskOff;

        Assert.Equal(ConflictReportSource.DraftPreview, draftOffRes.AppliedState!.Source);
        Assert.False(draftOffRes.AppliedState.PatchModEnabledInReport);
        var draftOffMap = ConflictGrouping.BuildActiveOverrideMap(rules, draftOffRes.AppliedState.PatchModEnabledInReport);
        var draftOffGroups = ConflictGrouping.GroupConflicts(draftOffRes.AppliedState.Report, draftOffMap);
        Assert.False(Assert.Single(draftOffGroups).IsOverridden);

        // 2) 反向：补丁磁盘停用（DiskEnabled=false），草稿启用（DraftEnabled=true）
        var diskOffState = coordinator.CommitDiskReport(install, report, report.BuildResourcePathsByMod(), patchModDiskEnabled: false);
        Assert.False(Assert.Single(ConflictGrouping.GroupConflicts(diskOffState.Report, ConflictGrouping.BuildActiveOverrideMap(rules, diskOffState.PatchModEnabledInReport))).IsOverridden);

        var tcsDraftOn = analyzer.EnqueueControlledCall(honorCancellation: true);
        var draftTaskOn = coordinator.RunPreviewAsync(
            install,
            new Dictionary<string, bool> { ["modA"] = true, ["modB"] = true, ["patch"] = true },
            new Dictionary<string, string> { ["modA"] = "Mod A", ["modB"] = "Mod B" },
            patchModDraftEnabled: true,
            analyzer,
            busy,
            ct);
        await analyzer.WaitForCallCountAsync(2);
        tcsDraftOn.SetResult(report);
        var draftOnRes = await draftTaskOn;
        Assert.True(Assert.Single(ConflictGrouping.GroupConflicts(draftOnRes.AppliedState!.Report, ConflictGrouping.BuildActiveOverrideMap(rules, draftOnRes.AppliedState.PatchModEnabledInReport))).IsOverridden);

        // 3) 忽略/恢复忽略后保持当前报告来源不变，且验证旧版 v1 忽略键兼容与新增路径重提醒
        var ignoredKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "modA+modB|models/weapons/rifle_b.mdl", // 旧版 v1 键
            "modX+modY|sound/keep_me.wav",          // 未在当前报告出现的旧键，绝不可被静默丢弃
        };

        var groupsBeforeMigrate = ConflictGrouping.GroupConflicts(coordinator.ActiveReport!.Report, null, ignoredKeys);
        var singleBefore = Assert.Single(groupsBeforeMigrate);
        Assert.True(singleBefore.IsIgnored); // 兼容旧 v1 键

        var migrated = ConflictGrouping.MigrateMatchedLegacyIgnoreKeys(groupsBeforeMigrate, ignoredKeys);
        Assert.True(migrated);
        Assert.Contains("modX+modY|sound/keep_me.wav", ignoredKeys); // 未命中旧键完整保留
        Assert.Contains(singleBefore.ConflictKey, ignoredKeys);

        // 同一提供者组合新增冲突路径（无论字典序在后 rifle_z 还是在前 rifle_a）-> 均不再静默吞掉
        var reportWithAddedLater = MakeConflictReport(
            2,
            2,
            conflict,
            MakeConflict("models/weapons/rifle_z.mdl", "models", "modA", "modB"));
        var groupWithLater = Assert.Single(ConflictGrouping.GroupConflicts(reportWithAddedLater, null, ignoredKeys));
        Assert.False(groupWithLater.IsIgnored);

        var reportWithAddedEarlier = MakeConflictReport(
            2,
            2,
            MakeConflict("models/weapons/rifle_a.mdl", "models", "modA", "modB"),
            conflict);
        var groupWithEarlier = Assert.Single(ConflictGrouping.GroupConflicts(reportWithAddedEarlier, null, ignoredKeys));
        Assert.False(groupWithEarlier.IsIgnored);

        // 取消忽略后当前 ActiveReport 来源仍保持 DraftPreview
        Assert.True(ConflictGrouping.RemoveIgnore(ignoredKeys, new[] { "modA", "modB" }, "models", singleBefore.EntryPaths));
        Assert.Equal(ConflictReportSource.DraftPreview, coordinator.ActiveReport.Source);
        Assert.True(coordinator.ActiveReport.PatchModEnabledInReport);
        Assert.Contains("modX+modY|sound/keep_me.wav", ignoredKeys);
    }

    // ==================== A3: WORKSPACE AUTO-SAVE CONSISTENCY & HONEST STATUS ====================

    [Fact]
    public void A3_Rapid_100_toggles_are_eventually_consistent_and_recover_after_restart()
    {
        var wsPath = Path.Combine(_root, "ws_100.json");
        var install = CreateInstallation("FastToggleGame");
        var store = new WorkspaceStateStore(wsPath);
        var coordinator = new WorkspaceAutoSaveCoordinator(store);

        coordinator.LoadForInstallation(install.InstallRoot, allowAutoAttributeLegacy: true);
        var expected = new Dictionary<string, bool>(StringComparer.Ordinal);

        for (var i = 0; i < 100; i++)
        {
            var key = $"workshop:{1000 + (i % 15)}";
            expected[key] = i % 2 == 0;
            var res = coordinator.SaveForInstallation(
                install.InstallRoot,
                new WorkspaceStateSnapshot
                {
                    DraftOverrides = new Dictionary<string, bool>(expected, StringComparer.Ordinal),
                    IgnoredConflictKeys = new List<string> { "v2|a+b|sound|1122334455667788" },
                },
                explicitUserAction: true);

            Assert.True(res.Succeeded);
            Assert.Equal(WorkspacePersistenceStatus.Saved, coordinator.Status);
            Assert.False(coordinator.HasUnsavedChanges);
        }

        // 重启后用全新协调器恢复
        var restarted = new WorkspaceAutoSaveCoordinator(new WorkspaceStateStore(wsPath));
        var loaded = restarted.LoadForInstallation(install.InstallRoot, allowAutoAttributeLegacy: true);
        Assert.Equal(BackupLoadStatus.Primary, loaded.BackupStatus);
        Assert.Equal(expected.Count, loaded.Snapshot!.DraftOverrides.Count);
        foreach (var (k, v) in expected)
        {
            Assert.Equal(v, loaded.Snapshot.DraftOverrides[k]);
        }

        Assert.Contains("v2|a+b|sound|1122334455667788", loaded.Snapshot.IgnoredConflictKeys);
    }

    [Fact]
    public void A3_MultiInstance_conflict_preserves_local_draft_prompts_reload_and_never_silently_overwrites()
    {
        var wsPath = Path.Combine(_root, "ws_conflict.json");
        var install = CreateInstallation("SharedGame");
        var store = new WorkspaceStateStore(wsPath);

        var instanceA = new WorkspaceAutoSaveCoordinator(store);
        var instanceB = new WorkspaceAutoSaveCoordinator(store);

        instanceA.LoadForInstallation(install.InstallRoot, allowAutoAttributeLegacy: false);
        instanceB.LoadForInstallation(install.InstallRoot, allowAutoAttributeLegacy: false);

        // 实例 A 修改 modA 并落盘（Revision 1）
        var saveA = instanceA.SaveForInstallation(
            install.InstallRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:modA"] = false },
            },
            explicitUserAction: true);
        Assert.True(saveA.Succeeded);

        // 实例 B 基于旧基线修改 modB 并尝试保存 -> 必须报并发冲突，不覆盖 A 的落盘，且文案绝不虚报「已自动保存」
        var localDraftB = new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:modB"] = true },
        };
        var saveB = instanceB.SaveForInstallation(install.InstallRoot, localDraftB, explicitUserAction: true);
        Assert.Equal(WorkspaceSaveStatus.ConcurrencyConflict, saveB.Status);
        Assert.True(instanceB.HasConcurrencyConflict);
        Assert.Equal(WorkspacePersistenceStatus.ConcurrencyConflict, instanceB.Status);
        Assert.NotNull(instanceB.LatestConflictDiskSnapshot);
        Assert.False(instanceB.LatestConflictDiskSnapshot!.DraftOverrides["local:modA"]);

        var (toastMsg, toastSev) = instanceB.FormatActionOutcome("已调整 modB");
        Assert.Equal("warning", toastSev);
        Assert.DoesNotContain("草稿已自动保存", toastMsg);
        Assert.Contains("重新加载", toastMsg);

        // 切目录或退出前 Flush 在 ConcurrencyConflict 下绝不强行覆盖磁盘
        var flushRes = instanceB.FlushPendingBeforeTransition(() => localDraftB);
        Assert.Null(flushRes);

        var onDisk = store.LoadForInstallation(install.InstallRoot);
        Assert.False(onDisk.Snapshot!.DraftOverrides["local:modA"]);
        Assert.False(onDisk.Snapshot.DraftOverrides.ContainsKey("local:modB"));
    }

    [Fact]
    public void A3_WriteFailure_keeps_dirty_state_honest_toast_retries_on_flush_and_blocks_cross_install_save()
    {
        var installA = CreateInstallation("InstallA");
        var installB = CreateInstallation("InstallB");
        var fakeStore = new FakeWorkspaceStateStore();
        var coordinator = new WorkspaceAutoSaveCoordinator(fakeStore);

        coordinator.LoadForInstallation(installA.InstallRoot, allowAutoAttributeLegacy: false);

        // 1) 写入失败：保留脏状态，诚实提示「仅本次运行有效」，绝不提示「已自动保存」
        fakeStore.NextSaveStatus = WorkspaceSaveStatus.LockUnavailable;
        fakeStore.NextError = "lock held by other process";
        var failed = coordinator.SaveForInstallation(
            installA.InstallRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:m1"] = false },
            },
            explicitUserAction: true);
        Assert.Equal(WorkspaceSaveStatus.LockUnavailable, failed.Status);
        Assert.Equal(WorkspacePersistenceStatus.Failed, coordinator.Status);
        Assert.True(coordinator.HasUnsavedChanges);
        Assert.False(coordinator.IsPersistedConfirmed);

        var (failToast, failSev) = coordinator.FormatActionOutcome("已停用 m1");
        Assert.Equal("error", failSev);
        Assert.Contains("仅本次运行有效", failToast);
        Assert.DoesNotContain("草稿已自动保存", failToast);

        // 2) 尝试跨目录保存 B -> 拦截且不触发 store 写入
        var callsBefore = fakeStore.SaveCallCount;
        var crossSave = coordinator.SaveForInstallation(
            installB.InstallRoot,
            new WorkspaceStateSnapshot(),
            explicitUserAction: true);
        Assert.Equal(WorkspaceSaveStatus.Failed, crossSave.Status);
        Assert.Equal(callsBefore, fakeStore.SaveCallCount);

        // 3) 恢复后切目录/退出前 Flush 重试并落盘成功
        fakeStore.NextSaveStatus = WorkspaceSaveStatus.Saved;
        fakeStore.NextError = null;
        var flushed = coordinator.FlushPendingBeforeTransition(() => new WorkspaceStateSnapshot
        {
            DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:m1"] = false },
        });
        Assert.NotNull(flushed);
        Assert.True(flushed!.Succeeded);
        Assert.Equal(WorkspacePersistenceStatus.Saved, coordinator.Status);
        Assert.False(coordinator.HasUnsavedChanges);

        // 4) 保存期间重入触发新草稿变更 -> 旧回调绝不能把更新的脏序号误标为 Saved（仍诚实显示「待保存」）
        fakeStore.OnBeforeSaveReturn = () => coordinator.MarkDirtyPending();
        var overlapped = coordinator.SaveForInstallation(
            installA.InstallRoot,
            new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal) { ["local:m1"] = true },
            },
            explicitUserAction: true);
        fakeStore.OnBeforeSaveReturn = null;
        Assert.True(overlapped.Succeeded);
        Assert.Equal(WorkspacePersistenceStatus.PendingSave, coordinator.Status);
        Assert.True(coordinator.HasUnsavedChanges);
        var (pendingToast, _) = coordinator.FormatActionOutcome("已启用 m1");
        Assert.Contains("待保存", pendingToast);
        Assert.DoesNotContain("已自动保存", pendingToast);

        // 5) 保存期间切换安装目录 -> 旧安装回调绝不能覆盖新安装的基线或状态
        fakeStore.OnBeforeSaveReturn = () => coordinator.LoadForInstallation(installB.InstallRoot, allowAutoAttributeLegacy: false);
        coordinator.SaveForInstallation(
            installA.InstallRoot,
            new WorkspaceStateSnapshot(),
            explicitUserAction: true);
        fakeStore.OnBeforeSaveReturn = null;
        Assert.Equal(GameInstallation.NormalizeInstallRoot(installB.InstallRoot), coordinator.CurrentInstallRoot);
        Assert.Equal(WorkspacePersistenceStatus.Clean, coordinator.Status);
    }

    // ==================== MIGRATED CODEX SMOKE ASSERTIONS ====================

    [Fact]
    public void SmokeMigration_single_toggle_batch_actions_counters_and_mixed_selection_match_contract()
    {
        // 与 Codex 复测包 smoke/Program.cs 完全同源的正式单测：
        // 3 个模组：one(磁盘停用)、two(磁盘启用)、three(磁盘启用)
        var allMods = new List<StubModRow>
        {
            new("one", diskEnabled: false),
            new("two", diskEnabled: true),
            new("three", diskEnabled: true),
        };
        var filtered = new ObservableCollection<StubModRow>();
        var statusFilter = "Enabled";

        void Refilter()
        {
            var criteria = new ModFilterCriteria { StatusFilter = statusFilter };
            var matches = allMods
                .Where(m => ModLibraryDraftEngine.MatchesFilter(m.ToProjection(), criteria))
                .ToList();
            filtered.SyncWith(matches);
        }

        PendingDraftSummary Recalc()
        {
            var summary = ModLibraryDraftEngine.ComputePending(allMods.Select(m => (m.DiskEnabled, m.DraftEnabled)));
            if (ModLibraryDraftEngine.ShouldRefilterOnDraftChange(statusFilter))
            {
                Refilter();
            }

            return summary;
        }

        // Initial: StatusFilter = Enabled -> 2 items (two, three)
        Refilter();
        Assert.Equal(2, filtered.Count);

        // Single toggle: mods[1] (two) -> false => FilteredMods=1, PendingChangeCount=1
        allMods[1].DraftEnabled = false;
        var afterSingle = Recalc();
        Assert.Single(filtered);
        Assert.Equal(1, afterSingle.PendingChangeCount);

        // Batch disable filtered (only 'three' needs disabling) => FilteredMods=0, PendingChangeCount=2, toast contains "1 项"
        var batchDisable = ModLibraryDraftEngine.ApplyBatchDraft(
            filtered.ToList(),
            targetEnabled: false,
            m => m.DraftEnabled,
            (m, v) => m.DraftEnabled = v,
            m => m.StableKey);
        var afterBatchDisable = Recalc();
        var (disableToast, _) = ModLibraryDraftEngine.FormatBatchDraftToast(batchDisable.ChangedCount, false, null, "info");
        Assert.Empty(filtered);
        Assert.Equal(2, afterBatchDisable.PendingChangeCount);
        Assert.Equal(1, batchDisable.ChangedCount);
        Assert.Contains("1 项", disableToast);

        // Switch to Disabled -> all 3 visible
        statusFilter = "Disabled";
        Refilter();
        Assert.Equal(3, filtered.Count);

        // Batch enable filtered -> FilteredMods=0, PendingChangeCount=1 (only 'one' differs from disk), EnabledCount=3
        var batchEnable = ModLibraryDraftEngine.ApplyBatchDraft(
            filtered.ToList(),
            targetEnabled: true,
            m => m.DraftEnabled,
            (m, v) => m.DraftEnabled = v,
            m => m.StableKey);
        var afterBatchEnable = Recalc();
        Assert.Empty(filtered);
        Assert.Equal(1, afterBatchEnable.PendingChangeCount);
        Assert.Equal(3, afterBatchEnable.EnabledCount);
        Assert.Equal(3, batchEnable.ChangedCount);

        // Switch to All -> Disable all -> Enable 'one' -> Enable all (mixed selection: only 2 actually changed!)
        statusFilter = "All";
        Refilter();
        ModLibraryDraftEngine.ApplyBatchDraft(filtered.ToList(), false, m => m.DraftEnabled, (m, v) => m.DraftEnabled = v, m => m.StableKey);
        Recalc();
        allMods[0].DraftEnabled = true;
        Recalc();
        var mixedEnable = ModLibraryDraftEngine.ApplyBatchDraft(filtered.ToList(), true, m => m.DraftEnabled, (m, v) => m.DraftEnabled = v, m => m.StableKey);
        Recalc();
        var (mixedToast, _) = ModLibraryDraftEngine.FormatBatchDraftToast(mixedEnable.ChangedCount, true, null, "info");
        Assert.Equal(2, mixedEnable.ChangedCount);
        Assert.Contains("2 项", mixedToast);
    }

    // ==================== TEST DOUBLES ====================

    private sealed class StubModRow
    {
        public StubModRow(string key, bool diskEnabled)
        {
            StableKey = key;
            DiskEnabled = diskEnabled;
            DraftEnabled = diskEnabled;
        }

        public string StableKey { get; }
        public bool DiskEnabled { get; }
        public bool DraftEnabled { get; set; }

        public ModFilterProjection ToProjection() => new(
            StableKey,
            StableKey,
            string.Empty,
            null,
            StableKey + ".vpk",
            ModSource.Local,
            DraftEnabled,
            HasProblem: false,
            ScopeCode: string.Empty,
            HasConflicts: false,
            HasRemoteUpdate: false);
    }

    private sealed class ControlledConflictAnalyzer : IConflictAnalyzer
    {
        private readonly Queue<(TaskCompletionSource<ConflictReport> Tcs, bool HonorCancellation)> _queue = new();
        private readonly List<CapturedAnalyzeCall> _calls = new();
        private readonly object _gate = new();
        private readonly List<(int TargetCount, TaskCompletionSource<bool> Waiter)> _waiters = new();

        public IReadOnlyList<CapturedAnalyzeCall> CapturedCalls
        {
            get
            {
                lock (_gate)
                {
                    return _calls.ToList();
                }
            }
        }

        public TaskCompletionSource<ConflictReport> EnqueueControlledCall(bool honorCancellation)
        {
            var tcs = new TaskCompletionSource<ConflictReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _queue.Enqueue((tcs, honorCancellation));
            }

            return tcs;
        }

        public Task WaitForCallCountAsync(int expectedCount)
        {
            lock (_gate)
            {
                if (_calls.Count >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((expectedCount, waiter));
                return waiter.Task;
            }
        }

        public ConflictReport Analyze(
            GameInstallation installation,
            IReadOnlyDictionary<string, bool>? enabledOverrides = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            CancellationToken cancellationToken = default) =>
            AnalyzeAsync(installation, enabledOverrides, titleByKey, cancellationToken).GetAwaiter().GetResult();

        public Task<ConflictReport> AnalyzeAsync(
            GameInstallation installation,
            IReadOnlyDictionary<string, bool>? enabledOverrides = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            CancellationToken cancellationToken = default)
        {
            (TaskCompletionSource<ConflictReport> Tcs, bool HonorCancellation) item;
            lock (_gate)
            {
                _calls.Add(new CapturedAnalyzeCall(installation, enabledOverrides, titleByKey));
                item = _queue.Dequeue();

                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_calls.Count >= _waiters[i].TargetCount)
                    {
                        _waiters[i].Waiter.TrySetResult(true);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (item.HonorCancellation)
            {
                cancellationToken.Register(() => item.Tcs.TrySetCanceled(cancellationToken));
            }

            return item.Tcs.Task;
        }
    }

    private sealed record CapturedAnalyzeCall(
        GameInstallation Installation,
        IReadOnlyDictionary<string, bool>? EnabledOverrides,
        IReadOnlyDictionary<string, string>? TitleByKey);

    private sealed class FakeWorkspaceStateStore : IWorkspaceStateStore
    {
        private long _rev;
        public string FilePath => "fake://workspace_state.json";
        public WorkspaceSaveStatus NextSaveStatus { get; set; } = WorkspaceSaveStatus.Saved;
        public string? NextError { get; set; }
        public int SaveCallCount { get; private set; }
        public Action? OnBeforeSaveReturn { get; set; }

        public WorkspaceLoadResult LoadForInstallation(string installRoot, bool allowAutoAttributeLegacy = false) => new()
        {
            BackupStatus = BackupLoadStatus.Missing,
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installRoot),
            Snapshot = new WorkspaceStateSnapshot { InstallRoot = GameInstallation.NormalizeInstallRoot(installRoot) },
            Baseline = WorkspaceBaseline.Empty,
        };

        public WorkspaceSaveResult TrySaveForInstallation(
            string installRoot,
            WorkspaceStateSnapshot desired,
            WorkspaceBaseline expectedBaseline,
            WorkspaceSaveMode mode = WorkspaceSaveMode.RejectOnConflict,
            bool allowOverwriteCorrupted = false,
            TimeSpan? lockTimeout = null)
        {
            SaveCallCount++;
            OnBeforeSaveReturn?.Invoke();

            if (NextSaveStatus == WorkspaceSaveStatus.Saved)
            {
                var nextRev = ++_rev;
                var digest = WorkspaceStateStore.ComputeContentDigest(desired);
                var saved = desired with { Revision = nextRev, ContentDigest = digest };
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.Saved,
                    SavedSnapshot = saved,
                    NewBaseline = new WorkspaceBaseline
                    {
                        Revision = nextRev,
                        ContentDigest = digest,
                        ExistsOnDisk = true,
                        BaseSnapshot = saved,
                    },
                };
            }

            return new WorkspaceSaveResult
            {
                Status = NextSaveStatus,
                ErrorMessage = NextError ?? "simulated failure",
            };
        }

        public WorkspaceSaveResult MigrateLegacyToInstallation(string installRoot, bool overwriteExisting = false,
            TimeSpan? lockTimeout = null, WorkspaceMigrationReview? confirmedReview = null) =>
            new() { Status = WorkspaceSaveStatus.Saved };

        public WorkspaceSaveResult DismissLegacyState(TimeSpan? lockTimeout = null) =>
            new() { Status = WorkspaceSaveStatus.Saved };
    }
}
