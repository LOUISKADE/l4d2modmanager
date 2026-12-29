using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// v3.4.0 核心能力与独立审查闭环自动化测试（含 R-01 ~ R-06 专项回归）：
/// Module A — Windows 僵尸 PID 过滤；
/// Module B — 多分 P 战役地图（含纯 maps/*.bsp 真实 VPK 全链路 + 脚本安全守卫）折叠与红标过滤；
/// Module C — 非标准 VPK 严格结构嗅探（拒绝 HTML/截断 ZIP）+ 有界/自过期白名单。
/// </summary>
public sealed class V34FeatureTests : IDisposable
{
    private readonly string _root;

    public V34FeatureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-v34-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void WriteRealZip(string path, string entryName = "plugin/l4n.dll", string content = "L4N-PLUGIN-PAYLOAD")
    {
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        var entry = zip.CreateEntry(entryName);
        using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
        sw.Write(content);
    }

    private static void WriteVpk(string path, params (string EntryPath, string Content)[] entries)
    {
        using var pkg = new Package();
        foreach (var (entryPath, content) in entries)
        {
            pkg.AddFile(entryPath, Encoding.UTF8.GetBytes(content), multiChunk: false);
        }

        pkg.Write(path, repack: false);
    }

    // ==================== MODULE A: ZOMBIE-SAFE PROCESS DETECTION ====================

    [Fact]
    public void Failed_process_enumeration_cannot_confirm_that_the_game_stopped()
    {
        var unknown = GameProcessDetector.Probe("left4dead2", null, _ => throw new UnauthorizedAccessException());
        Assert.False(unknown.IsConfirmedStopped);
        Assert.False(GameProcessDetector.Probe("left4dead2", null, _ => [new Process()]).IsConfirmedStopped);
        Assert.True(GameProcessDetector.Probe("left4dead2", null, _ => []).IsConfirmedStopped);
        Assert.False(GameProcessDetector.Probe("left4dead2", null, _ => [Process.GetCurrentProcess()]).IsConfirmedStopped);
    }

    [Fact]
    public void ModuleA_GameProcessDetector_detects_current_process_as_alive_and_missing_pid_as_null()
    {
        var selfProbe = GameProcessDetector.InspectPid(Environment.ProcessId);
        Assert.NotNull(selfProbe);
        Assert.Equal(GameProcessLiveness.Alive, selfProbe!.Liveness);
        Assert.True(selfProbe.IsLive);
        Assert.False(selfProbe.IsZombie);

        var invalid = GameProcessDetector.InspectPid(0);
        Assert.Null(invalid);

        var currentName = Process.GetCurrentProcess().ProcessName;
        Assert.True(GameProcessDetector.IsProcessAlive(currentName));
        Assert.False(GameProcessDetector.IsProcessAlive("definitely_nonexistent_l4d2_proc_99999"));
    }

    [Fact]
    public void ModuleA_GameProcessDetector_classifies_exited_child_with_leaked_handle_as_zombie_not_alive()
    {
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/d /c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(child);
        Assert.True(child!.WaitForExit(30_000), "Child process did not exit within timeout.");

        var inspection = GameProcessDetector.InspectPid(child.Id);
        if (inspection is not null)
        {
            Assert.False(inspection.IsLive, $"Exited PID {child.Id} with held handle must NEVER be treated as live (got {inspection.Liveness}).");
            Assert.Equal(GameProcessLiveness.ZombieExited, inspection.Liveness);
            Assert.True(inspection.IsZombie);
            Assert.Equal((uint?)0u, inspection.ExitCode);
        }
    }

    [Fact]
    public void ModuleA_GameProcessDetector_IsTrackedProcessAlive_reports_exit_code_after_process_exits()
    {
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // /d skips per-machine and per-user AutoRun scripts. This test checks the
            // observed exit code, not process creation speed on a busy machine.
            Arguments = "/d /c exit 42",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(child);
        Assert.True(child!.WaitForExit(30_000), "The isolated exit-code helper did not finish.");

        var alive = GameProcessDetector.IsTrackedProcessAlive(child, out var exitCode);
        Assert.False(alive);
        Assert.Equal(42, exitCode);
    }

    // ==================== MODULE B: MULTI-PART CAMPAIGN OVERLAP FOLDING ====================

