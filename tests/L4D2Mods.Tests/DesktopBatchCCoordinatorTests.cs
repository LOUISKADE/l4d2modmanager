using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Watching;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DesktopBatchCCoordinatorTests
{
    private static GameInstallation MakeInstall(string root) => new()
    {
        SteamLibraryRoot = Path.GetDirectoryName(root) ?? root,
        InstallRoot = root,
        GameDataRoot = Path.Combine(root, "left4dead2"),
        InstallDirectoryName = Path.GetFileName(root),
        ManifestValid = true,
        IsUsable = true,
    };

    private static ConflictReport MakeMultiCategoryConflictReport()
    {
        var providers = new List<ConflictProvider>
        {
            new()
            {
                StableKey = "local:mod_a",
                DisplayName = "Mod A",
                Crc32 = 0x11111111,
                Length = 1024,
            },
            new()
            {
                StableKey = "local:mod_b",
                DisplayName = "Mod B",
                Crc32 = 0x22222222,
                Length = 2048,
            },
        };

        return new ConflictReport
        {
            TotalMods = 2,
            EnabledMods = 2,
            AnalyzedMods = 2,
            TotalEntries = 4,
            Elapsed = TimeSpan.FromMilliseconds(5),
            Conflicts = new List<ResourceConflict>
            {
                new()
                {
                    EntryPath = "models/weapons/melee/v_katana.mdl",
                    TopLevel = "models",
                    SameContent = false,
                    IsMetadata = false,
                    Providers = providers,
                },
                new()
                {
                    EntryPath = "sound/weapons/ak47/gunfire/ak47_fire.wav",
                    TopLevel = "sound",
                    SameContent = false,
                    IsMetadata = false,
                    Providers = providers,
                },
                new()
                {
                    EntryPath = "materials/models/survivors/nick/nick_body.vmt",
                    TopLevel = "materials",
                    SameContent = false,
                    IsMetadata = false,
                    Providers = providers,
                },
                new()
                {
                    EntryPath = "scripts/vscripts/director_base.nut",
                    TopLevel = "scripts",
                    SameContent = false,
                    IsMetadata = false,
                    Providers = providers,
                },
            },
        };
    }

    [Fact]
    public void C1_ScanPerformanceTelemetry_SanitizedSummary_NeverLeaksSensitiveFields()
    {
        var telemetry = new ScanPerformanceTelemetry
        {
            ProbeMs = 12.3,
            DiscoverMs = 4.5,
            IndexMs = 28.9,
            EffectAnalysisMs = 6.1,
            LobbyClassifyMs = 3.2,
            ConflictAnalyzeMs = 9.4,
            ConflictGroupMs = 1.8,
            UiCommitMs = 5.6,
            TotalMs = 71.8,
            DiscoveryEnumerations = 1,
            LocalSourceComplete = true,
            WorkshopSourceComplete = true,
            TotalMods = 120,
            AnalyzedMods = 118,
            SkippedMods = 2,
            IndexReused = 115,
            IndexRebuilt = 5,
            DigestVerified = 115,
            DigestMismatched = 1,
            PhysicalVpkOpens = 120,
            CacheReadHits = 240,
            CacheDetailHits = 354,
            CacheFailureShortCircuits = 4,
            CacheUnstableSkipped = 0,
            CacheEvictions = 0,
            PeakCachedEntries = 18_420,
            ConflictGroupCount = 7,
            Parallelism = 1,
            IsReadOnlyMode = false,
            Cancelled = false,
        };

        var summary = telemetry.FormatSanitizedSummary();

        Assert.StartsWith("[perf] ", summary, StringComparison.Ordinal);
        Assert.Contains("probe=12.3", summary, StringComparison.Ordinal);
        Assert.Contains("discover=4.5", summary, StringComparison.Ordinal);
        Assert.Contains("index=28.9", summary, StringComparison.Ordinal);
        Assert.Contains("effects=6.1", summary, StringComparison.Ordinal);
        Assert.Contains("lobby=3.2", summary, StringComparison.Ordinal);
        Assert.Contains("conflict=9.4", summary, StringComparison.Ordinal);
        Assert.Contains("group=1.8", summary, StringComparison.Ordinal);
        Assert.Contains("ui=5.6", summary, StringComparison.Ordinal);
        Assert.Contains("enum=1", summary, StringComparison.Ordinal);
        Assert.Contains("opens=120", summary, StringComparison.Ordinal);
        Assert.Contains("peakEntries=18420", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Steam", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".vpk", summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task C3_ConflictRebuildCoordinator_PreservesCategoryIsolationAndDiskDraftPatchSeparation()
    {
        var ct = TestContext.Current.CancellationToken;
        var report = MakeMultiCategoryConflictReport();
        var rules = new List<OverrideRuleRecord>
        {
            new()
            {
                ConflictPath = "models/weapons/melee/v_katana.mdl",
                WinnerStableKey = "local:mod_a",
                WinnerDisplayName = "Mod A",
                WinnerVpkPath = @"C:\fake\mod_a.vpk",
                LoserDisplayNames = new[] { "Mod B" },
                BundledFiles = new[] { "models/weapons/melee/v_katana.mdl" },
                CreatedUtc = DateTimeOffset.UtcNow,
            },
        };
        var displayNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["local:mod_a"] = "Mod A (Renamed)",
            ["local:mod_b"] = "Mod B",
        };
        var ignored = new HashSet<string>(StringComparer.Ordinal);

        using var coordinator = new ConflictRebuildCoordinator();

        // 1) 磁盘报告：覆盖补丁在磁盘启用 -> models 组应识别为已补丁兼容；其余 3 类别（sound / materials / scripts）严格隔离
        var diskState = new ActiveConflictReportState
        {
            Source = ConflictReportSource.Disk,
            Report = report,
            PathsByMod = report.BuildResourcePathsByMod(),
            PatchModEnabledInReport = true,
            CapturedVersion = new DraftSnapshotVersion(GameInstallation.NormalizeInstallRoot(@"C:\fake\l4d2"), 1, 0),
        };

        var diskResult = await coordinator.RebuildAsync(new ConflictRebuildRequest
        {
            ActiveReport = diskState,
            LoadOverrideRules = () => rules,
            IgnoredConflictKeys = ignored,
            DisplayNameByKey = displayNames,
        }, ct);

        Assert.Equal(ConflictRebuildOutcome.Applied, diskResult.Outcome);
        Assert.Equal(4, diskResult.Groups.Count);
        Assert.Equal(3, diskResult.ActionableConflictCount);
        Assert.Equal(2, diskResult.ConflictModCount);

        var diskModels = Assert.Single(diskResult.Groups, g => g.TopLevel == "models");
        Assert.True(diskModels.IsOverridden);
        Assert.Equal("Mod A (Renamed)", diskModels.OverrideWinnerDisplayName);
        Assert.False(string.IsNullOrWhiteSpace(diskModels.PlainSummary));
        Assert.Contains(diskResult.Groups, g => g.TopLevel == "sound" && !g.IsOverridden);
        Assert.Contains(diskResult.Groups, g => g.TopLevel == "materials" && !g.IsOverridden);
        Assert.Contains(diskResult.Groups, g => g.TopLevel == "scripts" && g.IsBlockedLogic && !g.IsOverridden);

        // 2) 草稿预检报告：草稿中补丁停用 -> models 组恢复为待处理冲突，绝不误沿用磁盘启用状态
        var draftState = diskState with
        {
            Source = ConflictReportSource.DraftPreview,
            PatchModEnabledInReport = false,
            CapturedVersion = new DraftSnapshotVersion(GameInstallation.NormalizeInstallRoot(@"C:\fake\l4d2"), 1, 2),
        };

        var draftResult = await coordinator.RebuildAsync(new ConflictRebuildRequest
        {
            ActiveReport = draftState,
            LoadOverrideRules = () => rules,
            IgnoredConflictKeys = ignored,
            DisplayNameByKey = displayNames,
        }, ct);

        Assert.Equal(ConflictRebuildOutcome.Applied, draftResult.Outcome);
        Assert.Equal(4, draftResult.ActionableConflictCount);
        var draftModels = Assert.Single(draftResult.Groups, g => g.TopLevel == "models");
        Assert.False(draftModels.IsOverridden);
    }

    [Fact]
    public async Task C3_ConflictRebuildCoordinator_OutOfOrderAndCancelledRebuilds_OlderResultNeverWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var report = MakeMultiCategoryConflictReport();
        var state = new ActiveConflictReportState
        {
            Source = ConflictReportSource.Disk,
            Report = report,
            PathsByMod = report.BuildResourcePathsByMod(),
            PatchModEnabledInReport = false,
            CapturedVersion = new DraftSnapshotVersion(GameInstallation.NormalizeInstallRoot(@"C:\fake\l4d2"), 1, 0),
        };

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<IReadOnlyList<ConflictGroupData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSawCancellation = false;
        var callCount = 0;

        using var coordinator = new ConflictRebuildCoordinator(async (rep, overrides, ignored, names, token) =>
        {
            var myCall = Interlocked.Increment(ref callCount);
            if (myCall == 1)
            {
                using var reg = token.Register(() => firstSawCancellation = true);
                firstStarted.TrySetResult();
                // 故意模拟忽略 token 较晚返回的旧任务，验证代数检查仍拒绝过期结果
                return await firstGate.Task.ConfigureAwait(false);
            }

            return await ConflictGrouping.GroupConflictsAsync(rep, overrides, ignored, names, token).ConfigureAwait(false);
        });

        var req = new ConflictRebuildRequest
        {
            ActiveReport = state,
            LoadOverrideRules = () => Array.Empty<OverrideRuleRecord>(),
            IgnoredConflictKeys = new HashSet<string>(StringComparer.Ordinal),
            DisplayNameByKey = new Dictionary<string, string>(StringComparer.Ordinal),
        };

        var firstTask = coordinator.RebuildAsync(req, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 在第一次后台分组仍在途时触发第二次重建：第二次应取消第一次并成功落地
        var secondResult = await coordinator.RebuildAsync(req, ct);
        Assert.Equal(ConflictRebuildOutcome.Applied, secondResult.Outcome);
        Assert.Equal(2, secondResult.Generation);
        Assert.True(firstSawCancellation);

        // 让较早发出的旧任务迟到返回：必须被识别为 Superseded / Cancelled，绝不允许 Applied
        firstGate.TrySetResult(Array.Empty<ConflictGroupData>());
        var firstResult = await firstTask;
        Assert.NotEqual(ConflictRebuildOutcome.Applied, firstResult.Outcome);
        Assert.Equal(1, firstResult.Generation);

        // 再验证显式 CancelActive 会中止在途重建并推进代数
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelCoordinator = new ConflictRebuildCoordinator(async (_, _, _, _, token) =>
        {
            thirdStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            return Array.Empty<ConflictGroupData>();
        });

        var thirdTask = cancelCoordinator.RebuildAsync(req, ct);
        await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        cancelCoordinator.CancelActive();
        var thirdResult = await thirdTask;
        Assert.NotEqual(ConflictRebuildOutcome.Applied, thirdResult.Outcome);
    }

    [Fact]
    public async Task C3_SearchDebounceCoordinator_RapidTypingCoalescesToSingleApply()
    {
        var ct = TestContext.Current.CancellationToken;
        var currentQuery = string.Empty;
        string? lastAppliedQuery = null;
        var appliedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var debouncer = new SearchDebounceCoordinator(
            onApply: () =>
            {
                lastAppliedQuery = currentQuery;
                appliedTcs.TrySetResult(currentQuery);
            },
            delay: TimeSpan.FromMilliseconds(50));

        var steps = new[] { "a", "ak", "ak-", "ak-4", "ak-47", "ak47", "ak47_v2" };
        foreach (var q in steps)
        {
            currentQuery = q;
            debouncer.Schedule();
        }

        Assert.Equal(steps.Length, debouncer.ScheduledCount);
        var applied = await appliedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("ak47_v2", applied);
        Assert.Equal("ak47_v2", lastAppliedQuery);
        Assert.Equal(1, debouncer.AppliedCount);
        Assert.False(debouncer.HasPendingApply);
    }

    [Fact]
    public void C3_SearchDebounceCoordinator_FlushNowBeforeBatchAction_UsesLatestQuerySynchronously()
    {
        var allItems = new List<(string Name, bool DraftEnabled)>
        {
            ("Alpha Medic Kit", false),
            ("Beta AK-47 Skin", false),
            ("Gamma Medic Sound", false),
        };
        var visible = new List<int> { 0, 1, 2 };
        var query = string.Empty;

        void ApplyFilter()
        {
            visible.Clear();
            for (var i = 0; i < allItems.Count; i++)
            {
                if (string.IsNullOrEmpty(query) || allItems[i].Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    visible.Add(i);
                }
            }
        }

        using var debouncer = new SearchDebounceCoordinator(ApplyFilter, TimeSpan.FromSeconds(10));

        // 模拟用户刚键入 "Medic" 后立刻点击「筛选全开」（尚未等到防抖定时器触发）
        query = "Medic";
        debouncer.Schedule();
        Assert.True(debouncer.HasPendingApply);
        Assert.Equal(3, visible.Count); // 定时器尚未触发，此时仍是旧列表

        // 批量操作前强制同步 FlushNow
        Assert.True(debouncer.FlushNow());
        Assert.False(debouncer.HasPendingApply);
        Assert.Equal(1, debouncer.AppliedCount);
        Assert.Equal(new[] { 0, 2 }, visible);

        foreach (var idx in visible)
        {
            allItems[idx] = (allItems[idx].Name, true);
        }

        // 只有命中最新查询 "Medic" 的两项被启用，"Beta AK-47 Skin" 绝不被误启用
        Assert.True(allItems[0].DraftEnabled);
        Assert.False(allItems[1].DraftEnabled);
        Assert.True(allItems[2].DraftEnabled);

        // 重复 FlushNow 是幂等无操作
        Assert.False(debouncer.FlushNow());
        Assert.Equal(1, debouncer.AppliedCount);
    }

    [Fact]
    public void C3_SearchDebounceCoordinator_CancelPendingForClearFilters_PreventsExtraRefresh()
    {
        var applyCount = 0;
        using var debouncer = new SearchDebounceCoordinator(() => applyCount++, TimeSpan.FromSeconds(10));

        debouncer.Schedule();
        Assert.True(debouncer.HasPendingApply);

        // ClearFilters 取消挂起防抖后仅主动执行 1 次合并刷新
        debouncer.CancelPending();
        Assert.False(debouncer.HasPendingApply);
        Assert.Equal(0, applyCount);
    }

    [Fact]
    public void C3_ModFilterCriteria_OnlyHasUpdateAndTitleSearch_MatchImmediatelyAfterMetadataRefresh()
    {
        var beforeMetadata = new ModFilterProjection(
            StableKey: "workshop:300001",
            DisplayName: "300001",
            EffectSubtitle: "战役地图",
            WorkshopId: "300001",
            AddonListKey: @"workshop\300001.vpk",
            Source: ModSource.Workshop,
            DraftEnabled: true,
            HasProblem: false,
            ScopeCode: "all",
            HasConflicts: false,
            HasRemoteUpdate: false);

        var onlyUpdateCriteria = new ModFilterCriteria { OnlyHasUpdate = true };
        var titleSearchCriteria = new ModFilterCriteria { SearchText = "Dark Carnival Remix", OnlyHasUpdate = true };

        Assert.False(ModLibraryDraftEngine.MatchesFilter(beforeMetadata, onlyUpdateCriteria));
        Assert.False(ModLibraryDraftEngine.MatchesFilter(beforeMetadata, titleSearchCriteria));

        // 异步工坊元数据返回后更新标题与远端更新标志，筛选结果应立即命中
        var afterMetadata = beforeMetadata with
        {
            DisplayName = "Dark Carnival Remix v2",
            HasRemoteUpdate = true,
        };

        Assert.True(ModLibraryDraftEngine.MatchesFilter(afterMetadata, onlyUpdateCriteria));
        Assert.True(ModLibraryDraftEngine.MatchesFilter(afterMetadata, titleSearchCriteria));
    }

    [Fact]
    public void C4_AddonWatchNotificationCoordinator_IgnoresSelfManagedPatchOtherInstallsAndEmptyBatches()
    {
        var installA = MakeInstall(@"C:\Games\L4D2_A");
        var installB = MakeInstall(@"C:\Games\L4D2_B");
        var coordinator = new AddonWatchNotificationCoordinator();
        coordinator.SetCurrentInstallation(installA.InstallRoot);

        // 1) 来自其他安装目录的迟到批次必须被忽略
        var wrongInstall = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installB.InstallRoot),
            Sequence = 1,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            ChangedPaths = new[] { "other.vpk" },
        });
        Assert.False(wrongInstall.Accepted);
        Assert.Equal("install-mismatch", wrongInstall.IgnoredReason);
        Assert.False(coordinator.HasPendingNotification);

        // 2) 仅包含管理器自写覆盖补丁/VMT 修复补丁的批次必须被忽略（防止自触发无限重扫）
        var selfPatch = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installA.InstallRoot),
            Sequence = 2,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = true,
            ChangedPaths = new[] { ConflictOverrideService.PatchFileName },
        });
        Assert.False(selfPatch.Accepted);
        Assert.Equal("self-managed-patch", selfPatch.IgnoredReason);
        Assert.False(coordinator.HasPendingNotification);

        // 3) 空无变化批次被忽略
        var empty = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installA.InstallRoot),
            Sequence = 3,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
        });
        Assert.False(empty.Accepted);
        Assert.Equal("empty-batch", empty.IgnoredReason);
        Assert.False(coordinator.HasPendingNotification);
    }

    [Fact]
    public void C4_AddonWatchNotificationCoordinator_ExternalChangesMergeSanitizeAndClearOnRefreshOrSwitch()
    {
        var installA = MakeInstall(@"C:\Users\SecretPlayer\Games\L4D2_A");
        var installB = MakeInstall(@"C:\Users\SecretPlayer\Games\L4D2_B");
        var normA = GameInstallation.NormalizeInstallRoot(installA.InstallRoot);

        var coordinator = new AddonWatchNotificationCoordinator();
        coordinator.SetCurrentInstallation(installA.InstallRoot);

        var vpkUpdate = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 10,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            StableGroupKeys = new[] { "workshop/123456" },
            ChangedPaths = new[] { "workshop/secret_mod_name.vpk" },
        });

        Assert.True(vpkUpdate.Accepted);
        Assert.True(coordinator.HasPendingNotification);
        Assert.Contains("检测到游戏目录文件变化，点击刷新", vpkUpdate.BannerText, StringComparison.Ordinal);
        Assert.Contains("当前草稿与选中项已保留", vpkUpdate.BannerText, StringComparison.Ordinal);
        Assert.NotNull(vpkUpdate.SanitizedDiagnosticLine);
        Assert.DoesNotContain("SecretPlayer", vpkUpdate.SanitizedDiagnosticLine!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret_mod_name", vpkUpdate.SanitizedDiagnosticLine!, StringComparison.OrdinalIgnoreCase);

        // 追加外部 addonlist.txt 变更批次 -> 合并展示而不丢前序 VPK 标志
        var cfgUpdate = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 11,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = true,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
        });

        Assert.True(cfgUpdate.Accepted);
        Assert.Equal(2, coordinator.PendingBatchCount);
        Assert.True(coordinator.HasVpkChanges);
        Assert.True(coordinator.HasAddonListChange);
        Assert.Contains("addons VPK 变动", cfgUpdate.BannerText, StringComparison.Ordinal);
        Assert.Contains("addonlist.txt 外部更新", cfgUpdate.BannerText, StringComparison.Ordinal);

        // 用户先关闭横幅，后续再来新批次时应重新提示
        coordinator.DismissBanner();
        Assert.False(coordinator.HasPendingNotification);

        var secondExternal = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 12,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = false,
            HasOverflowRescan = true,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
        });
        Assert.True(secondExternal.Accepted);
        Assert.True(coordinator.HasPendingNotification);

        // 刷新完成后清除横幅
        coordinator.ClearAfterRefresh();
        Assert.False(coordinator.HasPendingNotification);
        Assert.Equal(0, coordinator.PendingBatchCount);

        // 再次触发提醒后切换游戏目录：旧目录提醒必须立即清空
        coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 13,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
        });
        Assert.True(coordinator.HasPendingNotification);

        coordinator.SetCurrentInstallation(installB.InstallRoot);
        Assert.False(coordinator.HasPendingNotification);
        Assert.Equal(string.Empty, coordinator.BannerText);
    }

    [Fact]
    public void C4_AddonWatchNotificationCoordinator_TransientSourceWarning_NeverTreatsAsUninstall()
    {
        var installA = MakeInstall(@"C:\Games\L4D2_A");
        var normA = GameInstallation.NormalizeInstallRoot(installA.InstallRoot);
        var coordinator = new AddonWatchNotificationCoordinator();
        coordinator.SetCurrentInstallation(installA.InstallRoot);

        var warnUpdate = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 5,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = false,
            HasOverflowRescan = false,
            HasSourceWarning = true,
            WarningMessage = "addons\\workshop 暂时不可访问",
            OnlySelfManagedPatch = false,
        });

        Assert.True(warnUpdate.Accepted);
        Assert.True(warnUpdate.HasSourceWarning);
        Assert.True(coordinator.HasPendingNotification);
        Assert.Contains("检测到游戏目录文件变化，点击刷新", warnUpdate.BannerText, StringComparison.Ordinal);
        Assert.Contains("未视为卸载", warnUpdate.BannerText, StringComparison.Ordinal);
    }

    [Fact]
    public void C4_AddonWatchNotificationCoordinator_SuppressesSelfWrittenAddonListAndCombinedSelfPatch_DetectsExternalRevert()
    {
        var installA = MakeInstall(@"C:\Games\L4D2_A");
        var normA = GameInstallation.NormalizeInstallRoot(installA.InstallRoot);
        var coordinator = new AddonWatchNotificationCoordinator();
        coordinator.SetCurrentInstallation(installA.InstallRoot);

        // 管理器写完新配置 SHA2 并完成刷新后记录已加载基线 SHA2
        const string sha1 = "1111111111111111111111111111111111111111111111111111111111111111";
        const string sha2 = "2222222222222222222222222222222222222222222222222222222222222222";
        coordinator.ClearAfterRefresh(sha2);
        Assert.Equal(sha2, coordinator.LastLoadedAddonListSha256);

        // 1) 500ms 后延迟到达的同 SHA2 自写 addonlist.txt 批次：必须忽略，零假阳性横幅
        var delayedSelfConfig = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 20,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = true,
            AddonListSha256 = sha2,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            OnlySelfManagedVpkChanges = false,
        });
        Assert.False(delayedSelfConfig.Accepted);
        Assert.Equal("already-loaded-addonlist", delayedSelfConfig.IgnoredReason);
        Assert.False(coordinator.HasPendingNotification);

        // 2) 同时写入覆盖补丁 VPK + addonlist.txt(SHA2)：即使 OnlySelfManagedPatch=false，拆分字段识别后仍必须忽略
        var selfPatchPlusConfig = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 21,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = true,
            AddonListSha256 = sha2,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            OnlySelfManagedVpkChanges = true,
            ChangedPaths = new[] { ConflictOverrideService.PatchFileName },
        });
        Assert.False(selfPatchPlusConfig.Accepted);
        Assert.Equal("self-managed-patch-and-loaded-addonlist", selfPatchPlusConfig.IgnoredReason);
        Assert.False(coordinator.HasPendingNotification);

        // 3) 外部 VPK 变动 + 已加载同 SHA2 addonlist.txt 混在同一批次：仅提醒 VPK 变动，不误标 addonlist 外部更新
        var externalVpkPlusLoadedConfig = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 22,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = true,
            HasAddonListChange = true,
            AddonListSha256 = sha2,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            OnlySelfManagedVpkChanges = false,
            ChangedPaths = new[] { "new_campaign.vpk" },
        });
        Assert.True(externalVpkPlusLoadedConfig.Accepted);
        Assert.True(coordinator.HasVpkChanges);
        Assert.False(coordinator.HasAddonListChange);
        Assert.DoesNotContain("addonlist.txt 外部更新", externalVpkPlusLoadedConfig.BannerText, StringComparison.Ordinal);

        // 4) 刷新重置为 SHA2 后，外部工具把 addonlist.txt 改回旧内容 SHA1：摘要不同必须正常提醒
        coordinator.ClearAfterRefresh(sha2);
        var externalRevert = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 23,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = true,
            AddonListSha256 = sha1,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            OnlySelfManagedVpkChanges = false,
        });
        Assert.True(externalRevert.Accepted);
        Assert.True(coordinator.HasAddonListChange);
        Assert.Contains("addonlist.txt 外部更新", externalRevert.BannerText, StringComparison.Ordinal);

        // 5) 刷新重置为 SHA2 后，外部删除 addonlist.txt（AddonListSha256=null）：摘要不同必须正常提醒
        coordinator.ClearAfterRefresh(sha2);
        var externalDeleted = coordinator.HandleBatch(new AddonWatchBatch
        {
            NormalizedInstallRoot = normA,
            Sequence = 24,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = false,
            HasAddonListChange = true,
            AddonListSha256 = null,
            HasOverflowRescan = false,
            HasSourceWarning = false,
            OnlySelfManagedPatch = false,
            OnlySelfManagedVpkChanges = false,
        });
        Assert.True(externalDeleted.Accepted);
        Assert.True(coordinator.HasAddonListChange);
    }

    [Fact]
    public async Task C3_SearchDebounceCoordinator_ConcurrentScheduleCancelFlushDispose_NeverThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var applyCount = 0;

        for (var round = 0; round < 20; round++)
        {
            using var debouncer = new SearchDebounceCoordinator(
                () => Interlocked.Increment(ref applyCount),
                TimeSpan.FromMilliseconds(5));

            var workers = new Task[4];
            workers[0] = Task.Run(() =>
            {
                for (var i = 0; i < 80; i++)
                {
                    debouncer.Schedule();
                }
            }, ct);
            workers[1] = Task.Run(() =>
            {
                for (var i = 0; i < 80; i++)
                {
                    debouncer.CancelPending();
                }
            }, ct);
            workers[2] = Task.Run(() =>
            {
                for (var i = 0; i < 80; i++)
                {
                    debouncer.FlushNow();
                }
            }, ct);
            workers[3] = Task.Run(() =>
            {
                Thread.SpinWait(50);
                debouncer.Dispose();
                debouncer.Dispose(); // 二次 Dispose 幂等
            }, ct);

            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        Assert.True(applyCount >= 0);
    }
}
