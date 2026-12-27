using System.Net;
using System.Net.Http;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Packing;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 覆盖本次独立审查的全部 P0/P1 修复、SQLite 零重开热缓存，以及四大原始目标的 Phase 3 新能力端到端测试。
/// </summary>
public sealed class AuditFixesAndPhase3FeatureTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _install;

    public AuditFixesAndPhase3FeatureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-p3-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        Directory.CreateDirectory(Path.Combine(gameData, "cfg"));

        _install = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P0_1_VmtFix_skips_valid_map_world_textures_respects_priority_and_handles_bom_utf16()
    {
        // 含 .bsp 的地图包：materials/newtexture/img_wall5.vmt 带 $phong + $ssbump 是合法世界笔刷，绝不可误改！
        var mapVpk = Path.Combine(_install.WorkshopAddonsRoot, "1001.vpk");
        VpkPatchWriter.WriteVpk1(mapVpk, new Dictionary<string, byte[]>
        {
            ["maps/custom_m1.bsp"] = Encoding.UTF8.GetBytes("VBSP-MAP"),
            ["materials/newtexture/img_wall5.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t$basetexture \"newtexture/wall\"\n\t$phong 1\n\t$ssbump 1\n}\n"),
            ["materials/newtexture/floor.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t$basetexture \"newtexture/floor\"\n\t$phong 1\n}\n"),
        });

        // 角色模型包（无 .bsp，含 UTF-8 BOM + $lightwarptexture）应被正确捕获
        var charVpk = Path.Combine(_install.WorkshopAddonsRoot, "1002.vpk");
        var bomUtf8 = new UTF8Encoding(true);
        var bomVmtBytes = bomUtf8.GetPreamble().Concat(bomUtf8.GetBytes("LightmappedGeneric\n{\n\t$basetexture \"char/a\"\n\t$lightwarptexture \"char/warp\"\n}\n")).ToArray();
        VpkPatchWriter.WriteVpk1(charVpk, new Dictionary<string, byte[]>
        {
            ["materials/lemon2022/all_lance.vmt"] = bomVmtBytes,
            ["materials/models/shared_mat.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t$basetexture \"ok\"\n}\n"),
        });

        // 低优先级包里有同路径坏材质：高优先级 1002.vpk 已经是健康的 VertexLitGeneric，不能被低优先级反盖！
        var lowPrioVpk = Path.Combine(_install.WorkshopAddonsRoot, "1003.vpk");
        VpkPatchWriter.WriteVpk1(lowPrioVpk, new Dictionary<string, byte[]>
        {
            ["materials/models/shared_mat.vmt"] = Encoding.UTF8.GetBytes("LightmappedGeneric\n{\n\t$basetexture \"bad\"\n}\n"),
        });

        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\1002.vpk\"\t\t\"1\"\r\n\t\"workshop\\1001.vpk\"\t\t\"1\"\r\n\t\"workshop\\1003.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var svc = new SafehousePluginService(_root);
        var res = svc.InstallVmtFixMod(_install, new[] { lowPrioVpk, mapVpk, charVpk }, requireGameStopped: false);
        Assert.True(res.Success, res.Error);
        Assert.Equal(1, res.AffectedCount);
        Assert.Contains(res.Details, d => d.Contains("all_lance.vmt"));
        Assert.DoesNotContain(res.Details, d => d.Contains("img_wall5.vmt"));
        Assert.DoesNotContain(res.Details, d => d.Contains("floor.vmt"));
        Assert.DoesNotContain(res.Details, d => d.Contains("shared_mat.vmt"));

        // 确认 _01_l4d2mods_vmt_fix.vpk 被置顶插入到 addonlist.txt 第一条
        var doc = new AddonListReader().Read(_install.AddonListPath);
        Assert.Equal(SafehousePluginService.VmtFixPatchFileName, doc.Entries[0].Key);
    }

    [Fact]
    public void P0_2_CrashAnalyzer_avoids_false_positive_on_normal_exit_deduplicates_matches_bare_material_and_parses_xml()
    {
        var modVpk = Path.Combine(_install.WorkshopAddonsRoot, "3254847741.vpk");
        VpkPatchWriter.WriteVpk1(modVpk, new Dictionary<string, byte[]>
        {
            ["materials/lemon2022/char/all_lance_base.vmt"] = Encoding.UTF8.GetBytes("LightmappedGeneric { }"),
        });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\3254847741.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        // 写入 50 条完全重复的裸材质 vertex 报错行，且退出码为 0（正常退出）
        var sb = new StringBuilder();
        for (var i = 0; i < 50; i++)
        {
            sb.AppendLine("Material lemon2022/char/all_lance_base uses unknown shader vertex warning error");
        }
        File.WriteAllText(Path.Combine(_install.GameDataRoot, "console.log"), sb.ToString(), new UTF8Encoding(false));

        var analyzer = new CrashAnalyzer(Path.Combine(_root, "crash-reports"));
        var report = analyzer.Analyze(
            _install,
            exitCode: 0,
            peakWorkingSetMb: 400,
            peakVirtualMb: 900,
            DateTimeOffset.UtcNow.AddMinutes(-2),
            TimeSpan.FromMinutes(2));

        Assert.False(report.IsAbnormalExit);
        Assert.DoesNotContain("studiorender.dll", report.PrimaryCauseTitle);
        Assert.Contains("正常退出", report.PrimaryCauseTitle);
        // 50 条重复告警已折叠成 1 条带 (×50)
        var singleErr = Assert.Single(report.KeyErrorLines);
        Assert.Contains("(×50)", singleErr);
        // 裸材质路径成功反查到嫌疑 MOD
        Assert.Contains(report.SuspectMods, s => s.StableKey == "workshop:3254847741");

        // 语言无关 XML Event 1000 解析（模拟中文 Windows wevtutil /f:xml）
        const string xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <EventData>
                <Data Name='AppName'>left4dead2.exe</Data>
                <Data Name='AppTimeStamp'>5f2a1b3c</Data>
                <Data Name='ModuleName'>studiorender.dll</Data>
                <Data Name='ExceptionCode'>c0000005</Data>
              </EventData>
            </Event>
            """;
        var (mod, exCode) = CrashAnalyzer.ParseFaultingEventXml(xml);
        Assert.Equal("studiorender.dll", mod);
        Assert.Equal("0xc0000005", exCode);
    }

    [Fact]
    public void P0_3_and_P1_1_2_3_4_Core_fixes_all_verified()
    {
        // P1-2: MAC-10 武器归类 + 无引号 addonDescription
        Assert.Equal("消音冲锋枪 (MAC-10)", ModEffectAnalyzer.DetectConflictObject("models/v_models/v_silenced_smg.mdl"));
        Assert.Equal("消音冲锋枪 (MAC-10)", ModEffectAnalyzer.DetectConflictObject("models/w_models/weapons/w_smg_a.mdl"));
        Assert.Equal("UZI 冲锋枪", ModEffectAnalyzer.DetectConflictObject("models/w_models/weapons/w_smg_uzi.mdl"));
        var effect = ModEffectAnalyzer.Analyze(
            new[] { "models/v_models/v_silenced_smg.mdl" },
            "\"AddonInfo\"\n{\n\taddonTitle \"MAC10 Skin\"\n\taddonDescription \"Valve unquoted key desc\"\n}\n");
        Assert.Equal("Valve unquoted key desc", effect.ExtractedDescription);

        // P1-1: *_addon.nut 原生链式钩子不再误判为红色 BlockedLogic
        Assert.True(ConflictGrouping.IsCoexistentVScriptHook("scripts/vscripts/director_base_addon.nut"));
        Assert.True(ConflictGrouping.IsCoexistentVScriptHook("scripts/vscripts/mapspawn_addon.nut"));
        var fakeReport = new ConflictReport
        {
            TotalMods = 2,
            EnabledMods = 2,
            AnalyzedMods = 2,
            TotalEntries = 2,
            Elapsed = TimeSpan.Zero,
            Conflicts = new[]
            {
                new ResourceConflict
                {
                    EntryPath = "scripts/vscripts/director_base_addon.nut",
                    TopLevel = "scripts",
                    SameContent = false,
                    Providers = new[]
                    {
                        new ConflictProvider { StableKey = "workshop:1", DisplayName = "AI Mod", Crc32 = 1, Length = 10 },
                        new ConflictProvider { StableKey = "workshop:2", DisplayName = "VSLib", Crc32 = 2, Length = 20 },
                    },
                },
            },
        };
        var grouped = ConflictGrouping.GroupConflicts(fakeReport);
        var hookGroup = Assert.Single(grouped);
        Assert.False(hookGroup.IsBlockedLogic);
        Assert.True(hookGroup.IsBenign);

        // P1-3: VMT 无引号 $basetexture 与 include 依赖解析
        var vmtMod = Path.Combine(_install.WorkshopAddonsRoot, "5001.vpk");
        VpkPatchWriter.WriteVpk1(vmtMod, new Dictionary<string, byte[]>
        {
            ["materials/custom/gun.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\tinclude \"materials/custom/base.vmt\"\n\t$basetexture \"custom/gun_albedo\"\n}\n"),
            ["materials/custom/base.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t$bumpmap \"custom/gun_bump\"\n}\n"),
            ["materials/custom/gun_albedo.vtf"] = Encoding.UTF8.GetBytes("VTF-1"),
            ["materials/custom/gun_bump.vtf"] = Encoding.UTF8.GetBytes("VTF-2"),
        });
        var ovrSvc = new ConflictOverrideService(ConflictOverrideService.ResolveManifestPathForInstallation(_install, _root), _root);
        var preview = ovrSvc.BuildPreview("materials/custom/gun.vmt", "workshop:5001", vmtMod, "Gun", new[] { "Other" });
        Assert.Contains("materials/custom/gun_albedo.vtf", preview.FilesToBundle);
        Assert.Contains("materials/custom/base.vmt", preview.FilesToBundle);
        Assert.Contains("materials/custom/gun_bump.vtf", preview.FilesToBundle);

        // P1-4: 两个带 VPK 魔数的 campaign_001.vpk + campaign_002.vpk 不再误合并成坏分卷
        VpkPatchWriter.WriteVpk1(Path.Combine(_install.AddonsRoot, "campaign_001.vpk"), new Dictionary<string, byte[]> { ["maps/c1.bsp"] = Encoding.UTF8.GetBytes("M1") });
        VpkPatchWriter.WriteVpk1(Path.Combine(_install.AddonsRoot, "campaign_002.vpk"), new Dictionary<string, byte[]> { ["maps/c2.bsp"] = Encoding.UTF8.GetBytes("M2") });
        var scan = new ModScanner().Scan(_install, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, scan.Mods.Count(m => m.DisplayName.StartsWith("campaign_", StringComparison.OrdinalIgnoreCase)));
        Assert.All(scan.Mods.Where(m => m.DisplayName.StartsWith("campaign_", StringComparison.OrdinalIgnoreCase)), m =>
        {
            Assert.Equal(ModPackageShape.SingleFile, m.Shape);
            Assert.Null(m.Problem);
        });
        // 未登记工坊 MOD 的 AddonListKey 使用反斜杠
        var unlistedWs = scan.Mods.Single(m => m.WorkshopId == "5001");
        Assert.Equal(@"workshop\5001.vpk", unlistedWs.AddonListKey);

        // P0-3: 联机包导出跳过托管插件 VPK 并支持 Schema v2
        VpkPatchWriter.WriteVpk1(Path.Combine(_install.AddonsRoot, ConflictOverrideService.PatchFileName), new Dictionary<string, byte[]> { ["materials/x.vtf"] = Encoding.UTF8.GetBytes("X") });
        File.WriteAllText(
            _install.AddonListPath,
            $"\"AddonList\"\r\n{{\r\n\t\"{ConflictOverrideService.PatchFileName}\"\t\t\"1\"\r\n\t\"workshop\\5001.vpk\"\t\t\"1\"\r\n}}\r\n",
            new UTF8Encoding(false));

        var exporter = new ModPackExporter();
        var (manifest, _, _) = exporter.BuildManifest(
            _install,
            "v2 测试包",
            overrideRules: new[]
            {
                new ModPackOverrideRule { ConflictPaths = new[] { "materials/custom/gun.vmt" }, WinnerKey = "workshop:5001", WinnerTitle = "Gun" },
            },
            loadOrder: new[] { "workshop:5001" });

        Assert.Equal(2, manifest.SchemaVersion);
        Assert.Single(manifest.Items);
        Assert.Equal("workshop:5001", manifest.Items[0].Key);
        Assert.NotNull(manifest.OverrideRules);
        Assert.Single(manifest.OverrideRules!);
    }

    private sealed class CountingVpkReader : IVpkSnapshotReader
    {
        private readonly ValvePakVpkReader _inner = new();
        public int Opens;
        public VpkSummary Read(string p, CancellationToken ct = default) { Interlocked.Increment(ref Opens); return _inner.Read(p, ct); }
        public IReadOnlyList<string> ListEntries(string p, CancellationToken ct = default) { Interlocked.Increment(ref Opens); return _inner.ListEntries(p, ct); }
        public IReadOnlyList<VpkEntryRef> ListEntryDetails(string p, CancellationToken ct = default) { Interlocked.Increment(ref Opens); return _inner.ListEntryDetails(p, ct); }
        public VpkDirectorySnapshot ReadWithEntries(string p, CancellationToken ct = default) { Interlocked.Increment(ref Opens); return _inner.ReadWithEntries(p, ct); }
    }

    [Fact]
    public async Task Perf_Sqlite_vpk_entry_cache_achieves_zero_physical_opens_on_warm_scan()
    {
        var ct = TestContext.Current.CancellationToken;
        var vpkPath = Path.Combine(_install.WorkshopAddonsRoot, "777001.vpk");
        VpkPatchWriter.WriteVpk1(vpkPath, new Dictionary<string, byte[]>
        {
            ["addoninfo.txt"] = Encoding.UTF8.GetBytes("\"AddonInfo\"\n{\n\taddonTitle \"Cached Mod\"\n\taddonDescription \"Cached Desc\"\n}\n"),
            ["models/v_models/v_rifle_ak47.mdl"] = Encoding.UTF8.GetBytes("MDL"),
        });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\777001.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        var dbPath = Path.Combine(_root, "catalog.db");
        var coordinator = new LibraryScanCoordinator();

        // 1) 冷扫描：物理打开 1 次并写入 mod_vpk_cache
        var coldCounter = new CountingVpkReader();
        var cold = await coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _install,
            DatabasePath = dbPath,
            BaseVpkReaderFactory = () => coldCounter,
            VerifyDigests = true,
        }, ct);
        Assert.Equal(1, coldCounter.Opens);
        Assert.Equal("Cached Desc", cold.EffectsByKey["workshop:777001"].ExtractedDescription);
        Assert.NotNull(cold.MemoryBudget);

        // 2) 热扫描（VerifyDigests=false）：从 SQLite mod_vpk_cache 命中，物理 VPK 打开数为 0！
        var warmCounter = new CountingVpkReader();
        var warm = await coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _install,
            DatabasePath = dbPath,
            BaseVpkReaderFactory = () => warmCounter,
            VerifyDigests = false,
        }, ct);
        Assert.Equal(0, warmCounter.Opens);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
        Assert.Equal("Cached Desc", warm.EffectsByKey["workshop:777001"].ExtractedDescription);
        Assert.NotNull(warm.ScopeReport);
        Assert.NotNull(warm.ConflictReport);
        Assert.NotNull(warm.MemoryBudget);
    }

    [Fact]
    public void Goal1_LocalStagingService_hardlinks_detects_workshop_update_exports_as_workshop_and_restores_cleanly()
    {
        var wsVpk = Path.Combine(_install.WorkshopAddonsRoot, "888001.vpk");
        VpkPatchWriter.WriteVpk1(wsVpk, new Dictionary<string, byte[]>
        {
            ["materials/ui/icon.vtf"] = Encoding.UTF8.GetBytes("V1-PAYLOAD"),
        });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\888001.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        var staging = new LocalStagingService(_root);
        var enable = staging.EnableAndSync(_install, requireGameStopped: false);
        Assert.True(enable.Success, enable.Error);
        Assert.Equal(1, enable.StagedCount);

        var stagedVpk = Path.Combine(_install.AddonsRoot, "_lm_888001.vpk");
        Assert.True(File.Exists(stagedVpk));
        var docAfterEnable = new AddonListReader().Read(_install.AddonListPath);
        Assert.True(docAfterEnable.Find("_lm_888001.vpk")?.Enabled == true);
        Assert.True(docAfterEnable.Find(@"workshop\888001.vpk")?.Enabled == false);

        // 处于本地化代理模式时导出联机包，仍应识别并导出为标准 workshop:888001！
        var (manifest, _, _) = new ModPackExporter().BuildManifest(_install, "Staged Export");
        var exported = Assert.Single(manifest.Items);
        Assert.Equal("workshop:888001", exported.Key);
        Assert.Equal("workshop", exported.Source);
        Assert.Equal("888001.vpk", exported.Members[0].Name);

        // 模拟 Steam 更新替换了工坊 VPK -> 应检测到 OutOfSyncCount == 1
        VpkPatchWriter.WriteVpk1(wsVpk, new Dictionary<string, byte[]>
        {
            ["materials/ui/icon.vtf"] = Encoding.UTF8.GetBytes("V2-UPDATED-LARGER-PAYLOAD"),
        });
        var statusAfterUpdate = staging.InspectStatus(_install);
        Assert.Equal(1, statusAfterUpdate.OutOfSyncCount);

        // 再次同步应更新成功
        var sync = staging.EnableAndSync(_install, requireGameStopped: false);
        Assert.True(sync.Success, sync.Error);
        Assert.Equal(1, sync.UpdatedCount);
        Assert.Equal(0, staging.InspectStatus(_install).OutOfSyncCount);

        // 一键还原 -> 恢复 workshop\888001.vpk = 1 并删除 _lm_888001.vpk
        var disable = staging.DisableAndRestore(_install, requireGameStopped: false);
        Assert.True(disable.Success, disable.Error);
        Assert.False(File.Exists(stagedVpk));
        var docAfterRestore = new AddonListReader().Read(_install.AddonListPath);
        Assert.True(docAfterRestore.Find(@"workshop\888001.vpk")?.Enabled == true);

        // 坏占位非 VPK 文件（如 33 字节文本文件）应自动跳过并给出警告，避免游戏启动报 Can't load malformed vpk
        var badPlaceholder = Path.Combine(_install.WorkshopAddonsRoot, "888002.vpk");
        File.WriteAllText(badPlaceholder, "NOT-A-VALID-VPK-PLACEHOLDER-33B!!", new UTF8Encoding(false));
        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\888001.vpk\"\t\t\"1\"\r\n\t\"workshop\\888002.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));
        var enableWithBad = staging.EnableAndSync(_install, requireGameStopped: false);
        Assert.True(enableWithBad.Success, enableWithBad.Error);
        Assert.Equal(1, enableWithBad.StagedCount);
        Assert.False(File.Exists(Path.Combine(_install.AddonsRoot, "_lm_888002.vpk")));
        Assert.Contains(enableWithBad.Warnings, w => w.Contains("888002.vpk"));
    }

    [Fact]
    public void Goal2_VpkBundleService_consolidates_cosmetic_mods_skips_scripts_and_unbundles_cleanly()
    {
        var cos1 = Path.Combine(_install.WorkshopAddonsRoot, "9001.vpk");
        var cos2 = Path.Combine(_install.WorkshopAddonsRoot, "9002.vpk");
        var scriptMod = Path.Combine(_install.WorkshopAddonsRoot, "9003.vpk");

        VpkPatchWriter.WriteVpk1(cos1, new Dictionary<string, byte[]>
        {
            ["materials/hud/shared.vtf"] = Encoding.UTF8.GetBytes("FROM-HIGH-PRIO-9001"),
            ["sound/weapons/ak47/fire.wav"] = Encoding.UTF8.GetBytes("WAV-1"),
        });
        VpkPatchWriter.WriteVpk1(cos2, new Dictionary<string, byte[]>
        {
            ["materials/hud/shared.vtf"] = Encoding.UTF8.GetBytes("FROM-LOW-PRIO-9002"),
            ["materials/hud/extra.vtf"] = Encoding.UTF8.GetBytes("EXTRA-2"),
        });
        VpkPatchWriter.WriteVpk1(scriptMod, new Dictionary<string, byte[]>
        {
            ["scripts/vscripts/custom.nut"] = Encoding.UTF8.GetBytes("print(\"hi\")"),
        });

        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\9001.vpk\"\t\t\"1\"\r\n\t\"workshop\\9002.vpk\"\t\t\"1\"\r\n\t\"workshop\\9003.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var bundler = new VpkBundleService(_root);
        var built = bundler.BuildBundles(_install, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(built.Success, built.Error);
        Assert.Equal(2, built.ConsolidatedModCount);
        Assert.Equal(1, built.BundleFileCount);

        var bundlePath = Path.Combine(_install.AddonsRoot, "_02_l4d2mods_bundle_01.vpk");
        Assert.True(File.Exists(bundlePath));

        // 校验高优先级 9001.vpk 胜出且脚本包 9003.vpk 保持原样启用
        using (var pkg = Package.Open(bundlePath, StringComparison.OrdinalIgnoreCase))
        {
            var e = pkg.FindEntry("materials/hud/shared.vtf");
            Assert.NotNull(e);
            pkg.ReadEntry(e!, out var data, false);
            Assert.Equal("FROM-HIGH-PRIO-9001", Encoding.UTF8.GetString(data!));
            Assert.NotNull(pkg.FindEntry("materials/hud/extra.vtf"));
            Assert.Null(pkg.FindEntry("scripts/vscripts/custom.nut"));
        }

        var docBundled = new AddonListReader().Read(_install.AddonListPath);
        Assert.True(docBundled.Find("_02_l4d2mods_bundle_01.vpk")?.Enabled == true);
        Assert.True(docBundled.Find(@"workshop\9001.vpk")?.Enabled == false);
        Assert.True(docBundled.Find(@"workshop\9002.vpk")?.Enabled == false);
        Assert.True(docBundled.Find(@"workshop\9003.vpk")?.Enabled == true);

        // 一键拆包还原
        var unbundled = bundler.RemoveBundles(_install, requireGameStopped: false);
        Assert.True(unbundled.Success, unbundled.Error);
        Assert.False(File.Exists(bundlePath));
        var docRestored = new AddonListReader().Read(_install.AddonListPath);
        Assert.True(docRestored.Find(@"workshop\9001.vpk")?.Enabled == true);
        Assert.True(docRestored.Find(@"workshop\9002.vpk")?.Enabled == true);
    }

    [Fact]
    public void Goal3_BatchOverride_and_AddonList_reorder_work_atomically()
    {
        var modA = Path.Combine(_install.WorkshopAddonsRoot, "6001.vpk");
        var modB = Path.Combine(_install.WorkshopAddonsRoot, "6002.vpk");
        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/a.vtf"] = Encoding.UTF8.GetBytes("A1"),
            ["sound/b.wav"] = Encoding.UTF8.GetBytes("A2"),
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/a.vtf"] = Encoding.UTF8.GetBytes("B1"),
            ["sound/b.wav"] = Encoding.UTF8.GetBytes("B2"),
        });
        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\6001.vpk\"\t\t\"1\"\r\n\t\"workshop\\6002.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var svc = new ConflictOverrideService(Path.Combine(_root, "ovr.json"), _root);
        var p1 = svc.BuildPreview("materials/a.vtf", "workshop:6001", modA, "ModA", new[] { "ModB" });
        var p2 = svc.BuildPreview("sound/b.wav", "workshop:6002", modB, "ModB", new[] { "ModA" });

        var batch = svc.ApplyOverridesBatch(_install, new[] { p1, p2 }, requireGameStopped: false);
        Assert.True(batch.Success, batch.Error);
        Assert.Equal(2, batch.ActiveRuleCount);
        Assert.Equal(2, batch.TotalBundledFiles);

        // 重排 addonlist.txt：把 6002 移到 6001 前面
        var doc = new AddonListReader().Read(_install.AddonListPath);
        var reordered = new AddonListEditor().ComputeReorder(doc, new[] { @"workshop\6002.vpk", @"workshop\6001.vpk" });
        Assert.True(reordered.Changed);
        var tmpList = Path.Combine(_root, "reordered_addonlist.txt");
        File.WriteAllBytes(tmpList, reordered.Bytes);
        var parsed = new AddonListReader().Read(tmpList);
        Assert.Equal(@"workshop\6002.vpk", parsed.Entries[0].Key);
        Assert.Equal(@"workshop\6001.vpk", parsed.Entries[1].Key);

        // 置顶托管补丁
        Assert.True(svc.PromoteManagedPatchesToTop(_install, out var err, requireGameStopped: false), err);
        var finalDoc = new AddonListReader().Read(_install.AddonListPath);
        Assert.Equal(ConflictOverrideService.PatchFileName, finalDoc.Entries[0].Key);
    }

    private sealed class MockCollectionHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class MockSubscribeUgcClient : ISteamUgcClient
    {
        public List<ulong> Subscribed { get; } = new();
        public bool TryInit(uint appId, out string? error) { error = null; return true; }
        public ulong? GetCurrentUserSteamId64() => 76561198000000001UL;
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        public Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct)
        {
            Subscribed.Add(workshopId);
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        }
        public uint GetItemState(ulong workshopId) => 0;
        public void PumpCallbacks() { }
        public void Shutdown() { }
    }

    [Fact]
    public async Task Goal4_ShareCode_CollectionImport_BatchSubscribe_and_LocalProxyInstall_work_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1) ShareCodeCodec 往返
        var payload = new ShareCodePayload
        {
            Name = "周五战役开黑",
            WorkshopIds = new[] { "111111", "222222" },
            LoadOrder = new[] { "workshop:222222", "workshop:111111" },
            Overrides = new[]
            {
                new ModPackOverrideRule { ConflictPaths = new[] { "materials/hud/a.vtf" }, WinnerKey = "workshop:222222", WinnerTitle = "Mod2" },
            },
        };
        var code = ShareCodeCodec.Encode(payload);
        Assert.StartsWith(ShareCodeCodec.Prefix, code);
        Assert.True(ShareCodeCodec.TryDecode($"好友分享：\n{code}\n", out var decoded, out var err), err);
        Assert.Equal("周五战役开黑", decoded!.Name);
        Assert.Equal(new[] { "111111", "222222" }, decoded.WorkshopIds);
        Assert.Single(decoded.Overrides!);

        // 2) Steam 合集 URL 解析
        Assert.Equal("31415926", WorkshopMetadataClient.TryExtractCollectionId("https://steamcommunity.com/sharedfiles/filedetails/?id=31415926&searchtext=coop"));
        const string colJson = """
            {"response":{"collectiondetails":[{"publishedfileid":"31415926","result":1,"children":[{"publishedfileid":"111111"},{"publishedfileid":"222222"}]}]}}
            """;
        using var http = new HttpClient(new MockCollectionHandler(colJson));
        var col = await new WorkshopMetadataClient(Path.Combine(_root, "meta.json"))
            .FetchCollectionAsync("https://steamcommunity.com/sharedfiles/filedetails/?id=31415926", http, ct);
        Assert.True(col.Success, col.Error);
        Assert.Equal(new[] { "111111", "222222" }, col.ChildWorkshopIds);

        // 3) Steamworks 批量订阅
        var mockUgc = new MockSubscribeUgcClient();
        var subRes = await new SteamWorkshopUnsubscriber(mockUgc, workRoot: _root)
            .SubscribeBatchAsync(new[] { "111111", "222222" }, requireGameStopped: false, ct: ct);
        Assert.True(subRes.Success, subRes.Error);
        Assert.Equal(2, subRes.SubscribedCount);
        Assert.Equal(new ulong[] { 111111, 222222 }, mockUgc.Subscribed);

        // 4) 联机包免订阅本地即玩（installWorkshopAsLocalProxy: true -> addons\_share_<id>.vpk）
        var srcPack = Path.Combine(_root, "friend.l4d2pack");
        var friendVpk = Path.Combine(_install.WorkshopAddonsRoot, "555555.vpk");
        VpkPatchWriter.WriteVpk1(friendVpk, new Dictionary<string, byte[]> { ["materials/f.vtf"] = Encoding.UTF8.GetBytes("FRIEND") });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\555555.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));
        var exp = new ModPackExporter().Export(_install, srcPack, "FriendPack", withFiles: true);
        Assert.True(exp.Success, exp.Error);

        // 模拟另一台未装该 MOD 的好友机器
        var friendRoot = Path.Combine(_root, "FriendMachine");
        var friendGameData = Path.Combine(friendRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(friendGameData, "addons", "workshop"));
        var friendInstall = new GameInstallation
        {
            SteamLibraryRoot = friendRoot,
            InstallRoot = friendRoot,
            GameDataRoot = friendGameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };
        File.WriteAllText(friendInstall.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));

        var installRes = new ModPackInstaller(Path.Combine(_root, "friend-work")).Install(
            srcPack,
            friendInstall,
            commit: true,
            requireGameStopped: false,
            cancellationToken: ct,
            installWorkshopAsLocalProxy: true);
        Assert.True(installRes.Success, installRes.Error);
        Assert.True(File.Exists(Path.Combine(friendInstall.AddonsRoot, "_share_555555.vpk")));
        Assert.True(new AddonListReader().Read(friendInstall.AddonListPath).Find("_share_555555.vpk")?.Enabled == true);
    }

    // ==================== ROUND 2 EXTERNAL REVIEW REGRESSION TESTS (R-01..R-07 + #5) ====================

    [Fact]
    public void R01_VpkBundle_and_LocalStaging_rollback_addonlist_and_files_when_manifest_write_fails()
    {
        var m1 = Path.Combine(_install.WorkshopAddonsRoot, "1001.vpk");
        var m2 = Path.Combine(_install.WorkshopAddonsRoot, "1002.vpk");
        VpkPatchWriter.WriteVpk1(m1, new Dictionary<string, byte[]> { ["materials/r01/a.vtf"] = Encoding.UTF8.GetBytes("A") });
        VpkPatchWriter.WriteVpk1(m2, new Dictionary<string, byte[]> { ["materials/r01/b.vtf"] = Encoding.UTF8.GetBytes("B") });

        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\1001.vpk\"\t\t\"1\"\r\n\t\"workshop\\1002.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));
        var origAddonListBytes = File.ReadAllBytes(_install.AddonListPath);

        // 1a) VpkBundleService：清单路径被目录占用
        var bundleWork1 = Path.Combine(_root, "r01-b1");
        var bundler1 = new VpkBundleService(bundleWork1);
        Directory.CreateDirectory(bundler1.ResolveManifestPath(_install));
        var bDirFail = bundler1.BuildBundles(_install, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(bDirFail.Success);
        Assert.Equal(origAddonListBytes, File.ReadAllBytes(_install.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_install.AddonsRoot, "_02_l4d2mods_bundle_*.vpk"));

        // 1b) VpkBundleService：提交 addonlist.txt 之后注入清单写入异常，必须通过 journal 字节级回滚
        var bundleWork2 = Path.Combine(_root, "r01-b2");
        var bundler2 = new VpkBundleService(bundleWork2);
        var bInjectFail = bundler2.BuildBundlesInternal(
            _install,
            requireGameStopped: false,
            VpkBundleService.DefaultMaxSingleSourceBytes,
            VpkBundleService.DefaultMaxChunkBytes,
            beforeSaveManifest: () => throw new IOException("simulated manifest save crash"),
            cancellationToken: CancellationToken.None);
        Assert.False(bInjectFail.Success);
        Assert.Equal(origAddonListBytes, File.ReadAllBytes(_install.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_install.AddonsRoot, "_02_l4d2mods_bundle_*.vpk"));

        // 2a) LocalStagingService：首次开启且清单路径被目录占用
        var stageWork1 = Path.Combine(_root, "r01-s1");
        var staging1 = new LocalStagingService(stageWork1);
        Directory.CreateDirectory(staging1.ResolveManifestPath(_install));
        var sDirFail = staging1.EnableAndSync(_install, requireGameStopped: false);
        Assert.False(sDirFail.Success);
        Assert.Equal(origAddonListBytes, File.ReadAllBytes(_install.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_install.AddonsRoot, "_lm_*.vpk"));

        // 2b) LocalStagingService：首次开启提交 addonlist.txt 后注入清单写入异常
        var stageWork2 = Path.Combine(_root, "r01-s2");
        var staging2 = new LocalStagingService(stageWork2);
        var sInjectFail = staging2.EnableAndSyncInternal(
            _install,
            requireGameStopped: false,
            beforeSaveManifest: () => throw new IOException("simulated staging manifest crash"));
        Assert.False(sInjectFail.Success);
        Assert.Equal(origAddonListBytes, File.ReadAllBytes(_install.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_install.AddonsRoot, "_lm_*.vpk"));

        // 2c) LocalStagingService：已有清单更新同步阶段注入清单写入异常 -> 回滚 addonlist、删新增代理、还原被覆盖旧代理
        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\1001.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));
        Assert.True(staging2.EnableAndSync(_install, requireGameStopped: false).Success);
        var staged1001 = Path.Combine(_install.AddonsRoot, "_lm_1001.vpk");
        var oldStagedBytes = File.ReadAllBytes(staged1001);

        // 模拟工坊更新 1001.vpk 且新启用 1002.vpk
        VpkPatchWriter.WriteVpk1(m1, new Dictionary<string, byte[]> { ["materials/r01/a.vtf"] = Encoding.UTF8.GetBytes("A-UPDATED-V2") });
        var docPreUpdate = new AddonListReader().Read(_install.AddonListPath);
        var add1002 = new AddonListEditor().Compute(docPreUpdate, new Dictionary<string, bool> { [@"workshop\1002.vpk"] = true });
        Assert.True(new AddonListApplier(stageWork2).Apply(_install, add1002, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken).Success);
        var preUpdateAddonListBytes = File.ReadAllBytes(_install.AddonListPath);

        var sUpdateFail = staging2.EnableAndSyncInternal(
            _install,
            requireGameStopped: false,
            beforeSaveManifest: () => throw new IOException("simulated update manifest crash"));
        Assert.False(sUpdateFail.Success);
        Assert.Equal(preUpdateAddonListBytes, File.ReadAllBytes(_install.AddonListPath));
        Assert.False(File.Exists(Path.Combine(_install.AddonsRoot, "_lm_1002.vpk")));
        Assert.Equal(oldStagedBytes, File.ReadAllBytes(staged1001));
    }

    [Fact]
    public void R02_LocalStaging_and_VpkBundle_all_ordering_combinations_and_profile_identity_preserve_all_mods()
    {
        var ws1 = Path.Combine(_install.WorkshopAddonsRoot, "3001.vpk");
        var ws2 = Path.Combine(_install.WorkshopAddonsRoot, "3002.vpk");
        var wsScript = Path.Combine(_install.WorkshopAddonsRoot, "3003.vpk");
        var loc1 = Path.Combine(_install.AddonsRoot, "local_cos1.vpk");
        var loc2 = Path.Combine(_install.AddonsRoot, "local_cos2.vpk");

        VpkPatchWriter.WriteVpk1(ws1, new Dictionary<string, byte[]> { ["materials/r02/w1.vtf"] = Encoding.UTF8.GetBytes("W1") });
        VpkPatchWriter.WriteVpk1(ws2, new Dictionary<string, byte[]> { ["materials/r02/w2.vtf"] = Encoding.UTF8.GetBytes("W2") });
        VpkPatchWriter.WriteVpk1(wsScript, new Dictionary<string, byte[]> { ["scripts/vscripts/r02.nut"] = Encoding.UTF8.GetBytes("print(1)") });
        VpkPatchWriter.WriteVpk1(loc1, new Dictionary<string, byte[]> { ["materials/r02/l1.vtf"] = Encoding.UTF8.GetBytes("L1") });
        VpkPatchWriter.WriteVpk1(loc2, new Dictionary<string, byte[]> { ["materials/r02/l2.vtf"] = Encoding.UTF8.GetBytes("L2") });

        void ResetAddonList() => File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n" +
            "\t\"workshop\\3001.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\3002.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\3003.vpk\"\t\t\"1\"\r\n" +
            "\t\"local_cos1.vpk\"\t\t\"1\"\r\n" +
            "\t\"local_cos2.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        void AssertAllFiveRestored()
        {
            var doc = new AddonListReader().Read(_install.AddonListPath);
            Assert.True(doc.Find(@"workshop\3001.vpk")?.Enabled == true);
            Assert.True(doc.Find(@"workshop\3002.vpk")?.Enabled == true);
            Assert.True(doc.Find(@"workshop\3003.vpk")?.Enabled == true);
            Assert.True(doc.Find("local_cos1.vpk")?.Enabled == true);
            Assert.True(doc.Find("local_cos2.vpk")?.Enabled == true);
        }

        var staging = new LocalStagingService(_root);
        var bundler = new VpkBundleService(_root);

        // 顺序 1：开代理 -> 合包（跳过 _lm_，仅合 local_cos1+local_cos2）-> 关代理 -> 拆包
        ResetAddonList();
        Assert.True(staging.EnableAndSync(_install, false).Success);
        var b1 = bundler.BuildBundles(_install, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(b1.Success, b1.Error);
        Assert.Equal(2, b1.ConsolidatedModCount);
        Assert.True(staging.DisableAndRestore(_install, false).Success);
        Assert.True(bundler.RemoveBundles(_install, false).Success);
        AssertAllFiveRestored();

        // 顺序 2：开代理 -> 合包 -> 拆包 -> 关代理
        ResetAddonList();
        Assert.True(staging.EnableAndSync(_install, false).Success);
        Assert.True(bundler.BuildBundles(_install, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        Assert.True(bundler.RemoveBundles(_install, false).Success);
        Assert.True(staging.DisableAndRestore(_install, false).Success);
        AssertAllFiveRestored();

        // 顺序 3：合包（合 3001+3002+loc1+loc2，跳过 3003 脚本）-> 开代理（仅代理 3003）-> 关代理 -> 拆包
        ResetAddonList();
        Assert.True(bundler.BuildBundles(_install, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        var s3 = staging.EnableAndSync(_install, false);
        Assert.True(s3.Success, s3.Error);
        Assert.Equal(1, s3.StagedCount);
        Assert.True(staging.DisableAndRestore(_install, false).Success);
        Assert.True(bundler.RemoveBundles(_install, false).Success);
        AssertAllFiveRestored();

        // 顺序 4：合包 -> 开代理 -> 拆包 -> 关代理
        ResetAddonList();
        Assert.True(bundler.BuildBundles(_install, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        Assert.True(staging.EnableAndSync(_install, false).Success);
        Assert.True(bundler.RemoveBundles(_install, false).Success);
        Assert.True(staging.DisableAndRestore(_install, false).Success);
        AssertAllFiveRestored();

        // 顺序 5（扫描与方案身份一致性）：代理开启期间扫描 _lm_3001 挂载 WorkshopId="3001"，且方案解算不双开、关代理后不静默停用
        ResetAddonList();
        Assert.True(staging.EnableAndSync(_install, false).Success);
        var scan = new ModScanner().Scan(_install, cancellationToken: TestContext.Current.CancellationToken);
        var stagedMod = Assert.Single(scan.Mods, m => string.Equals(m.AddonListKey, "_lm_3001.vpk", StringComparison.OrdinalIgnoreCase));
        var rawWsMod = Assert.Single(scan.Mods, m => string.Equals(m.AddonListKey, @"workshop\3001.vpk", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("3001", stagedMod.WorkshopId);
        Assert.NotEqual(stagedMod.StableKey, rawWsMod.StableKey);

        var profileSavedBeforeStaging = new Dictionary<string, bool> { [@"workshop\3001.vpk"] = true };
        var normBefore = L4D2Mods.Infrastructure.Profiles.ProfileStateResolver.NormalizeStates(profileSavedBeforeStaging);
        var activeStaged = new HashSet<string>(StringComparer.Ordinal) { "3001" };
        Assert.True(L4D2Mods.Infrastructure.Profiles.ProfileStateResolver.ResolveDesired(normBefore, "_lm_3001.vpk", activeStaged));
        Assert.False(L4D2Mods.Infrastructure.Profiles.ProfileStateResolver.ResolveDesired(normBefore, @"workshop\3001.vpk", activeStaged));

        var legacyProfileSavedDuringStaging = new Dictionary<string, bool>
        {
            ["_lm_3001.vpk"] = true,
            [@"workshop\3001.vpk"] = false,
        };
        var normLegacy = L4D2Mods.Infrastructure.Profiles.ProfileStateResolver.NormalizeStates(legacyProfileSavedDuringStaging);
        Assert.True(L4D2Mods.Infrastructure.Profiles.ProfileStateResolver.ResolveDesired(normLegacy, @"workshop\3001.vpk"));

        Assert.True(staging.DisableAndRestore(_install, false).Success);

        // 历史损坏清单兜底：若旧版合包清单记录了已删除的 _lm_3001.vpk，RemoveBundles 自动恢复 workshop\3001.vpk
        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\3001.vpk\"\t\t\"0\"\r\n\t\"_02_l4d2mods_bundle_01.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));
        File.WriteAllText(
            bundler.ResolveManifestPath(_install),
            """{"schemaVersion":1,"bundleFileNames":["_02_l4d2mods_bundle_01.vpk"],"bundledSourceAddonKeys":["_lm_3001.vpk"]}""",
            new UTF8Encoding(false));
        var legacyRestore = bundler.RemoveBundles(_install, false);
        Assert.True(legacyRestore.Success, legacyRestore.Error);
        Assert.Equal(1, legacyRestore.ConsolidatedModCount);
        Assert.True(new AddonListReader().Read(_install.AddonListPath).Find(@"workshop\3001.vpk")?.Enabled == true);
    }

    [Fact]
    public void R03_VpkBundle_preserves_priority_by_excluding_candidates_overlapping_unbundled_mods()
    {
        // A（高优先级纯外观，与未合包脚本包 B 共享 shared.vtf，且与 C 共享 chain.vtf）
        // B（含 scripts 的未合包 MOD，共享 shared.vtf）
        // C（与 A 共享 chain.vtf —— 传递碰撞也必须被排除！）
        // D、E（与 A/B/C 完全路径不相交的纯外观包 —— 可安全合包）
        var modA = Path.Combine(_install.WorkshopAddonsRoot, "5001.vpk");
        var modB = Path.Combine(_install.WorkshopAddonsRoot, "5002.vpk");
        var modC = Path.Combine(_install.WorkshopAddonsRoot, "5003.vpk");
        var modD = Path.Combine(_install.WorkshopAddonsRoot, "5004.vpk");
        var modE = Path.Combine(_install.WorkshopAddonsRoot, "5005.vpk");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/shared.vtf"] = Encoding.UTF8.GetBytes("SHARED-FROM-A"),
            ["materials/chain.vtf"] = Encoding.UTF8.GetBytes("CHAIN-FROM-A"),
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["scripts/vscripts/b_logic.nut"] = Encoding.UTF8.GetBytes("print(\"B\")"),
            ["materials/shared.vtf"] = Encoding.UTF8.GetBytes("SHARED-FROM-B"),
        });
        VpkPatchWriter.WriteVpk1(modC, new Dictionary<string, byte[]>
        {
            ["materials/chain.vtf"] = Encoding.UTF8.GetBytes("CHAIN-FROM-C"),
        });
        VpkPatchWriter.WriteVpk1(modD, new Dictionary<string, byte[]> { ["materials/disjoint_d.vtf"] = Encoding.UTF8.GetBytes("D") });
        VpkPatchWriter.WriteVpk1(modE, new Dictionary<string, byte[]> { ["materials/disjoint_e.vtf"] = Encoding.UTF8.GetBytes("E") });

        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n" +
            "\t\"workshop\\5001.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\5002.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\5003.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\5004.vpk\"\t\t\"1\"\r\n" +
            "\t\"workshop\\5005.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var bundler = new VpkBundleService(_root);
        var built = bundler.BuildBundles(_install, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(built.Success, built.Error);
        Assert.Equal(2, built.ConsolidatedModCount); // 仅合并 D 与 E

        var doc = new AddonListReader().Read(_install.AddonListPath);
        Assert.True(doc.Find(@"workshop\5001.vpk")?.Enabled == true);
        Assert.True(doc.Find(@"workshop\5002.vpk")?.Enabled == true);
        Assert.True(doc.Find(@"workshop\5003.vpk")?.Enabled == true);
        Assert.True(doc.Find(@"workshop\5004.vpk")?.Enabled == false);
        Assert.True(doc.Find(@"workshop\5005.vpk")?.Enabled == false);
        Assert.True(doc.Find("_02_l4d2mods_bundle_01.vpk")?.Enabled == true);

        // 验证 A 仍严格排在 B 之前，C 仍严格排在 A 之后
        var idxA = doc.Entries.ToList().FindIndex(e => e.NormalizedKey == "workshop/5001.vpk");
        var idxB = doc.Entries.ToList().FindIndex(e => e.NormalizedKey == "workshop/5002.vpk");
        var idxC = doc.Entries.ToList().FindIndex(e => e.NormalizedKey == "workshop/5003.vpk");
        Assert.True(idxA >= 0 && idxA < idxB && idxB < idxC);

        // 验证合包里不含 shared.vtf 与 chain.vtf，只含 disjoint_d / disjoint_e
        var bundlePath = Path.Combine(_install.AddonsRoot, "_02_l4d2mods_bundle_01.vpk");
        using (var pkg = Package.Open(bundlePath, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Null(pkg.FindEntry("materials/shared.vtf"));
            Assert.Null(pkg.FindEntry("materials/chain.vtf"));
            Assert.NotNull(pkg.FindEntry("materials/disjoint_d.vtf"));
            Assert.NotNull(pkg.FindEntry("materials/disjoint_e.vtf"));
        }
    }

    [Fact]
    public void R04_ConflictOverride_rejects_differing_shared_dependency_and_deduplicates_identical_bytes()
    {
        var modA = Path.Combine(_install.WorkshopAddonsRoot, "6101.vpk");
        var modB = Path.Combine(_install.WorkshopAddonsRoot, "6102.vpk");

        VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
        {
            ["materials/group_a.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared\"\n}\n"),
            ["materials/group_b.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared\"\n}\n"),
            ["materials/shared.vtf"] = Encoding.UTF8.GetBytes("SHARED-FROM-A"),
            ["sound/clean.wav"] = Encoding.UTF8.GetBytes("CLEAN-WAV-A"),
        });
        VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
        {
            ["materials/group_a.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared\"\n}\n"),
            ["materials/group_b.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared\"\n}\n"),
            ["materials/shared.vtf"] = Encoding.UTF8.GetBytes("SHARED-FROM-B-DIFFERENT"),
            ["sound/clean.wav"] = Encoding.UTF8.GetBytes("CLEAN-WAV-B"),
        });
        File.WriteAllText(
            _install.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\6101.vpk\"\t\t\"1\"\r\n\t\"workshop\\6102.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var svc = new ConflictOverrideService(Path.Combine(_root, "r04-ovr.json"), _root);
        var pA = svc.BuildPreview("materials/group_a.vmt", "workshop:6101", modA, "ModA", new[] { "ModB" });
        var pB = svc.BuildPreview("materials/group_b.vmt", "workshop:6102", modB, "ModB", new[] { "ModA" });
        var pClean = svc.BuildPreview("sound/clean.wav", "workshop:6101", modA, "ModA", new[] { "ModB" });

        // 1) 纯共享依赖冲突批次 -> 必须失败且绝不落盘混合补丁
        var pureConflict = svc.ApplyOverridesBatch(_install, new[] { pA, pB }, requireGameStopped: false);
        Assert.False(pureConflict.Success);
        Assert.Contains("共享依赖冲突", pureConflict.Error);
        Assert.Contains("materials/shared.vtf", pureConflict.Error);
        Assert.False(File.Exists(Path.Combine(_install.AddonsRoot, ConflictOverrideService.PatchFileName)));

        // 2) 含干净项 + 冲突项的混合批次 -> 跳过冲突组并显式告警，仅应用干净项
        var mixedBatch = svc.ApplyOverridesBatch(_install, new[] { pA, pB, pClean }, requireGameStopped: false);
        Assert.True(mixedBatch.Success, mixedBatch.Error);
        Assert.Equal(1, mixedBatch.ActiveRuleCount);
        Assert.Single(mixedBatch.Warnings);
        Assert.Contains("materials/shared.vtf", mixedBatch.Warnings[0]);
        using (var pkg = Package.Open(Path.Combine(_install.AddonsRoot, ConflictOverrideService.PatchFileName), StringComparison.OrdinalIgnoreCase))
        {
            Assert.NotNull(pkg.FindEntry("sound/clean.wav"));
            Assert.Null(pkg.FindEntry("materials/shared.vtf"));
        }

        // 3) 逐条应用也拦截共享依赖字节冲突
        Assert.True(svc.ApplyOverride(_install, pA, requireGameStopped: false).Success);
        var secondConflict = svc.ApplyOverride(_install, pB, requireGameStopped: false);
        Assert.False(secondConflict.Success);
        Assert.Contains("共享依赖冲突", secondConflict.Error);

        // 4) 字节完全相同的共享依赖 -> 允许安全去重，零告警
        Assert.True(svc.ClearAllOverrides(_install, requireGameStopped: false).Success);
        var modBSame = Path.Combine(_install.WorkshopAddonsRoot, "6103.vpk");
        VpkPatchWriter.WriteVpk1(modBSame, new Dictionary<string, byte[]>
        {
            ["materials/group_b.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared\"\n}\n"),
            ["materials/shared.vtf"] = Encoding.UTF8.GetBytes("SHARED-FROM-A"),
        });
        var pBSame = svc.BuildPreview("materials/group_b.vmt", "workshop:6103", modBSame, "ModBSame", new[] { "ModA" });
        var sameRes = svc.ApplyOverridesBatch(_install, new[] { pA, pBSame }, requireGameStopped: false);
        Assert.True(sameRes.Success, sameRes.Error);
        Assert.Equal(2, sameRes.ActiveRuleCount);
        Assert.Equal(3, sameRes.TotalBundledFiles);
        Assert.Empty(sameRes.Warnings);
    }

    [Fact]
    public void R05_VmtFix_skips_standalone_non_map_world_retexture_pack_with_phong()
    {
        // 不含 .bsp、不含 .mdl、不在 materials/models/ 的独立世界墙面重贴图包（合法 LightmappedGeneric + $phong）
        var worldRetexVpk = Path.Combine(_install.WorkshopAddonsRoot, "7101.vpk");
        VpkPatchWriter.WriteVpk1(worldRetexVpk, new Dictionary<string, byte[]>
        {
            ["materials/retexture/brick_wall.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t\"$basetexture\" \"retexture/brick_wall\"\n\t\"$phong\" \"1\"\n}\n"),
            ["materials/retexture/brick_wall.vtf"] = Encoding.UTF8.GetBytes("VTF-WALL"),
        });

        // 含 .mdl 的真实模型包（非 materials/models/ 目录错用 LightmappedGeneric + $phong）仍应被检出
        var mdlPackVpk = Path.Combine(_install.WorkshopAddonsRoot, "7102.vpk");
        VpkPatchWriter.WriteVpk1(mdlPackVpk, new Dictionary<string, byte[]>
        {
            ["models/custom/hero.mdl"] = Encoding.UTF8.GetBytes("IDST"),
            ["materials/custom/hero_coat.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t\"$basetexture\" \"custom/hero_coat\"\n\t\"$phong\" \"1\"\n}\n"),
        });

        var svc = new SafehousePluginService(_root);
        Assert.Empty(svc.ScanBrokenModelVmts(new[] { worldRetexVpk }));
        var mdlBroken = svc.ScanBrokenModelVmts(new[] { mdlPackVpk });
        Assert.Single(mdlBroken);
        Assert.Equal("materials/custom/hero_coat.vmt", mdlBroken[0].EntryPath);
    }

    [Fact]
    public void R07_ShareCodeCodec_and_ModPackInspector_enforce_symmetric_limits_and_v2_validation()
    {
        // 1) 超长名称（220,000 字符）编码端直接拒绝，不再生成无法自解的短码
        Assert.Throws<InvalidOperationException>(() => ShareCodeCodec.Encode(new ShareCodePayload
        {
            Name = new string('A', 220_000),
            WorkshopIds = new[] { "10001" },
        }));

        // 2) 超出 ID 数量上限（> 500）
        Assert.Throws<InvalidOperationException>(() => ShareCodeCodec.Encode(new ShareCodePayload
        {
            Name = "TooManyIds",
            WorkshopIds = Enumerable.Range(1, ShareCodeCodec.MaxWorkshopIdCount + 1).Select(i => i.ToString()).ToList(),
        }));

        // 3) 覆盖规则包含路径穿越 / 非法胜出方键
        Assert.Throws<InvalidOperationException>(() => ShareCodeCodec.Encode(new ShareCodePayload
        {
            Name = "BadPath",
            WorkshopIds = new[] { "10001" },
            Overrides = new[]
            {
                new ModPackOverrideRule { ConflictPaths = new[] { "../escape.vtf" }, WinnerKey = "workshop:10001" },
            },
        }));
        Assert.Throws<InvalidOperationException>(() => ShareCodeCodec.Encode(new ShareCodePayload
        {
            Name = "UnknownWinner",
            WorkshopIds = new[] { "10001" },
            Overrides = new[]
            {
                new ModPackOverrideRule { ConflictPaths = new[] { "materials/ok.vtf" }, WinnerKey = "workshop:99999" },
            },
        }));

        // 4) 手工构造绕过 Encode 的畸形分享码 -> TryDecode 整包拒绝
        string CraftRawCode(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(bytes, 0, bytes.Length);
            }

            return ShareCodeCodec.Prefix + Convert.ToBase64String(ms.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        var badPathCode = CraftRawCode("""{"v":1,"name":"x","workshopIds":["10001"],"overrides":[{"conflictPaths":["../../evil.vtf"],"winnerKey":"workshop:10001"}]}""");
        Assert.False(ShareCodeCodec.TryDecode(badPathCode, out _, out var pathErr));
        Assert.NotNull(pathErr);

        var badIdCode = CraftRawCode("""{"v":1,"name":"x","workshopIds":["not_a_number"]}""");
        Assert.False(ShareCodeCodec.TryDecode(badIdCode, out _, out _));

        // 5) ModPackInspector 拦截超限/非法/悬空 v2 loadOrder 与 overrideRules
        var badManifestPath = Path.Combine(_root, "bad-v2.l4d2mods.json");
        var badManifestJson = """
            {
              "schemaVersion": 2,
              "packId": "test-bad-v2",
              "name": "Bad V2",
              "items": [
                {
                  "key": "workshop:10001",
                  "workshopId": "10001",
                  "source": "workshop",
                  "title": "A",
                  "enabled": true,
                  "scope": "review",
                  "evidence": "unknown",
                  "versionState": "unknown",
                  "members": [{ "name": "10001.vpk", "role": "vpk", "sha256": "", "bytes": 10 }]
                }
              ],
              "loadOrder": ["workshop:10001", "workshop:missing"],
              "overrideRules": [
                { "conflictPaths": ["../evil.vtf"], "winnerKey": "workshop:10001" },
                { "conflictPaths": ["materials/a.vtf"], "winnerKey": "workshop:missing" }
              ]
            }
            """;
        File.WriteAllText(badManifestPath, badManifestJson, new UTF8Encoding(false));
        var inspection = new ModPackInspector().Inspect(badManifestPath);
        Assert.False(inspection.Ok);
        Assert.Contains(inspection.Issues, i => i.Code == "load-order-unknown-key" && i.Severity == "error");
        Assert.Contains(inspection.Issues, i => i.Code == "override-path-invalid" && i.Severity == "error");
        Assert.Contains(inspection.Issues, i => i.Code == "override-winner-missing" && i.Severity == "error");
    }

    [Fact]
    public void Section4_5_ModPackInstaller_4item_fault_injection_rolls_back_all_files_on_item4_tampered_sha_or_maxBytes()
    {
        // 在源安装目录创建 4 个独立本地 VPK 并导出为 .l4d2pack
        var keys = new List<string>();
        var listLines = new StringBuilder("\"AddonList\"\r\n{\r\n");
        for (var i = 1; i <= 4; i++)
        {
            var name = $"pack_item_{i}.vpk";
            var path = Path.Combine(_install.AddonsRoot, name);
            VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]>
            {
                [$"materials/p4/item_{i}.vtf"] = Encoding.UTF8.GetBytes(new string((char)('A' + i), 4096)),
            });
            listLines.Append($"\t\"{name}\"\t\t\"1\"\r\n");
            keys.Add(name);
        }
        listLines.Append("}\r\n");
        File.WriteAllText(_install.AddonListPath, listLines.ToString(), new UTF8Encoding(false));

        var goodPack = Path.Combine(_root, "four-items.l4d2pack");
        var exp = new ModPackExporter().Export(_install, goodPack, "FourItems", withFiles: true);
        Assert.True(exp.Success, exp.Error);
        Assert.Equal(4, exp.ItemCount);

        // 创建干净接收端安装目录
        var recvRoot = Path.Combine(_root, "RecvMachine");
        var recvGame = Path.Combine(recvRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(recvGame, "addons", "workshop"));
        var recvInstall = new GameInstallation
        {
            SteamLibraryRoot = recvRoot,
            InstallRoot = recvRoot,
            GameDataRoot = recvGame,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };
        File.WriteAllText(recvInstall.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));
        var recvOrigAddonList = File.ReadAllBytes(recvInstall.AddonListPath);

        // 故障注入 1：篡改 ZIP 中第 4 项载荷字节，使前 3 项校验通过、第 4 项 SHA-256 失败
        var tamperedPack = Path.Combine(_root, "four-items-tampered.l4d2pack");
        File.Copy(goodPack, tamperedPack);
        var inspectedGood = new ModPackInspector().Inspect(goodPack);
        var item4Payload = inspectedGood.Manifest!.Items.Single(x => x.Members[0].Name == "pack_item_4.vpk").Members[0].Payload!;
        using (var zip = System.IO.Compression.ZipFile.Open(tamperedPack, System.IO.Compression.ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry(item4Payload)!;
            byte[] orig;
            using (var s = entry.Open())
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                orig = ms.ToArray();
            }

            orig[^1] ^= 0xFF;
            entry.Delete();
            var replacement = zip.CreateEntry(item4Payload);
            using var ws = replacement.Open();
            ws.Write(orig, 0, orig.Length);
        }

        var installer = new ModPackInstaller(Path.Combine(_root, "recv-work"));
        var resTampered = installer.Install(tamperedPack, recvInstall, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(resTampered.Success);
        Assert.Empty(Directory.EnumerateFiles(recvInstall.AddonsRoot, "*.vpk"));
        Assert.Equal(recvOrigAddonList, File.ReadAllBytes(recvInstall.AddonListPath));

        // 故障注入 2：前 3 项放得下、第 4 项超过全局 maxBytes 上限 -> 全部清理，配置不变
        var threeItemsBytes = inspectedGood.Manifest!.Items
            .Where(x => x.Members[0].Name != "pack_item_4.vpk")
            .Sum(x => x.Members[0].Bytes);
        var resCap = installer.Install(goodPack, recvInstall, commit: true, maxBytes: threeItemsBytes + 16, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(resCap.Success);
        Assert.Empty(Directory.EnumerateFiles(recvInstall.AddonsRoot, "*.vpk"));
        Assert.Equal(recvOrigAddonList, File.ReadAllBytes(recvInstall.AddonListPath));
    }

    [Fact]
    public void Cleanup_preserves_untracked_files_even_when_names_look_managed()
    {
        var proxy = Path.Combine(_install.AddonsRoot, "_lm_48271.vpk");
        var bundle = Path.Combine(_install.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "01.vpk");
        var jpg = Path.ChangeExtension(proxy, ".jpg");
        foreach (var file in new[] { proxy, bundle, jpg }) File.WriteAllText(file, "user");
        var before = File.ReadAllBytes(_install.AddonListPath);
        new LocalStagingService(_root).DisableAndRestore(_install, false);
        new VpkBundleService(_root).RemoveBundles(_install, false);
        foreach (var file in new[] { proxy, bundle, jpg }) Assert.Equal("user", File.ReadAllText(file));
        Assert.Equal(before, File.ReadAllBytes(_install.AddonListPath));
    }

    [Fact]
    public void Restore_never_deletes_last_local_copy_after_workshop_source_disappears()
    {
        var src = Path.Combine(_install.WorkshopAddonsRoot, "12345.vpk");
        var staged = Path.Combine(_install.AddonsRoot, "_lm_12345.vpk");
        VpkPatchWriter.WriteVpk1(src, new Dictionary<string, byte[]> { ["sound/test.wav"] = "abc"u8.ToArray() });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\n{\n\"workshop\\12345.vpk\" \"1\"\n}\n");
        var service = new LocalStagingService(_root);
        Assert.True(service.EnableAndSync(_install, false).Success);
        var before = File.ReadAllBytes(_install.AddonListPath);
        File.Delete(src);
        Assert.False(service.DisableAndRestore(_install, false).Success);
        Assert.True(File.Exists(staged));
        Assert.True(File.Exists(service.ResolveManifestPath(_install)));
        Assert.Equal(before, File.ReadAllBytes(_install.AddonListPath));
    }

    [Fact]
    public void Stage_does_not_adopt_or_overwrite_an_untracked_proxy()
    {
        var src = Path.Combine(_install.WorkshopAddonsRoot, "12345.vpk");
        var staged = Path.Combine(_install.AddonsRoot, "_lm_12345.vpk");
        VpkPatchWriter.WriteVpk1(src, new Dictionary<string, byte[]> { ["sound/test.wav"] = "abc"u8.ToArray() });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\n{\n\"workshop\\12345.vpk\" \"1\"\n}\n");
        File.WriteAllText(staged, "personal");
        var before = File.ReadAllBytes(_install.AddonListPath);
        Assert.False(new LocalStagingService(_root).EnableAndSync(_install, false).Success);
        Assert.Equal("personal", File.ReadAllText(staged));
        Assert.Equal(before, File.ReadAllBytes(_install.AddonListPath));
    }

    [Fact]
    public void Unbundle_requires_all_originals_and_keeps_manifest_for_retry()
    {
        var service = new VpkBundleService(_root);
        var a = Path.Combine(_install.AddonsRoot, "aa.vpk");
        var b = Path.Combine(_install.AddonsRoot, "bb.vpk");
        VpkPatchWriter.WriteVpk1(a, new Dictionary<string, byte[]> { ["sound/a.wav"] = "abc"u8.ToArray() });
        VpkPatchWriter.WriteVpk1(b, new Dictionary<string, byte[]> { ["sound/b.wav"] = "def"u8.ToArray() });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\n{\n\"aa.vpk\" \"1\"\n\"bb.vpk\" \"1\"\n}\n");
        var build = service.BuildBundles(_install, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(build.Success, build.Error);
        var before = File.ReadAllBytes(_install.AddonListPath);
        File.Move(b, b + ".bak");
        Assert.False(service.RemoveBundles(_install, false).Success);
        Assert.True(File.Exists(service.ResolveManifestPath(_install)));
        Assert.Equal(before, File.ReadAllBytes(_install.AddonListPath));
        File.Move(b + ".bak", b);
        Assert.True(service.RemoveBundles(_install, false).Success);
    }

    private sealed class SpaceProbe(long available) : L4D2Mods.Infrastructure.Persistence.IDiskSpaceProbe
    {
        public int Calls { get; private set; }
        public L4D2Mods.Infrastructure.Persistence.DiskSpaceQueryResult QueryAvailableSpace(string path)
        {
            Calls++;
            return new() { VolumeRoot = Path.GetPathRoot(path)!, Available = true, AvailableFreeBytes = available };
        }
    }

    [Theory]
    [InlineData(false, 0L)]
    [InlineData(true, 0L)]
    [InlineData(false, 17825792L)]
    [InlineData(true, 17825792L)]
    public void Audit5_large_writes_check_space_and_preserve_the_original_library(bool staging, long available)
    {
        var probe = new SpaceProbe(available);
        var linked = 0;
        foreach (var id in new[] { "9001", "9002" })
            VpkPatchWriter.WriteVpk1(Path.Combine(_install.WorkshopAddonsRoot, id + ".vpk"),
                new Dictionary<string, byte[]> { [$"materials/hud/a{id}.vtf"] = new byte[2 * 1024 * 1024] });
        File.WriteAllText(_install.AddonListPath, "\"AddonList\"\n{\n\"workshop\\9001.vpk\" \"1\"\n\"workshop\\9002.vpk\" \"1\"\n}\n");
        var before = File.ReadAllBytes(_install.AddonListPath);
        var originals = Directory.GetFiles(_install.AddonsRoot, "*", SearchOption.AllDirectories).Order().ToArray();
        var error = staging
            ? new LocalStagingService(_root, probe) { TryLink = (_, _) => { linked++; return false; } }
                .EnableAndSync(_install, false).Error
            : new VpkBundleService(_root, probe).BuildBundles(_install, false,
                cancellationToken: TestContext.Current.CancellationToken).Error;
        Assert.Contains("空间不足", error, StringComparison.Ordinal);
        Assert.True(probe.Calls > 0);
        Assert.Equal(staging && available > 0 ? 1 : 0, linked);
        Assert.Equal(before, File.ReadAllBytes(_install.AddonListPath));
        Assert.Equal(originals, Directory.GetFiles(_install.AddonsRoot, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Empty(Directory.GetFiles(_root, "*.prepare", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories));
    }
}
