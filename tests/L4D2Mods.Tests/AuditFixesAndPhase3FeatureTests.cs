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
        var scan = new ModScanner().Scan(_install);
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
        var built = bundler.BuildBundles(_install, requireGameStopped: false);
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
}
