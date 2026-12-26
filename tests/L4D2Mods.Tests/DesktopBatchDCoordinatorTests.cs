using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DesktopBatchDCoordinatorTests
{
    private sealed class FixedVolumeSpaceProbe : IDiskSpaceProbe
    {
        private readonly Dictionary<string, long> _freeBytesByRoot;

        public FixedVolumeSpaceProbe(Dictionary<string, long> freeBytesByRoot)
        {
            _freeBytesByRoot = new Dictionary<string, long>(freeBytesByRoot, StringComparer.OrdinalIgnoreCase);
        }

        public DiskSpaceQueryResult QueryAvailableSpace(string path)
        {
            var root = DiskSpaceEstimator.GetCanonicalVolumeRoot(path);
            if (_freeBytesByRoot.TryGetValue(root, out var free))
            {
                return new DiskSpaceQueryResult
                {
                    Available = true,
                    VolumeRoot = root,
                    AvailableFreeBytes = free,
                };
            }

            return new DiskSpaceQueryResult
            {
                Available = true,
                VolumeRoot = root,
                AvailableFreeBytes = 10L * 1024 * 1024 * 1024,
            };
        }
    }

    private static GameInstallation MakeInstall(string root) => new()
    {
        SteamLibraryRoot = Path.GetDirectoryName(root) ?? root,
        InstallRoot = root,
        GameDataRoot = Path.Combine(root, "left4dead2"),
        InstallDirectoryName = Path.GetFileName(root),
        ManifestValid = true,
        IsUsable = true,
    };

    private static ImportPlan MakeSampleImportPlan(GameInstallation install, long payloadBytes)
    {
        var member = new ModPackMember
        {
            Name = "coop_map.vpk",
            Role = "vpk",
            Bytes = payloadBytes,
            Sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Payload = "payload/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.vpk",
        };
        var item = new ModPackItem
        {
            Key = "local:coop_map",
            Source = "local",
            Title = "Coop Map",
            Enabled = true,
            Scope = "all",
            Members = new[] { member },
        };
        var manifest = new ModPackManifest
        {
            Name = "Friday Coop",
            CreatedUtc = DateTimeOffset.UtcNow.ToString("O"),
            Items = new[] { item },
        };

        return new ImportPlan
        {
            PackPath = @"D:\packs\friday_coop.l4d2pack",
            GameDataRoot = install.GameDataRoot,
            Manifest = manifest,
            Items = new[]
            {
                new ImportItemPlan
                {
                    Key = item.Key,
                    Title = item.Title,
                    Action = ImportAction.ImportFile,
                    Reason = "将从联机包复制",
                    Bytes = payloadBytes,
                },
            },
            Issues = Array.Empty<ManifestIssue>(),
            Diagnostics = Array.Empty<string>(),
        };
    }

    [Fact]
    public void D1_SharePackFeedbackCoordinator_EstimateImportPlanSpace_CrossVolumeTargetAndBackup()
    {
        var install = MakeInstall(@"D:\SteamLibrary\steamapps\common\Left 4 Dead 2");
        var backupWorkDir = @"E:\L4D2ModManagerData\work";
        var plan = MakeSampleImportPlan(install, payloadBytes: 100L * 1024 * 1024);

        // 1) 目标卷 D:\ 空间充足，但备份卷 E:\ 空间不足 -> 必须独立识别 E:\ 缺口并告警
        var lowBackupProbe = new FixedVolumeSpaceProbe(new Dictionary<string, long>
        {
            [@"D:\"] = 2L * 1024 * 1024 * 1024,
            [@"E:\"] = 1L * 1024 * 1024, // 小于默认 16 MiB 安全余量 + 备份
        });

        var insufficient = SharePackFeedbackCoordinator.EstimateImportPlanSpace(plan, install, backupWorkDir, lowBackupProbe);
        Assert.False(insufficient.HasSufficientSpace);
        Assert.Equal(2, insufficient.Volumes.Count);
        Assert.NotNull(insufficient.InsufficientSpaceMessage);
        Assert.Contains(@"E:\", insufficient.InsufficientSpaceMessage!, StringComparison.OrdinalIgnoreCase);

        var badPreview = SharePackFeedbackCoordinator.BuildImportPreviewFeedback(plan, missingWorkshopCount: 0, insufficient);
        Assert.True(badPreview.HasInsufficientSpace);
        Assert.Equal("warning", badPreview.ToastSeverity);
        Assert.StartsWith("空间不足：", badPreview.SpaceSummaryText, StringComparison.Ordinal);
        Assert.Contains(@"E:\", badPreview.ToastMessage, StringComparison.OrdinalIgnoreCase);

        // 2) 两卷均充足 -> 正常绿色预览反馈并附空间估算摘要
        var ampleProbe = new FixedVolumeSpaceProbe(new Dictionary<string, long>
        {
            [@"D:\"] = 2L * 1024 * 1024 * 1024,
            [@"E:\"] = 2L * 1024 * 1024 * 1024,
        });

        var sufficient = SharePackFeedbackCoordinator.EstimateImportPlanSpace(plan, install, backupWorkDir, ampleProbe);
        Assert.True(sufficient.HasSufficientSpace);
        var okPreview = SharePackFeedbackCoordinator.BuildImportPreviewFeedback(plan, missingWorkshopCount: 0, sufficient);
        Assert.False(okPreview.HasInsufficientSpace);
        Assert.Equal("success", okPreview.ToastSeverity);
        Assert.Contains("空间估算：", okPreview.SpaceSummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public void D1_SharePackFeedbackCoordinator_ExportAndCommitFeedback_SurfacesDeficitRollbackAndPartialInstall()
    {
        var lowEst = new DiskSpaceEstimate
        {
            HasSufficientSpace = false,
            Volumes = Array.Empty<VolumeSpaceCheck>(),
            Summary = "空间估算：C:\\ 不足",
            InsufficientSpaceMessage = "磁盘空间不足，已中止操作（未写入任何文件）：卷 C:\\ 空间不足。",
        };

        var exportFail = SharePackFeedbackCoordinator.BuildExportFeedback(new ExportResult
        {
            Success = false,
            OutputPath = @"C:\out\pack.l4d2pack",
            WithFiles = true,
            DiskSpaceEstimate = lowEst,
            Error = "空间不足",
            Log = Array.Empty<string>(),
        });
        Assert.Equal("error", exportFail.Severity);
        Assert.Contains("未写入任何文件", exportFail.Message, StringComparison.Ordinal);

        var importPartial = SharePackFeedbackCoordinator.BuildCommitImportFeedback(new InstallResult
        {
            Success = true,
            Stage = "done",
            FilesCopied = 2,
            ConfigChanges = 2,
            UnresolvedCount = 1,
            Steps = Array.Empty<InstallStep>(),
            Log = Array.Empty<string>(),
        });
        Assert.Equal("warning", importPartial.Severity);
        Assert.Contains("另有 1 项未处理", importPartial.Message, StringComparison.Ordinal);

        var importRolledBack = SharePackFeedbackCoordinator.BuildCommitImportFeedback(new InstallResult
        {
            Success = false,
            Stage = "copy",
            Error = "摘要不匹配",
            RolledBack = true,
            Steps = Array.Empty<InstallStep>(),
            Log = Array.Empty<string>(),
        });
        Assert.Equal("error", importRolledBack.Severity);
        Assert.Contains("已自动回滚", importRolledBack.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void D1_SharePackFeedbackCoordinator_PrefetchFeedback_HonestVersionUnverifiedReporting()
    {
        // 缺少可信摘要时绝不把结构可读等同于来源已验证，必须明确标出「版本未验证」
        var pendingFeedback = SharePackFeedbackCoordinator.BuildPendingPrefetchFeedback(
            succeeded: 2,
            unverified: 2,
            failedDetails: Array.Empty<string>());
        Assert.Equal("info", pendingFeedback.Severity);
        Assert.Contains("版本未验证", pendingFeedback.Message, StringComparison.Ordinal);
        Assert.Contains("仅通过 VPK 结构检查", pendingFeedback.Message, StringComparison.Ordinal);

        var packFeedback = SharePackFeedbackCoordinator.BuildPackPrefetchFeedback(
            ok: 2,
            configApplied: 2,
            unverified: 1,
            mismatched: 1,
            fail: 1,
            failedDetails: new[] { "MapX(磁盘空间不足)" });
        Assert.Equal("warning", packFeedback.Severity);
        Assert.Contains("版本未验证", packFeedback.Message, StringComparison.Ordinal);
        Assert.Contains("版本差异拒收 1 项", packFeedback.Message, StringComparison.Ordinal);
        Assert.Contains("磁盘空间不足", packFeedback.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void D3_ProfilePersistenceCoordinator_AllCorruptedProfiles_ProtectsOriginalFilesWithoutThrowing()
    {
        var tempDir = Directory.CreateTempSubdirectory("l4d2-batchd-profiles-").FullName;
        try
        {
            var profilePath = Path.Combine(tempDir, "profiles.json");
            var backupPath = profilePath + ".bak1";
            const string corruptMain = "{ CORRUPT_MAIN_JSON";
            const string corruptBackup = "{ CORRUPT_BACKUP_JSON";
            File.WriteAllText(profilePath, corruptMain, new UTF8Encoding(false));
            File.WriteAllText(backupPath, corruptBackup, new UTF8Encoding(false));

            var coordinator = new ProfilePersistenceCoordinator(new ProfileStore(profilePath));

            var loaded = coordinator.LoadAll();
            Assert.True(loaded.IsAllCorrupted);
            Assert.Empty(loaded.Profiles);
            Assert.NotNull(loaded.WarningMessage);
            Assert.Contains("已保留原文件未覆盖", loaded.WarningMessage!, StringComparison.Ordinal);

            // 保存与删除均必须捕获 ProfileStore 损坏保护异常，不崩溃、不覆盖原文件
            var upsert = coordinator.TryUpsert(new ModProfile
            {
                Id = "p1",
                Name = "Test Profile",
                Role = "coop",
            });
            Assert.False(upsert.Succeeded);
            Assert.True(upsert.IsCorruptionProtected);
            Assert.Contains("已拒绝覆盖", upsert.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(corruptMain, File.ReadAllText(profilePath));
            Assert.Equal(corruptBackup, File.ReadAllText(backupPath));

            var deleted = coordinator.TryDelete("p1");
            Assert.False(deleted.Succeeded);
            Assert.True(deleted.IsCorruptionProtected);
            Assert.Equal(corruptMain, File.ReadAllText(profilePath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void D3_ProfilePersistenceCoordinator_ValidBackupRecovery_AllowsSubsequentUpsert()
    {
        var tempDir = Directory.CreateTempSubdirectory("l4d2-batchd-profiles-bak-").FullName;
        try
        {
            var profilePath = Path.Combine(tempDir, "profiles.json");
            var store = new ProfileStore(profilePath);
            store.Upsert(new ModProfile { Id = "p1", Name = "First", Role = "coop" });
            store.Upsert(new ModProfile { Id = "p2", Name = "Second", Role = "personal" });

            // 损坏主文件但保留 .bak1
            File.WriteAllText(profilePath, "{{broken", new UTF8Encoding(false));

            var coordinator = new ProfilePersistenceCoordinator(store);
            var loaded = coordinator.LoadAll();
            Assert.True(loaded.IsRecovered);
            Assert.False(loaded.IsAllCorrupted);
            Assert.NotEmpty(loaded.Profiles);

            var upsert = coordinator.TryUpsert(new ModProfile { Id = "p3", Name = "Third", Role = "host" });
            Assert.True(upsert.Succeeded);
            Assert.Equal("p3", upsert.SavedProfile?.Id);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task D2_LibraryScanCoordinator_TelemetryContract_IsSinglePassAndSanitized()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("l4d2-batchd-scan-").FullName;
        try
        {
            var installRoot = Path.Combine(tempDir, "SecretPlayerGame");
            var addons = Path.Combine(installRoot, "left4dead2", "addons");
            Directory.CreateDirectory(Path.Combine(addons, "workshop"));

            VpkPatchWriter.WriteVpk1(Path.Combine(addons, "secret_mod_a.vpk"), new Dictionary<string, byte[]>
            {
                ["models/weapons/melee/v_katana.mdl"] = Encoding.UTF8.GetBytes("katana-a"),
            });
            VpkPatchWriter.WriteVpk1(Path.Combine(addons, "secret_mod_b.vpk"), new Dictionary<string, byte[]>
            {
                ["models/weapons/melee/v_katana.mdl"] = Encoding.UTF8.GetBytes("katana-b-diff"),
            });
            File.WriteAllBytes(Path.Combine(addons, "broken.vpk"), Encoding.UTF8.GetBytes("BROKEN"));
            File.WriteAllText(
                Path.Combine(installRoot, "left4dead2", "addonlist.txt"),
                "\"AddonList\"\n{\n\t\"secret_mod_a.vpk\"\t\"1\"\n\t\"secret_mod_b.vpk\"\t\"1\"\n\t\"broken.vpk\"\t\"1\"\n}\n");

            var install = MakeInstall(installRoot);
            var dbPath = Path.Combine(tempDir, "catalog.db");
            var coordinator = new LibraryScanCoordinator();
            var outcome = await coordinator.ScanAsync(new LibraryScanRequest
            {
                Installation = install,
                DatabasePath = dbPath,
                VerifyDigests = true,
                MaxDegreeOfParallelism = 1,
            }, ct);

            Assert.True(outcome.HasTrustedSnapshot);
            Assert.Equal(3, outcome.Mods.Count);
            Assert.Equal(3, outcome.VpkMetrics.PhysicalOpens);
            Assert.True(outcome.VpkMetrics.FailureShortCircuits >= 1);

            var perf = outcome.BuildTelemetry(probeMs: 2.0, conflictGroupMs: 1.0, uiCommitMs: 3.0, totalMs: 20.0, conflictGroupCount: 1);
            var summary = perf.FormatSanitizedSummary();
            Assert.StartsWith("[perf] ", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("SecretPlayerGame", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret_mod_a", summary, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(ImportAction.Blocked)]
    [InlineData(ImportAction.VersionDiffers)]
    [InlineData(ImportAction.NeedDownload)]
    public void Import_preview_never_reports_matching_files_for_unresolved_items(ImportAction action)
    {
        var sample = MakeSampleImportPlan(MakeInstall(@"D:\Library"), 128);
        var plan = sample with { Items = [sample.Items[0] with { Action = action }] };
        foreach (var english in new[] { true, false })
        {
            var result = SharePackFeedbackCoordinator.BuildImportPreviewFeedback(plan, 0, null, english);
            Assert.Equal("warning", result.ToastSeverity);
            Assert.Contains(english ? "review" : "核对", result.ToastMessage);
            Assert.DoesNotContain("完全一致", result.SummaryText);
        }
    }
}