    [Fact]
    public async Task R01_MapsOnly_Vpk_roundtrips_through_LibraryScanCoordinator_and_FromMod_into_campaign_family()
    {
        // R-01 真实端到端集成测试：仅含 maps/*.bsp（无 missions/）的多 Part 自定义地图经真实扫描与 FromMod 必须自动归组
        var gameRoot = Path.Combine(_root, "r01-game");
        var gameData = Path.Combine(gameRoot, "left4dead2");
        var addonsDir = Path.Combine(gameData, "addons");
        Directory.CreateDirectory(Path.Combine(addonsDir, "workshop"));

        var installation = new GameInstallation
        {
            SteamLibraryRoot = gameRoot,
            InstallRoot = gameRoot,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        WriteVpk(
            Path.Combine(addonsDir, "hollow_town_part1.vpk"),
            ("maps/c1m1_hollow.bsp", "BSP-DATA-1"),
            ("materials/hollow/wall.vmt", "wall-v1"));
        WriteVpk(
            Path.Combine(addonsDir, "hollow_town_part2.vpk"),
            ("materials/hollow/wall.vmt", "wall-v2-different"));

        // 反向防误判：仅含 maps/*.nav 附属数据（无 .bsp、无 missions/）的武器包 Part 1/2 绝不能自动归组
        WriteVpk(
            Path.Combine(addonsDir, "tactical_ak_part1.vpk"),
            ("maps/c1m1_hotel.nav", "NAV-AUX-ONLY"),
            ("materials/weapons/ak_skin.vmt", "ak-v1"));
        WriteVpk(
            Path.Combine(addonsDir, "tactical_ak_part2.vpk"),
            ("materials/weapons/ak_skin.vmt", "ak-v2-different"));

        File.WriteAllText(
            installation.AddonListPath,
            "\"AddonList\"\n{\n" +
            "\t\"hollow_town_part1.vpk\"\t\t\"1\"\n" +
            "\t\"hollow_town_part2.vpk\"\t\t\"1\"\n" +
            "\t\"tactical_ak_part1.vpk\"\t\t\"1\"\n" +
            "\t\"tactical_ak_part2.vpk\"\t\t\"1\"\n" +
            "}\n",
            new UTF8Encoding(false));

        var dbPath = Path.Combine(_root, "r01-index.db");
        var scan = await new LibraryScanCoordinator().ScanAsync(
            new LibraryScanRequest
            {
                Installation = installation,
                DatabasePath = dbPath,
            },
            TestContext.Current.CancellationToken);

        Assert.True(scan.HasTrustedSnapshot);
        Assert.NotNull(scan.ConflictReport);

        var descriptors = scan.Mods.Select(m =>
        {
            scan.EffectsByKey.TryGetValue(m.StableKey, out var effect);
            return CampaignPartDescriptor.FromMod(m.StableKey, m.DisplayName, m.HasMissions, effect);
        }).ToList();

        var hollow1 = Assert.Single(descriptors, d => d.DisplayName.Contains("hollow_town_part1", StringComparison.OrdinalIgnoreCase));
        var hollow2 = Assert.Single(descriptors, d => d.DisplayName.Contains("hollow_town_part2", StringComparison.OrdinalIgnoreCase));
        var ak1 = Assert.Single(descriptors, d => d.DisplayName.Contains("tactical_ak_part1", StringComparison.OrdinalIgnoreCase));
        var ak2 = Assert.Single(descriptors, d => d.DisplayName.Contains("tactical_ak_part2", StringComparison.OrdinalIgnoreCase));

        Assert.True(hollow1.HasMaps, "Real VPK containing maps/*.bsp must set HasMaps=true through ModEffectAnalysis.");
        Assert.False(hollow1.HasMissions);
        Assert.False(ak1.HasMaps, "Auxiliary maps/*.nav without .bsp must NOT falsely trigger HasMaps=true.");

        var familyMap = CampaignPartFamilyDetector.Build(descriptors);
        Assert.True(familyMap.AreAllSameCampaignFamily(new[] { hollow1.StableKey, hollow2.StableKey }, out _));
        Assert.False(familyMap.AreAllSameCampaignFamily(new[] { ak1.StableKey, ak2.StableKey }, out _));

        var groups = ConflictGrouping.GroupConflicts(scan.ConflictReport!, campaignFamilies: familyMap);
        var hollowGroup = Assert.Single(groups, g => g.EntryPath.Contains("hollow/wall.vmt", StringComparison.OrdinalIgnoreCase));
        Assert.True(hollowGroup.IsCampaignPartOverlap);
        Assert.True(hollowGroup.IsBenign);

        var akGroup = Assert.Single(groups, g => g.EntryPath.Contains("weapons/ak_skin.vmt", StringComparison.OrdinalIgnoreCase));
        Assert.False(akGroup.IsCampaignPartOverlap);
        Assert.False(akGroup.IsBenign);

        var actionable = ConflictGrouping.BuildActionablePathsByMod(groups);
        Assert.False(actionable.ContainsKey(hollow1.StableKey));
        Assert.False(actionable.ContainsKey(hollow2.StableKey));
        Assert.True(actionable.ContainsKey(ak1.StableKey));
        Assert.True(actionable.ContainsKey(ak2.StableKey));
    }

    [Fact]
    public void ModuleB_and_R06_AutoFamily_folds_assets_but_preserves_differing_logic_scripts_until_manual_opt_in()
    {
        var descriptors = new[]
        {
            new CampaignPartDescriptor { StableKey = "workshop:101", DisplayName = "Chernobyl: Chapter One (Part 1)", HasMissions = true },
            new CampaignPartDescriptor { StableKey = "workshop:102", DisplayName = "Chernobyl: Chapter One (Part 2)", HasMissions = false },
            new CampaignPartDescriptor { StableKey = "workshop:999", DisplayName = "HD Wall Texture Overhaul", HasMissions = false, HasMaps = false },
        };

        var autoFamilyMap = CampaignPartFamilyDetector.Build(descriptors);
        Assert.True(autoFamilyMap.AreAllSameCampaignFamily(new[] { "workshop:101", "workshop:102" }, out var label, out var isManual));
        Assert.Contains("Chernobyl", label, StringComparison.OrdinalIgnoreCase);
        Assert.False(isManual);
        Assert.True(autoFamilyMap.AreAllAutoGrouped(new[] { "workshop:101", "workshop:102" }));

        var report = new ConflictReport
        {
            TotalMods = 3,
            EnabledMods = 3,
            AnalyzedMods = 3,
            TotalEntries = 500,
            Conflicts = new[]
            {
                // 同地图分 P 内部共享贴图 -> 自动折叠
                new ResourceConflict
                {
                    EntryPath = "materials/chernobyl/brick_wall.vmt",
                    TopLevel = "materials",
                    SameContent = false,
                    Providers = new[]
                    {
                        new ConflictProvider { StableKey = "workshop:101", DisplayName = "Chernobyl: Chapter One (Part 1)", Crc32 = 1, Length = 100 },
                        new ConflictProvider { StableKey = "workshop:102", DisplayName = "Chernobyl: Chapter One (Part 2)", Crc32 = 2, Length = 120 },
                    },
                },
                // R-06：同地图分 P 之间存在内容不同的 VScript 逻辑脚本 -> 自动归组绝不静默静音！
                new ResourceConflict
                {
                    EntryPath = "scripts/vscripts/coop.nut",
                    TopLevel = "scripts",
                    SameContent = false,
                    Providers = new[]
                    {
                        new ConflictProvider { StableKey = "workshop:101", DisplayName = "Chernobyl: Chapter One (Part 1)", Crc32 = 11, Length = 200 },
                        new ConflictProvider { StableKey = "workshop:102", DisplayName = "Chernobyl: Chapter One (Part 2)", Crc32 = 22, Length = 260 },
                    },
                },
                // 第三方无关 MOD 覆盖贴图 -> 真冲突
                new ResourceConflict
                {
                    EntryPath = "materials/chernobyl/concrete.vmt",
                    TopLevel = "materials",
                    SameContent = false,
                    Providers = new[]
                    {
                        new ConflictProvider { StableKey = "workshop:101", DisplayName = "Chernobyl: Chapter One (Part 1)", Crc32 = 10, Length = 100 },
                        new ConflictProvider { StableKey = "workshop:999", DisplayName = "HD Wall Texture Overhaul", Crc32 = 20, Length = 120 },
                    },
                },
            },
            Elapsed = TimeSpan.FromMilliseconds(5),
        };

        var autoGroups = ConflictGrouping.GroupConflicts(report, campaignFamilies: autoFamilyMap);
        var matGroup = Assert.Single(autoGroups, g => g.EntryPath.Contains("brick_wall.vmt", StringComparison.OrdinalIgnoreCase));
        Assert.True(matGroup.IsCampaignPartOverlap);
        Assert.True(matGroup.IsBenign);

        var scriptGroupAuto = Assert.Single(autoGroups, g => g.EntryPath.Contains("coop.nut", StringComparison.OrdinalIgnoreCase));
        Assert.False(scriptGroupAuto.IsCampaignPartOverlap, "Auto-detected campaign family must NOT silently fold differing logic scripts.");
        Assert.False(scriptGroupAuto.IsBenign);
        Assert.True(scriptGroupAuto.IsBlockedLogic);

        var autoActionable = ConflictGrouping.BuildActionablePathsByMod(autoGroups);
        Assert.Contains("scripts/vscripts/coop.nut", autoActionable["workshop:102"]);

        // 用户显式手动归组后才允许折叠同组逻辑脚本
        var manualFamilyMap = CampaignPartFamilyDetector.Build(descriptors, new[] { "workshop:101+workshop:102" });
        var manualGroups = ConflictGrouping.GroupConflicts(report, campaignFamilies: manualFamilyMap);
        var scriptGroupManual = Assert.Single(manualGroups, g => g.EntryPath.Contains("coop.nut", StringComparison.OrdinalIgnoreCase));
        Assert.True(scriptGroupManual.IsCampaignPartOverlap);
        Assert.True(scriptGroupManual.IsBenign);
        Assert.False(scriptGroupManual.IsBlockedLogic);
    }

    [Fact]
    public void ModuleB_ManualCampaignFamily_and_Whitelist_persist_roundtrip_and_preserve_legacy_empty_digest()
    {
        Assert.Equal(
            WorkspaceStateStore.EmptyContentDigest,
            WorkspaceStateStore.ComputeContentDigest(new WorkspaceStateSnapshot()));

        var manualGroupId = "workshop:501+workshop:502";

        var familyMap = CampaignPartFamilyDetector.Build(
            Array.Empty<CampaignPartDescriptor>(),
            new[] { manualGroupId });
        Assert.True(familyMap.AreAllSameCampaignFamily(new[] { "workshop:501", "workshop:502" }, out _, out var isManual));
        Assert.True(isManual);

        var storeFile = Path.Combine(_root, "ws-store", "workspace_state.json");
        var store = new WorkspaceStateStore(storeFile);
        var installRoot = Path.Combine(_root, "l4d2-inst");

        var initial = new WorkspaceStateSnapshot
        {
            WhitelistedNonVpkKeys = new List<string> { "workshop:777" },
            ManualCampaignFamilyGroups = new List<string> { manualGroupId },
        };
        var save1 = store.TrySaveForInstallation(installRoot, initial, WorkspaceBaseline.Empty);
        Assert.True(save1.Succeeded);

        var loaded = store.LoadForInstallation(installRoot);
        Assert.NotNull(loaded.Snapshot);
        Assert.Contains("workshop:777", loaded.Snapshot!.WhitelistedNonVpkKeys);
        Assert.Contains(manualGroupId, loaded.Snapshot.ManualCampaignFamilyGroups);

        var merged = WorkspaceStateStore.MergeThreeWay(
            initial,
            localSnapshot: initial with { ManualCampaignFamilyGroups = new List<string> { manualGroupId, "workshop:601+workshop:602" } },
            diskSnapshot: initial with { WhitelistedNonVpkKeys = new List<string> { "workshop:777", "workshop:888" } });
        Assert.False(merged.HasConflicts);
        Assert.Contains("workshop:888", merged.Merged.WhitelistedNonVpkKeys);
        Assert.Contains("workshop:601+workshop:602", merged.Merged.ManualCampaignFamilyGroups);
    }

    // ==================== MODULE C: STRICT SNIFFER (R-04) + SCOPED WHITELIST (R-02) ====================

    [Fact]
    public void ModuleC_and_R04_ArchiveHeaderSniffer_validates_real_zip_and_rejects_html_text_truncated_zip_and_corrupt_vpk()
    {
        string WriteSample(string name, byte[] bytes)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        // 1) Real structurally readable ZIP archive (L4N-style plugin pack) -> candidate=True
        var realZipPath = Path.Combine(_root, "l4n_real_zip.vpk");
        WriteRealZip(realZipPath);
        var zipRes = ArchiveHeaderSniffer.Sniff(realZipPath);
        Assert.Equal(NonVpkContainerKind.ZipArchive, zipRes.Kind);
        Assert.True(zipRes.IsNonVpkDistributionCandidate);
        Assert.True(ArchiveHeaderSniffer.TryParseNonVpkProblem(zipRes.ProblemText, out var zipTag, out _));
        Assert.Equal("ZIP", zipTag);

        // 2) R-04: 10-byte magic-only truncated ZIP -> MUST be rejected (candidate=False)
        var truncZip = new byte[] { (byte)'P', (byte)'K', 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00 };
        var truncZipRes = ArchiveHeaderSniffer.Sniff(WriteSample("trunc_zip.vpk", truncZip));
        Assert.False(truncZipRes.IsNonVpkDistributionCandidate);
        Assert.Equal("CORRUPT-ZIP", truncZipRes.FormatTag);

        // 3) R-04: HTML 404 error page & JSON error payload -> MUST be rejected (TextOrHtmlErrorPayload, candidate=False)
        var htmlBytes = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><head><title>404 Not Found</title></head><body>Not Found</body></html>");
        var htmlRes = ArchiveHeaderSniffer.Sniff(WriteSample("html404.vpk", htmlBytes));
        Assert.Equal(NonVpkContainerKind.TextOrHtmlErrorPayload, htmlRes.Kind);
        Assert.False(htmlRes.IsNonVpkDistributionCandidate);

        var jsonBytes = Encoding.UTF8.GetBytes("{\"error\":\"rate_limited\",\"message\":\"try again later\",\"padding\":\"0123456789abcdef0123456789abcdef\"}");
        var jsonRes = ArchiveHeaderSniffer.Sniff(WriteSample("json_err.vpk", jsonBytes));
        Assert.Equal(NonVpkContainerKind.TextOrHtmlErrorPayload, jsonRes.Kind);
        Assert.False(jsonRes.IsNonVpkDistributionCandidate);

        // 4) Header-only 7z (>= 32B, v0), RAR5 (>= 20B), GZIP (>= 18B) -> candidate=True with honest header-only wording
        var szPayload = new byte[64];
        byte[] szMagic = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 };
        Array.Copy(szMagic, szPayload, szMagic.Length);
        var szRes = ArchiveHeaderSniffer.Sniff(WriteSample("pack.7z.vpk", szPayload));
        Assert.Equal(NonVpkContainerKind.SevenZipArchive, szRes.Kind);
        Assert.True(szRes.IsNonVpkDistributionCandidate);
        Assert.Contains("未解压校验", szRes.ProblemText);

        var rarPayload = new byte[64];
        byte[] rarMagic = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
        Array.Copy(rarMagic, rarPayload, rarMagic.Length);
        var rarRes = ArchiveHeaderSniffer.Sniff(WriteSample("pack.rar.vpk", rarPayload));
        Assert.Equal(NonVpkContainerKind.RarArchive, rarRes.Kind);
        Assert.True(rarRes.IsNonVpkDistributionCandidate);

        var gzPayload = new byte[64];
        gzPayload[0] = 0x1F; gzPayload[1] = 0x8B; gzPayload[2] = 0x08;
        var gzRes = ArchiveHeaderSniffer.Sniff(WriteSample("pack.gz.vpk", gzPayload));
        Assert.Equal(NonVpkContainerKind.GzipOrXzArchive, gzRes.Kind);
        Assert.True(gzRes.IsNonVpkDistributionCandidate);

        // 5) Genuine corrupt VPK (34 12 AA 55), 0-byte, all-zero -> real errors (candidate=False)
        var corruptVpk = new byte[] { 0x34, 0x12, 0xAA, 0x55, 0x01, 0x00, 0x00, 0x00 };
        Assert.False(ArchiveHeaderSniffer.Sniff(WriteSample("broken_magic.vpk", corruptVpk)).IsNonVpkDistributionCandidate);
        Assert.False(ArchiveHeaderSniffer.Sniff(WriteSample("empty.vpk", Array.Empty<byte>())).IsNonVpkDistributionCandidate);
        Assert.False(ArchiveHeaderSniffer.Sniff(WriteSample("allzero.vpk", new byte[256])).IsNonVpkDistributionCandidate);
    }

