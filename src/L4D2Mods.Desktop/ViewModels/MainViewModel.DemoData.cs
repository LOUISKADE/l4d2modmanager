using System.IO;
using System.IO.Compression;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Desktop.ViewModels;

/// <summary>
/// 隔离临时目录演示与 UI 冒烟数据生成器（仅 internal 供 L4D2Mods.Desktop.Tests 与后续性能基线使用）。
/// 绝不触碰真实 Steam 库、真实游戏目录、真实注册表或真实用户数据目录。
/// </summary>
public sealed partial class MainViewModel
{
    internal sealed class DemoWorkspaceScope : IDisposable
    {
        public required string RootDirectory { get; init; }
        public required string DataDirectory { get; init; }
        public required GameInstallation Installation { get; init; }
        public required IReadOnlyList<string> PreviewImagePaths { get; init; }

        public void Dispose()
        {
            if (Directory.Exists(RootDirectory))
            {
                try
                {
                    Directory.Delete(RootDirectory, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    private sealed class NoOpWatchController : IAddonWatchController
    {
        public string? ActiveNormalizedInstallRoot => null;
        public bool IsWatching => false;
        public event Action<AddonWatchBatch>? BatchReady
        {
            add { }
            remove { }
        }

        public Task SwitchInstallationAsync(GameInstallation? installation, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// 构造完全隔离的演示 <see cref="MainViewModel"/>（默认 120 项，可传 500 项）：
    /// 包含 12 张真实合成 PNG 预览图、超长/CJK 名称、缺失预览、坏包、工坊远端更新提示、
    /// 以及覆盖模型 + 音效 + 贴图 + 脚本逻辑（BlockedLogic）+ 无害 sound.cache 的 3 方冲突矩阵样本。
    /// </summary>
    internal static (MainViewModel ViewModel, DemoWorkspaceScope Scope) CreateDemoViewModel(int modCount = 120)
    {
        if (modCount < 6)
        {
            modCount = 6;
        }

        var root = Path.Combine(Path.GetTempPath(), $"l4d2mods-demo-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "data");
        var installRoot = Path.Combine(root, "Left 4 Dead 2");
        var gameDataRoot = Path.Combine(installRoot, "left4dead2");
        var addonsRoot = Path.Combine(gameDataRoot, "addons");
        var workshopRoot = Path.Combine(addonsRoot, "workshop");
        var previewDir = Path.Combine(root, "previews");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workshopRoot);
        Directory.CreateDirectory(previewDir);

        var installation = new GameInstallation
        {
            SteamLibraryRoot = root,
            InstallRoot = installRoot,
            GameDataRoot = gameDataRoot,
            InstallDirectoryName = "Left 4 Dead 2",
            BuildId = "DEMO-2222",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(installation.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));

        // 合成 12 张有效彩色 PNG 缩略图供列表与冲突卡片渲染测试
        var previewPaths = new List<string>(12);
        var palette = new (byte R, byte G, byte B)[]
        {
            (180, 62, 52), (68, 128, 92), (196, 146, 58), (74, 114, 168),
            (138, 86, 152), (64, 142, 142), (168, 98, 62), (96, 124, 72),
            (142, 66, 96), (82, 102, 146), (176, 124, 74), (92, 136, 118),
        };
        for (var i = 0; i < palette.Length; i++)
        {
            var pngPath = Path.Combine(previewDir, $"thumb_{i + 1:D2}.png");
            var (r, g, b) = palette[i];
            File.WriteAllBytes(pngPath, BuildPatternedPreviewPngBytes(96, 64, r, g, b, i));
            previewPaths.Add(pngPath);
        }

        var workspaceStore = new WorkspaceStateStore(Path.Combine(dataDir, "workspace_state.json"));
        var profileStore = new ProfileStore(Path.Combine(dataDir, "profiles.json"));
        var baselineDoc = new AddonListReader().Read(installation.AddonListPath);

        // 写入两份演示配装方案（全部落在隔离临时目录）
        profileStore.Upsert(new ModProfile
        {
            Id = "demo-coop",
            Name = "周五战役开黑方案",
            Description = "包含核心战役地图、AK-47 战术包与基础材质优化",
            Role = "coop",
            States = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                [@"workshop\9000001.vpk"] = true,
                [@"workshop\9000002.vpk"] = true,
                [@"workshop\9000003.vpk"] = true,
                ["demo_campaign_01.vpk"] = true,
            },
        });
        profileStore.Upsert(new ModProfile
        {
            Id = "demo-personal",
            Name = "纯净个人外观方案",
            Description = "仅启用个人模型与音效替换，不含脚本",
            Role = "personal",
            States = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                [@"workshop\9000001.vpk"] = true,
                [@"workshop\9000002.vpk"] = false,
                [@"workshop\9000003.vpk"] = true,
            },
        });

        var uiPrefsStore = new UiPreferencesStore(Path.Combine(dataDir, UiPreferencesStore.FileName));
        var demoThemeService = new ThemeService(uiPrefsStore);
        var demoPreviewModeService = new PreviewModeService(uiPrefsStore);
        var demoBackgroundService = new CustomBackgroundService(uiPrefsStore, Path.Combine(dataDir, "backgrounds"));
        var demoLocalizationService = new LocalizationService(uiPrefsStore);
        var demoFontScaleService = new FontScaleService(uiPrefsStore);

        var vm = new MainViewModel(
            conflictAnalyzer: null,
            workspaceStateStore: workspaceStore,
            detectGame: _ => new GameDetectionResult
            {
                SteamRoot = root,
                GameRunState = GameRunState.NotRunning,
                Account = new AccountScope { SteamId64 = "76561198000000001", Confidence = AccountConfidence.High, Evidence = "demo" },
                Candidates = new[] { installation },
                Preferred = installation,
                Diagnostics = new[] { "demo-isolated-workspace" },
            },
            recoveryService: null,
            watchController: new NoOpWatchController(),
            searchDebounceDelay: TimeSpan.Zero,
            fetchWorkshopMetadata: (_, _) => Task.FromResult(new WorkshopSyncResult
            {
                Requested = 0,
                UpdatedCount = 0,
                NetworkSucceeded = true,
                Items = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal),
            }),
            scanCoordinator: null,
            profileStore: profileStore,
            diskSpaceProbe: null,
            activityLog: new ActivityLogService(Path.Combine(dataDir, ActivityLogService.FileName), action => action()),
            themeService: demoThemeService,
            previewModeService: demoPreviewModeService,
            workDirectory: dataDir,
            backgroundService: demoBackgroundService,
            localizationService: demoLocalizationService,
            fontScaleService: demoFontScaleService);

        vm.PopulateDemoState(installation, baselineDoc, previewPaths, modCount);

        var scope = new DemoWorkspaceScope
        {
            RootDirectory = root,
            DataDirectory = dataDir,
            Installation = installation,
            PreviewImagePaths = previewPaths,
        };

        return (vm, scope);
    }

    private void PopulateDemoState(
        GameInstallation installation,
        AddonListDocument baselineDoc,
        IReadOnlyList<string> previewPaths,
        int modCount)
    {
        var now = DateTimeOffset.UtcNow;
        _installation = installation;
        _baselineDocument = baselineDoc;
        _targetGuard.BeginInstallationContext(installation);
        _targetGuard.CommitTrustedSnapshot(installation, baselineDoc.Path, isIndexReadOnly: false, indexReadOnlyReason: null);

        HasInstallation = true;
        HasTrustedSnapshot = true;
        IsReadOnlyMode = false;
        InstallRootText = installation.InstallRoot;
        GameDataText = installation.GameDataRoot;
        SteamRootText = installation.SteamLibraryRoot;
        BuildIdText = installation.BuildId ?? "DEMO";
        AccountText = "76561198000000001 (Demo)";
        AccountEvidenceText = "isolated-demo";
        SyncWriteCapabilityDisplay();

        _suppressWorkspaceAutoSave = true;
        try
        {
            _allMods.Clear();

            // 3 个用于 3 方冲突混搭样本的核心 MOD（A: 模型+音效+脚本, B: 音效+脚本, C: 模型+贴图）
            var conflictA = BuildDemoMod(
                installation,
                stableKey: "workshop:9000001",
                workshopId: "9000001",
                source: ModSource.Workshop,
                displayName: "战术 AK-47 完整大修包（含高清模型、实录枪声与后坐力脚本）",
                addonListKey: @"workshop\9000001.vpk",
                enabled: true,
                previewPath: previewPaths[0],
                bytes: 48L * 1024 * 1024,
                entryCount: 142,
                hasMissions: false,
                scope: LobbyScope.Review,
                effectPaths: new[]
                {
                    "models/v_models/v_rifle_ak47.mdl",
                    "sound/weapons/ak47/gunfire/ak47_fire.wav",
                    "scripts/vscripts/ak47_recoil.nut",
                },
                remoteUpdatedUtc: now.AddHours(2),
                now: now);

            var conflictB = BuildDemoMod(
                installation,
                stableKey: "workshop:9000002",
                workshopId: "9000002",
                source: ModSource.Workshop,
                displayName: "硬核枪械拟真音效合集 AK-47 专项版",
                addonListKey: @"workshop\9000002.vpk",
                enabled: true,
                previewPath: previewPaths[1],
                bytes: 19L * 1024 * 1024,
                entryCount: 64,
                hasMissions: false,
                scope: LobbyScope.Personal,
                effectPaths: new[]
                {
                    "sound/weapons/ak47/gunfire/ak47_fire.wav",
                    "scripts/vscripts/ak47_recoil.nut",
                },
                remoteUpdatedUtc: null,
                now: now);

            var conflictC = BuildDemoMod(
                installation,
                stableKey: "workshop:9000003",
                workshopId: "9000003",
                source: ModSource.Workshop,
                displayName: "赛博涂装 AK-47 模型与 PBR 材质包（超长中文名称边界显示压力测试专用样本条目）",
                addonListKey: @"workshop\9000003.vpk",
                enabled: true,
                previewPath: previewPaths[2],
                bytes: 34L * 1024 * 1024,
                entryCount: 98,
                hasMissions: false,
                scope: LobbyScope.Personal,
                effectPaths: new[]
                {
                    "models/v_models/v_rifle_ak47.mdl",
                    "materials/models/weapons/ak47/ak47_body.vmt",
                },
                remoteUpdatedUtc: null,
                now: now);

            // 战役地图 + 坏包 + 其余合成 MOD（补齐到 modCount）
            var campaignMod = BuildDemoMod(
                installation,
                stableKey: "local:demo_campaign_01",
                workshopId: null,
                source: ModSource.Local,
                displayName: "寂静岭：雨夜医院完整战役地图 v2.4",
                addonListKey: "demo_campaign_01.vpk",
                enabled: true,
                previewPath: previewPaths[3],
                bytes: 320L * 1024 * 1024,
                entryCount: 1850,
                hasMissions: true,
                scope: LobbyScope.All,
                effectPaths: new[] { "missions/silent_hospital.txt", "maps/silent_hospital_01.bsp" },
                remoteUpdatedUtc: null,
                now: now);

            var brokenMod = BuildDemoMod(
                installation,
                stableKey: "local:demo_broken_split",
                workshopId: null,
                source: ModSource.Local,
                displayName: "残缺分卷测试包（缺少 _000.vpk）",
                addonListKey: "demo_broken_split_dir.vpk",
                enabled: false,
                previewPath: null,
                bytes: 4L * 1024 * 1024,
                entryCount: 0,
                hasMissions: false,
                scope: LobbyScope.Review,
                effectPaths: Array.Empty<string>(),
                remoteUpdatedUtc: null,
                now: now,
                problem: "缺少分卷文件：demo_broken_split_000.vpk（演示坏包样本）。");

            var mods = new List<ModItemViewModel>(modCount)
            {
                conflictA,
                conflictB,
                conflictC,
                campaignMod,
                brokenMod,
            };

            var sampleEffects = new[]
            {
                new[] { "models/survivors/survivor_gambler.mdl", "materials/models/survivors/gambler/body.vmt" },
                new[] { "models/w_models/weapons/w_eq_medkit.mdl", "materials/models/w_models/eq_medkit/medkit.vtf" },
                new[] { "sound/music/tank/tank.wav" },
                new[] { "models/weapons/melee/v_katana.mdl" },
                new[] { "materials/vgui/hud/icon_medkit.vmt" },
                new[] { "missions/demo_map.txt", "maps/demo_map_01.bsp" },
            };
            var scopes = new[] { LobbyScope.Personal, LobbyScope.All, LobbyScope.Host, LobbyScope.Review };

            for (var i = mods.Count; i < modCount; i++)
            {
                var isWorkshop = i % 3 != 0;
                var wid = isWorkshop ? (9100000 + i).ToString() : null;
                var key = isWorkshop ? $"workshop:{wid}" : $"local:demo_mod_{i:D4}";
                var listKey = isWorkshop ? $@"workshop\{wid}.vpk" : $"demo_mod_{i:D4}.vpk";
                var preview = i < previewPaths.Count ? previewPaths[i] : (i % 5 == 0 ? previewPaths[i % previewPaths.Count] : null);
                var effectPaths = sampleEffects[i % sampleEffects.Length];
                var hasMissions = effectPaths.Any(p => p.StartsWith("missions/", StringComparison.Ordinal));
                var title = i % 11 == 0
                    ? $"超长名称演示模组 #{i:D3} - 高清材质重制与光照细节增强套装（含多语言混合标题 Test Pack v1.{i % 9}）"
                    : $"演示模组 #{i:D3}（{(isWorkshop ? "工坊" : "本地")}样本）";

                mods.Add(BuildDemoMod(
                    installation,
                    stableKey: key,
                    workshopId: wid,
                    source: isWorkshop ? ModSource.Workshop : ModSource.Local,
                    displayName: title,
                    addonListKey: listKey,
                    enabled: i % 4 != 0,
                    previewPath: preview,
                    bytes: (2L + (i % 45)) * 1024 * 1024,
                    entryCount: 15 + (i % 200),
                    hasMissions: hasMissions,
                    scope: scopes[i % scopes.Length],
                    effectPaths: effectPaths,
                    remoteUpdatedUtc: i % 25 == 0 ? now.AddHours(1) : null,
                    now: now));
            }

            _allMods.AddRange(mods);

            // 构造 3 方冲突报告（模型 A/C、音效 A/B、贴图 A/C、脚本 A/B、无害 sound.cache A/B/C）
            var provA = new ConflictProvider { StableKey = conflictA.StableKey, DisplayName = conflictA.DisplayName, Crc32 = 0x11111111, Length = 524_288 };
            var provB = new ConflictProvider { StableKey = conflictB.StableKey, DisplayName = conflictB.DisplayName, Crc32 = 0x22222222, Length = 312_000 };
            var provC = new ConflictProvider { StableKey = conflictC.StableKey, DisplayName = conflictC.DisplayName, Crc32 = 0x33333333, Length = 480_128 };

            var conflictReport = new ConflictReport
            {
                TotalMods = _allMods.Count,
                EnabledMods = _allMods.Count(m => m.DiskEnabled),
                AnalyzedMods = _allMods.Count(m => m.DiskEnabled),
                TotalEntries = _allMods.Sum(m => m.Mod.EntryCount),
                Elapsed = TimeSpan.FromMilliseconds(14),
                Conflicts = new List<ResourceConflict>
                {
                    new()
                    {
                        EntryPath = "models/v_models/v_rifle_ak47.mdl",
                        TopLevel = "models",
                        SameContent = false,
                        IsMetadata = false,
                        Providers = new[] { provA, provC },
                    },
                    new()
                    {
                        EntryPath = "sound/weapons/ak47/gunfire/ak47_fire.wav",
                        TopLevel = "sound",
                        SameContent = false,
                        IsMetadata = false,
                        Providers = new[] { provA, provB },
                    },
                    new()
                    {
                        EntryPath = "materials/models/weapons/ak47/ak47_body.vmt",
                        TopLevel = "materials",
                        SameContent = false,
                        IsMetadata = false,
                        Providers = new[] { provA, provC },
                    },
                    new()
                    {
                        EntryPath = "scripts/vscripts/ak47_recoil.nut",
                        TopLevel = "scripts",
                        SameContent = false,
                        IsMetadata = false,
                        Providers = new[] { provA, provB },
                    },
                    new()
                    {
                        EntryPath = "sound/sound.cache",
                        TopLevel = "sound",
                        SameContent = false,
                        IsMetadata = false,
                        Providers = new[] { provA, provB, provC },
                    },
                },
            };

            var pathsByMod = conflictReport.BuildResourcePathsByMod();
            foreach (var mod in _allMods)
            {
                if (pathsByMod.TryGetValue(mod.StableKey, out var conflictPaths))
                {
                    mod.UpdateConflicts(conflictPaths);
                }
            }

            _previewCoordinator.CommitDiskReport(installation, conflictReport, pathsByMod, false);
            _lastConflictReport = conflictReport;

            var modsByKey = _allMods.ToDictionary(m => m.StableKey, StringComparer.Ordinal);
            var displayNames = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
            var groups = ConflictGrouping.GroupConflicts(
                conflictReport,
                activeOverridesByPath: null,
                ignoredConflictKeys: _ignoredConflictKeys,
                displayNameByKey: displayNames);

            _allConflicts.Clear();
            foreach (var g in groups)
            {
                _allConflicts.Add(new ConflictItemViewModel(g, modsByKey, isIgnorePersisted: true));
            }

            ConflictPathCount = _allConflicts.Count(c => !c.SameContent && !c.IsIgnored && !c.IsOverridden);
            ConflictModCount = pathsByMod.Count;

            // 留 2 项草稿变更以便冒烟覆盖 Pending Bar/Dock 绑定
            mods[4].SetDraftSilent(true);
            UpdateStats();
            RecalculatePending();
            RecalculatePickedCount();
            ApplyFilter();
            ApplyConflictFilter();
            ApplyProfilePickerFilter();
            RebuildProfileCards();
            LoadCapabilities();
            SelectedMod = FilteredMods.FirstOrDefault();
            SelectedConflict = FilteredConflicts.FirstOrDefault();
            SetStatus($"演示库 {_allMods.Count} 项（隔离模式）", $"Demo library · {_allMods.Count} mods (isolated)");
        }
        finally
        {
            _suppressWorkspaceAutoSave = false;
        }
    }

    private ModItemViewModel BuildDemoMod(
        GameInstallation installation,
        string stableKey,
        string? workshopId,
        ModSource source,
        string displayName,
        string addonListKey,
        bool enabled,
        string? previewPath,
        long bytes,
        int entryCount,
        bool hasMissions,
        string scope,
        IReadOnlyList<string> effectPaths,
        DateTimeOffset? remoteUpdatedUtc,
        DateTimeOffset now,
        string? problem = null)
    {
        var primaryPath = Path.Combine(installation.AddonsRoot, addonListKey);
        var cachedMod = new CachedMod
        {
            StableKey = stableKey,
            Source = source,
            WorkshopId = workshopId,
            DisplayName = displayName,
            AddonListKey = addonListKey,
            Shape = ModPackageShape.SingleFile,
            Enabled = enabled,
            PreviewPath = previewPath,
            Problem = problem,
            EntryCount = entryCount,
            HasMissions = hasMissions,
            TotalBytes = bytes,
            PrimaryPath = primaryPath,
            StatFingerprint = $"demo-{stableKey}",
            DirectoryDigest = problem is null ? "0123456789abcdef0123456789abcdef" : null,
            Epoch = 1,
            IndexedUtc = now.AddDays(-2),
            Members = new[]
            {
                new CachedMember
                {
                    RelativeName = addonListKey,
                    Role = "vpk",
                    Bytes = bytes,
                    LastWriteUtc = now.AddDays(-2),
                },
            },
        };

        var scopeInfo = new ScopeClassification
        {
            StableKey = stableKey,
            Title = displayName,
            Scope = scope,
            EvidenceLevel = "heuristic",
            Reason = "演示样本启发式分类",
            JoinAction = scope == LobbyScope.All ? "联机全员需启用" : "仅本机生效",
            HostAction = scope == LobbyScope.Host ? "房主启用即可" : "按个人需要启停",
        };

        var effect = effectPaths.Count > 0 ? ModEffectAnalyzer.Analyze(effectPaths) : null;
        WorkshopItemMetadata? meta = workshopId is null
            ? null
            : new WorkshopItemMetadata
            {
                WorkshopId = workshopId,
                Title = displayName,
                Description = $"演示工坊条目 #{workshopId} 的隔离说明文本。",
                FileSize = bytes,
                TimeUpdatedUnix = (remoteUpdatedUtc ?? now.AddDays(-5)).ToUnixTimeSeconds(),
            };

        return new ModItemViewModel(
            cachedMod,
            scopeInfo,
            effect,
            meta,
            Array.Empty<string>(),
            RecalculatePending,
            RecalculatePickedCount);
    }

    private static byte[] BuildPatternedPreviewPngBytes(int width, int height, byte r, byte g, byte b, int variant)
    {
        // 生成标准 24-bit RGB 几何纹理 PNG（高对比斜纹 + 中心徽标 + 内框，便于肉眼直观区分柔和模式与 8px 隐私糊化）
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR", ihdr);

        var darkR = (byte)Math.Clamp(r / 3, 14, 72);
        var darkG = (byte)Math.Clamp(g / 3, 14, 72);
        var darkB = (byte)Math.Clamp(b / 3, 14, 72);
        var brightR = (byte)Math.Clamp(r + 65, 0, 248);
        var brightG = (byte)Math.Clamp(g + 65, 0, 248);
        var brightB = (byte)Math.Clamp(b + 65, 0, 248);

        var cx = width / 2;
        var cy = height / 2;
        var rawScanlines = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (1 + width * 3);
            rawScanlines[rowStart] = 0; // filter None
            for (var x = 0; x < width; x++)
            {
                var px = rowStart + 1 + x * 3;
                var dx = Math.Abs(x - cx);
                var dy = Math.Abs(y - cy);
                var isFrame = x is 4 or 5 || x == width - 5 || x == width - 6 || y is 4 or 5 || y == height - 5 || y == height - 6;
                var isEmblem = (dx + dy) <= 15 && (dx + dy) >= 9;
                var isCrosshair = (dx <= 2 && dy <= 11) || (dy <= 2 && dx <= 11);
                var stripePhase = ((x + (variant % 2 == 0 ? y : (height - y))) / 10) % 2 == 0;

                byte pr, pg, pb;
                if (isEmblem || isCrosshair)
                {
                    pr = brightR;
                    pg = brightG;
                    pb = brightB;
                }
                else if (isFrame)
                {
                    pr = r;
                    pg = g;
                    pb = b;
                }
                else if (stripePhase)
                {
                    pr = r;
                    pg = g;
                    pb = b;
                }
                else
                {
                    pr = darkR;
                    pg = darkG;
                    pb = darkB;
                }

                rawScanlines[px] = pr;
                rawScanlines[px + 1] = pg;
                rawScanlines[px + 2] = pb;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }

            idat = compressed.ToArray();
        }

        WritePngChunk(ms, "IDAT", idat);
        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        var lenBytes = new byte[4];
        WriteBigEndianInt32(lenBytes, 0, data.Length);
        output.Write(lenBytes);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        if (data.Length > 0)
        {
            output.Write(data);
        }

        var crc = ComputeCrc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndianInt32(crcBytes, 0, unchecked((int)crc));
        output.Write(crcBytes);
    }

    private static void WriteBigEndianInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes)
        {
            crc = UpdateCrc32Byte(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc32Byte(crc, b);
        }

        return ~crc;
    }

    private static uint UpdateCrc32Byte(uint crc, byte b)
    {
        crc ^= b;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }
}