    [Fact]
    public void ModuleC_and_R02_Whitelist_skips_active_non_vpk_but_never_exempts_updated_valid_vpk_or_corrupt_vpk()
    {
        var gameRoot = Path.Combine(_root, "l4d2-r02-game");
        var gameData = Path.Combine(gameRoot, "left4dead2");
        var workshopDir = Path.Combine(gameData, "addons", "workshop");
        Directory.CreateDirectory(workshopDir);

        var installation = new GameInstallation
        {
            SteamLibraryRoot = gameRoot,
            InstallRoot = gameRoot,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        WriteVpk(Path.Combine(workshopDir, "1000001.vpk"), ("materials/test/shared.vmt", "v1"));

        var targetPath = Path.Combine(workshopDir, "2900000001.vpk");
        WriteRealZip(targetPath);

        File.WriteAllText(
            installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"workshop\\1000001.vpk\"\t\t\"1\"\n\t\"workshop\\2900000001.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false));

        var scanned = new ModScanner().Scan(installation, cancellationToken: TestContext.Current.CancellationToken);
        var l4nMod = Assert.Single(scanned.Mods, m => m.WorkshopId == "2900000001");
        Assert.True(ArchiveHeaderSniffer.TryParseNonVpkProblem(l4nMod.Problem, out var tag, out _));
        Assert.Equal("ZIP", tag);

        var whitelist = new HashSet<string>(StringComparer.Ordinal) { l4nMod.StableKey };

        // State 1: 非 VPK 真实 ZIP -> 未加白名单时报警，加白名单后安全跳过
        var reportNoWl = new ConflictAnalyzer().Analyze(installation, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, reportNoWl.SkippedMods);
        Assert.True(reportNoWl.HasUncheckedMods);

        var reportWithWl = new ConflictAnalyzer().Analyze(
            installation,
            enabledOverrides: null,
            titleByKey: null,
            preDiscovered: null,
            preReadAddonList: null,
            cancellationToken: TestContext.Current.CancellationToken,
            whitelistedNonVpkKeys: whitelist);
        Assert.Equal(0, reportWithWl.SkippedMods);
        Assert.False(reportWithWl.HasUncheckedMods);
        Assert.Equal(1, reportWithWl.WhitelistedSkippedMods);
        Assert.Equal(1, reportWithWl.AnalyzedMods);

        // State 2 (R-02): 作者更新该工坊条目为正常可读 VPK（且与 1000001 存在真实贴图冲突）-> 即使历史白名单键仍在，绝不能静默跳过！
        WriteVpk(targetPath, ("materials/test/shared.vmt", "v2-real-conflict"));
        var reportUpdatedValid = new ConflictAnalyzer().Analyze(
            installation,
            enabledOverrides: null,
            titleByKey: null,
            preDiscovered: null,
            preReadAddonList: null,
            cancellationToken: TestContext.Current.CancellationToken,
            whitelistedNonVpkKeys: whitelist);
        Assert.Equal(2, reportUpdatedValid.AnalyzedMods);
        Assert.Equal(0, reportUpdatedValid.WhitelistedSkippedMods);
        Assert.Equal(0, reportUpdatedValid.SkippedMods);
        Assert.Equal(1, reportUpdatedValid.ResourceConflicts);

        // State 3 (R-02): 该文件损坏为截断标准 VPK -> 即使历史白名单键仍在，绝不能免检，必须进入 SkippedMods 告警！
        File.WriteAllBytes(targetPath, new byte[] { 0x34, 0x12, 0xAA, 0x55, 0x02, 0x00, 0x00, 0x00 });
        var reportCorruptVpk = new ConflictAnalyzer().Analyze(
            installation,
            enabledOverrides: null,
            titleByKey: null,
            preDiscovered: null,
            preReadAddonList: null,
            cancellationToken: TestContext.Current.CancellationToken,
            whitelistedNonVpkKeys: whitelist);
        Assert.Equal(1, reportCorruptVpk.AnalyzedMods);
        Assert.Equal(0, reportCorruptVpk.WhitelistedSkippedMods);
        Assert.Equal(1, reportCorruptVpk.SkippedMods);
        Assert.True(reportCorruptVpk.HasUncheckedMods);
    }
}
