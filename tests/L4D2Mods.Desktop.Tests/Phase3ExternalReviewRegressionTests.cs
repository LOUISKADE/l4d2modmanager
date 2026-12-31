using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using L4D2Mods.Desktop.Behaviors;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Data;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using L4D2Mods.Infrastructure.Watching;
using ValvePak;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// 外部独立审查 Round 2 专属 Desktop ViewModel STA 回归测试：
/// 覆盖 R-06（v2 纯顺序/规则更新露出提交按钮、v2 还原失败绝不静默吞错、本地代理模式优先 _share_ 文件）、
/// AutoResolveSafeConflictsCommand、MoveSelectedModToTopCommand、CopyShareCodeCommand、BuildGameLaunchUri 默认值。
/// 全程使用隔离临时目录与注入 workDirectory，绝不写入真实 L4D2 或 %LocalAppData%\L4D2ModManager。
/// </summary>
public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static void RunOnStaAndWait(Func<Task> asyncAction)
    {
        StaTestRunner.Run(() =>
        {
            var frame = new DispatcherFrame();
            Exception? failure = null;
            var task = asyncAction();
            task.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    failure = t.Exception?.InnerExceptions.Count == 1
                        ? t.Exception.InnerExceptions[0]
                        : (Exception?)t.Exception;
                }
                else if (t.IsCanceled)
                {
                    failure = new TaskCanceledException(t);
                }

                frame.Continue = false;
            }, TaskScheduler.Default);

            Dispatcher.PushFrame(frame);

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        });
    }

    [Fact]
    public void R06_v2_only_order_and_override_update_enables_CanCommitImport_and_commits_cleanly()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

            // 构造纯 v2 更新清单：两个工坊 MOD 已在本地且已启用（无文件复制、无启停变更），但 LoadOrder 颠倒且带 1 条覆盖规则
            var manifestPath = Path.Combine(env.RootDir, "v2-only-update.l4d2mods.json");
            var manifest = new ModPackManifest
            {
                SchemaVersion = 2,
                PackId = "v2-only",
                Name = "仅更新顺序与混搭",
                Items = new[]
                {
                    MakeWorkshopItem("8100001", "Mod A", env.ModAVpkPath),
                    MakeWorkshopItem("8100002", "Mod B", env.ModBVpkPath),
                },
                LoadOrder = new[] { "workshop:8100002", "workshop:8100001" },
                OverrideRules = new[]
                {
                    new ModPackOverrideRule
                    {
                        ConflictPaths = new[] { "materials/weapons/skin.vmt" },
                        WinnerKey = "workshop:8100002",
                        WinnerTitle = "Mod B",
                    },
                },
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false));

            await vm.LoadPackForImportAsync(manifestPath);

            // R-06：纯 v2 顺序/规则更新必须把提交按钮置为可见可用！
            Assert.True(vm.CanCommitImport);
            Assert.Contains("v2", vm.CommitImportButtonLabel, StringComparison.OrdinalIgnoreCase);

            await vm.CommitLoadedPackCommand.ExecuteAsync(null);
            Assert.True(vm.HasImportReceipt);
            Assert.True(vm.LastImportReceipt!.Committed);
            Assert.True(vm.LastImportReceipt.OrderApplied);
            Assert.Equal(1, vm.LastImportReceipt.RulesApplied);
            Assert.Equal(2, vm.LastImportReceipt.ReusedItems);
            Assert.Equal(0, vm.LastImportReceipt.CreatedFiles);

            // 校验加载顺序已生效（_00_l4d2mods_override.vpk 置顶，且 8100002 排在 8100001 之前）
            var doc = new AddonListReader().Read(env.Installation.AddonListPath);
            var idxB = doc.Entries.ToList().FindIndex(e => e.NormalizedKey == "workshop/8100002.vpk");
            var idxA = doc.Entries.ToList().FindIndex(e => e.NormalizedKey == "workshop/8100001.vpk");
            Assert.True(idxB >= 0 && idxA >= 0 && idxB < idxA, $"Expected 8100002 before 8100001, got idxB={idxB}, idxA={idxA}");

            // 校验 _00_l4d2mods_override.vpk 已使用 Mod B 重建
            var patchPath = Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName);
            Assert.True(File.Exists(patchPath));
            using (var pkg = Package.Open(patchPath, StringComparison.OrdinalIgnoreCase))
            {
                var tex = pkg.FindEntry("materials/weapons/skin_b.vtf");
                Assert.NotNull(tex);
            }

            Assert.True(vm.CanUndoLastApply);
            Assert.False(vm.CanCommitImport);
            await VerifyImportReceiptAsync(vm);
            }
            finally
            {
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void Import_reports_only_the_rules_committed_after_shared_dependency_filtering()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateConflictingSharedDependencyMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var a = MakeWorkshopItem("8200001", "Atlas A", env.ModAVpkPath);
                var b = MakeWorkshopItem("8200002", "Atlas B", env.ModBVpkPath);
                var manifest = new ModPackManifest
                {
                    SchemaVersion = 2, PackId = "v2-partial", Name = "Partial",
                    Items = new[] { a, b },
                    OverrideRules = new[]
                    {
                        new ModPackOverrideRule { ConflictPaths = new[] { "materials/atlas_a.vmt" }, WinnerKey = "workshop:8200001" },
                        new ModPackOverrideRule { ConflictPaths = new[] { "materials/atlas_b.vmt" }, WinnerKey = "workshop:8200002" },
                        new ModPackOverrideRule { ConflictPaths = new[] { "materials/independent.vtf" }, WinnerKey = "workshop:8200001" },
                    },
                };
                var result = vm.ApplyImportedV2OrderAndOverrides(env.Installation, manifest, false, false);
                Assert.Empty(result.Errors);
                Assert.NotEmpty(result.Warnings);
                Assert.Equal(1, result.AppliedOverrideRuleCount);
                Assert.Equal(2, result.SkippedOverrideRuleCount);
                using var patch = Package.Open(Path.Combine(env.Installation.AddonsRoot,
                    ConflictOverrideService.PatchFileName), StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(patch.FindEntry("materials/independent.vtf"));
                Assert.Null(patch.FindEntry("materials/shared_atlas.vtf"));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void R06_v2_override_failure_is_not_swallowed_and_surfaces_error_toast_and_diagnostic_log()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateConflictingSharedDependencyMods();
            var vm = env.ViewModel;
            try
            {
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

            // 两条规则引用不同字节的共享贴图 materials/shared_atlas.vtf -> ApplyOverridesBatch 必须拒绝，且 UI 绝不能吞错报成功
            var manifestPath = Path.Combine(env.RootDir, "v2-bad-shared-dep.l4d2mods.json");
            var manifest = new ModPackManifest
            {
                SchemaVersion = 2,
                PackId = "v2-dep-fail",
                Name = "含共享依赖冲突的 v2",
                Items = new[]
                {
                    MakeWorkshopItem("8200001", "Atlas A", env.ModAVpkPath),
                    MakeWorkshopItem("8200002", "Atlas B", env.ModBVpkPath),
                },
                OverrideRules = new[]
                {
                    new ModPackOverrideRule
                    {
                        ConflictPaths = new[] { "materials/atlas_a.vmt" },
                        WinnerKey = "workshop:8200001",
                        WinnerTitle = "Atlas A",
                    },
                    new ModPackOverrideRule
                    {
                        ConflictPaths = new[] { "materials/atlas_b.vmt" },
                        WinnerKey = "workshop:8200002",
                        WinnerTitle = "Atlas B",
                    },
                },
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false));

            await vm.LoadPackForImportAsync(manifestPath);
            Assert.True(vm.CanCommitImport);

            await vm.CommitLoadedPackCommand.ExecuteAsync(null);

            Assert.NotEqual(Tone.Ok, vm.ToastTone);
            Assert.Contains("v2 附加还原失败", vm.ToastMessage);
            Assert.True(vm.LastImportReceipt!.RequiresAttention);
            Assert.Equal(0, vm.LastImportReceipt.RulesApplied);
            Assert.Contains("共享依赖冲突", vm.ToastMessage);
            Assert.Contains(vm.DiagnosticLogs, l => l.Contains("[import-v2-error]", StringComparison.Ordinal));
            Assert.False(File.Exists(Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName)));
            }
            finally
            {
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void R06_local_proxy_mode_prefers_share_proxy_vpk_over_stale_workshop_vpk()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {

            // 在 addons\ 放入新版本 _share_8100001.vpk，而 addons\workshop\8100001.vpk 为旧版本
            var shareProxyPath = Path.Combine(env.Installation.AddonsRoot, "_share_8100001.vpk");
            VpkPatchWriter.WriteVpk1(shareProxyPath, new Dictionary<string, byte[]>
            {
                ["materials/weapons/skin.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"weapons/skin_fresh_share\"\n}\n"),
                ["materials/weapons/skin_fresh_share.vtf"] = Encoding.UTF8.GetBytes("FRESH-SHARE-PROXY-BYTES"),
            });

            var manifest = new ModPackManifest
            {
                SchemaVersion = 2,
                PackId = "v2-proxy",
                Name = "本地代理优先测试",
                Items = new[] { MakeWorkshopItem("8100001", "Mod A Fresh", shareProxyPath) },
                OverrideRules = new[]
                {
                    new ModPackOverrideRule
                    {
                        ConflictPaths = new[] { "materials/weapons/skin.vmt" },
                        WinnerKey = "workshop:8100001",
                        WinnerTitle = "Mod A Fresh",
                    },
                },
            };

            var outcome = vm.ApplyImportedV2OrderAndOverrides(
                env.Installation,
                manifest,
                installedAsLocalProxy: true,
                requireGameStopped: false);

            Assert.Empty(outcome.Errors);
            Assert.Equal(1, outcome.AppliedOverrideRuleCount);

            var patchPath = Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName);
            using var pkg = Package.Open(patchPath, StringComparison.OrdinalIgnoreCase);
            var entry = pkg.FindEntry("materials/weapons/skin_fresh_share.vtf");
            Assert.NotNull(entry);
            pkg.ReadEntry(entry!, out var data, validateCrc: false);
            Assert.Equal("FRESH-SHARE-PROXY-BYTES", Encoding.UTF8.GetString(data!));
            Assert.Null(pkg.FindEntry("materials/weapons/skin_a.vtf"));

            await Task.CompletedTask;
            }
            finally
            {
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void Desktop_commands_AutoResolve_MoveToTop_CopyShareCode_and_LaunchUri_work_end_to_end()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

            // 1) BuildGameLaunchUri 默认带 -novid，可拼接所有参数且全关闭时返回裸 URI
            vm.LaunchSkipIntro = true;
            vm.LaunchEnableConsole = false;
            vm.LaunchHighPriority = false;
            vm.LaunchLowViolence = false;
            vm.LaunchInDebugMode = false;
            vm.CustomLaunchArguments = string.Empty;
            Assert.Equal("steam://rungameid/550//-novid", vm.BuildGameLaunchUri());

            vm.LaunchEnableConsole = true;
            vm.LaunchHighPriority = true;
            vm.LaunchInDebugMode = true;
            vm.CustomLaunchArguments = "+exec custom.cfg";
            Assert.Equal("steam://rungameid/550//-novid -console -high -condebug +exec custom.cfg", vm.BuildGameLaunchUri());
            Assert.DoesNotContain("-conclearlog", vm.EffectiveLaunchArgsPreview);

            vm.LaunchSkipIntro = false;
            vm.LaunchEnableConsole = false;
            vm.LaunchHighPriority = false;
            vm.LaunchInDebugMode = false;
            vm.CustomLaunchArguments = string.Empty;
            Assert.Equal("steam://rungameid/550", vm.BuildGameLaunchUri());

            // 2) MoveSelectedModToTopCommand：把第 2 个 MOD (8100002) 置顶到第 1 位
            var modB = Assert.Single(vm.FilteredMods, m => m.WorkshopId == "8100002");
            vm.SelectedMod = modB;
            await vm.MoveSelectedModToTopCommand.ExecuteAsync(null);
            var reorderedDoc = new AddonListReader().Read(env.Installation.AddonListPath);
            Assert.Equal(@"workshop\8100002.vpk", reorderedDoc.Entries[0].Key);

            // 3) AutoResolveSafeConflictsCommand：按加载顺序高位优先自动解决 materials/weapons/skin.vmt 冲突（8100002 胜出）
            await vm.AutoResolveSafeConflictsCommand.ExecuteAsync("Order");
            Assert.True(vm.ActiveOverrideRuleCount >= 1);
            Assert.Equal(Tone.Ok, vm.ToastTone);

            // 4) CopyShareCodeCommand：勾选后生成可解码的 L4D2M1:... 分享码；超长名称不抛异常而是提示错误 Toast
            foreach (var m in vm.FilteredMods)
            {
                if (!m.IsSafehousePlugin) m.IsPickedForProfile = true;
            }

            vm.ExportPackName = "测试短码";
            vm.CopyShareCodeCommand.Execute(null);
            Assert.Single(env.Shell.ClipboardTexts);
            Assert.True(ShareCodeCodec.TryDecode(env.Shell.ClipboardTexts[0], out var decoded, out var decodeErr), decodeErr);
            Assert.Equal("测试短码", decoded!.Name);
            Assert.Contains("8100001", decoded.WorkshopIds);
            Assert.Contains("8100002", decoded.WorkshopIds);

            vm.ExportPackName = new string('X', ShareCodeCodec.MaxNameLength + 20);
            vm.CopyShareCodeCommand.Execute(null);
            Assert.Equal(Tone.Danger, vm.ToastTone);
            }
            finally
            {
                vm.ShutdownOnExit();
            }
        });
    }

    private static ModPackItem MakeWorkshopItem(string wid, string title, string vpkPath)
    {
        var fi = new FileInfo(vpkPath);
        string sha;
        using (var fs = File.OpenRead(vpkPath))
        {
            sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        return new ModPackItem
        {
            Key = $"workshop:{wid}",
            WorkshopId = wid,
            Source = "workshop",
            Title = title,
            Enabled = true,
            Scope = "review",
            Evidence = "unknown",
            VersionState = "known",
            Members = new[]
            {
                new ModPackMember
                {
                    Name = $"{wid}.vpk",
                    Role = "vpk",
                    Sha256 = sha,
                    Bytes = fi.Length,
                },
            },
        };
    }

    private sealed class DesktopTestEnv : IDisposable
    {
        public required string RootDir { get; init; }
        public required GameInstallation Installation { get; init; }
        public required MainViewModel ViewModel { get; init; }
        public required RecordingShellService Shell { get; init; }
        public required NoOpWatchController Watcher { get; init; }
        public required string ModAVpkPath { get; init; }
        public required string ModBVpkPath { get; init; }

        public static DesktopTestEnv CreateTwoWorkshopMods(ILibraryScanCoordinator? scanner = null,
            ISteamUgcClient? steamClient = null, IDialogService? dialogService = null, bool secondInstallation = false,
            Func<string?, AccountScope>? readSessionAccount = null,
            bool defaultOverrides = false, GameRunState gameState = GameRunState.NotRunning)
        {
            var root = Path.Combine(Path.GetTempPath(), $"l4d2mods-r2-dt-{Guid.NewGuid():N}");
            var gameData = Path.Combine(root, "left4dead2");
            var addons = Path.Combine(gameData, "addons");
            var workshop = Path.Combine(addons, "workshop");
            var dataDir = Path.Combine(root, "appdata");
            Directory.CreateDirectory(workshop);
            Directory.CreateDirectory(Path.Combine(gameData, "cfg"));
            Directory.CreateDirectory(dataDir);

            var modA = Path.Combine(workshop, "8100001.vpk");
            var modB = Path.Combine(workshop, "8100002.vpk");
            VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
            {
                ["materials/weapons/skin.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"weapons/skin_a\"\n}\n"),
                ["materials/weapons/skin_a.vtf"] = Encoding.UTF8.GetBytes("SKIN-A"),
            });
            VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
            {
                ["materials/weapons/skin.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"weapons/skin_b\"\n}\n"),
                ["materials/weapons/skin_b.vtf"] = Encoding.UTF8.GetBytes("SKIN-B"),
            });

            return BuildEnv(root, gameData, dataDir, modA, modB, "8100001", "8100002", scanner, steamClient, dialogService, secondInstallation, readSessionAccount, defaultOverrides, gameState);
        }

        public static DesktopTestEnv CreateConflictingSharedDependencyMods()
        {
            var root = Path.Combine(Path.GetTempPath(), $"l4d2mods-r2-dt-dep-{Guid.NewGuid():N}");
            var gameData = Path.Combine(root, "left4dead2");
            var addons = Path.Combine(gameData, "addons");
            var workshop = Path.Combine(addons, "workshop");
            var dataDir = Path.Combine(root, "appdata");
            Directory.CreateDirectory(workshop);
            Directory.CreateDirectory(Path.Combine(gameData, "cfg"));
            Directory.CreateDirectory(dataDir);

            var modA = Path.Combine(workshop, "8200001.vpk");
            var modB = Path.Combine(workshop, "8200002.vpk");
            VpkPatchWriter.WriteVpk1(modA, new Dictionary<string, byte[]>
            {
                ["materials/atlas_a.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared_atlas\"\n}\n"),
                ["materials/atlas_b.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared_atlas\"\n}\n"),
                ["materials/shared_atlas.vtf"] = Encoding.UTF8.GetBytes("ATLAS-FROM-A"),
                ["materials/independent.vtf"] = Encoding.UTF8.GetBytes("INDEPENDENT"),
            });
            VpkPatchWriter.WriteVpk1(modB, new Dictionary<string, byte[]>
            {
                ["materials/atlas_a.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared_atlas\"\n}\n"),
                ["materials/atlas_b.vmt"] = Encoding.UTF8.GetBytes("VertexLitGeneric\n{\n\t\"$basetexture\" \"shared_atlas\"\n}\n"),
                ["materials/shared_atlas.vtf"] = Encoding.UTF8.GetBytes("ATLAS-FROM-B-DIFF"),
            });

            return BuildEnv(root, gameData, dataDir, modA, modB, "8200001", "8200002");
        }

        private static DesktopTestEnv BuildEnv(
            string root,
            string gameData,
            string dataDir,
            string modA,
            string modB,
            string widA,
            string widB,
            ILibraryScanCoordinator? scanner = null, ISteamUgcClient? steamClient = null, IDialogService? dialogService = null,
            bool secondInstallation = false,
            Func<string?, AccountScope>? readSessionAccount = null,
            bool defaultOverrides = false, GameRunState gameState = GameRunState.NotRunning)
        {
            var installation = new GameInstallation
            {
                SteamLibraryRoot = root,
                InstallRoot = root,
                GameDataRoot = gameData,
                InstallDirectoryName = "Left 4 Dead 2",
                ManifestValid = true,
                IsUsable = true,
            };

            File.WriteAllText(
                installation.AddonListPath,
                $"\"AddonList\"\r\n{{\r\n\t\"workshop\\{widA}.vpk\"\t\t\"1\"\r\n\t\"workshop\\{widB}.vpk\"\t\t\"1\"\r\n}}\r\n",
                new UTF8Encoding(false));

            var workDir = Path.Combine(dataDir, "work");
            var overrideService = defaultOverrides ? null : new ConflictOverrideService(
                manifestPath: Path.Combine(workDir, "override_patch_manifest.json"),
                workDirectory: workDir);
            var shell = new RecordingShellService();
            var watcher = new NoOpWatchController();

            var vm = new MainViewModel(
                conflictAnalyzer: null,
                workspaceStateStore: new WorkspaceStateStore(Path.Combine(dataDir, "workspace_state.json")),
                detectGame: _ => new GameDetectionResult
                {
                    SteamRoot = root,
                    GameRunState = gameState,
                    Account = new AccountScope { SteamId64 = "76561198000000088", Confidence = AccountConfidence.High, Evidence = "r2-test" },
                    Candidates = secondInstallation ? [installation, new GameInstallation
                    {
                        SteamLibraryRoot = Path.Combine(root, "other"), InstallRoot = Path.Combine(root, "other", "game"),
                        GameDataRoot = Path.Combine(root, "other", "game", "left4dead2"),
                        InstallDirectoryName = "game", ManifestValid = true, IsUsable = true,
                    }] : [installation],
                    Preferred = installation,
                    Diagnostics = new[] { "r2-isolated-test" },
                },
                recoveryService: null,
                watchController: watcher,
                searchDebounceDelay: TimeSpan.Zero,
                fetchWorkshopMetadata: (_, _) => Task.FromResult(new WorkshopSyncResult
                {
                    NetworkSucceeded = true,
                    Requested = 0,
                    UpdatedCount = 0,
                    Items = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal),
                }),
                scanCoordinator: scanner ?? new IsolatedScanCoordinator(Path.Combine(dataDir, "catalog.db")),
                profileStore: new ProfileStore(Path.Combine(dataDir, "profiles.json")),
                diskSpaceProbe: null,
                dialogService: dialogService ?? new AutoConfirmDialogService(),
                steamClient: steamClient,
                shellService: shell,
                fileDialogService: new NoOpFileDialogService(),
                activityLog: new InMemoryActivityLog(),
                overrideService: overrideService,
                readSessionAccount: readSessionAccount,
                workDirectory: workDir);

            return new DesktopTestEnv
            {
                RootDir = root,
                Installation = installation,
                ViewModel = vm,
                Shell = shell,
                Watcher = watcher,
                ModAVpkPath = modA,
                ModBVpkPath = modB,
            };
        }

        public void Dispose()
        {
            if (Directory.Exists(RootDir))
            {
                try { Directory.Delete(RootDir, recursive: true); } catch { }
            }
        }
    }

    private sealed class IsolatedScanCoordinator(string databasePath) : ILibraryScanCoordinator
    {
        private readonly LibraryScanCoordinator _inner = new();
        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default) =>
            _inner.ScanAsync(request with { DatabasePath = databasePath }, cancellationToken);
    }

    private sealed class AutoConfirmDialogService : IDialogService
    {
        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(ConfirmResult.Primary);
    }

    private sealed class RecordingShellService : IShellService
    {
        public List<string> ClipboardTexts { get; } = new();
        public List<string> Opened { get; } = [];
        public void OpenUri(string uri) => Opened.Add(uri);
        public void RevealInExplorer(string path) { }
        public void SetClipboardText(string text) => ClipboardTexts.Add(text);
    }

    private sealed class NoOpFileDialogService : IFileDialogService
    {
        public string? PickOpenFile(string title, string filter) => null;
        public string? PickSaveFile(string title, string defaultFileName, string filter) => null;
        public string? PickFolder(string title) => null;
    }

    private sealed class InMemoryActivityLog : IActivityLog
    {
        private readonly ObservableCollection<ActivityEntry> _items = new();
        public InMemoryActivityLog() => Items = new ReadOnlyObservableCollection<ActivityEntry>(_items);
        public ReadOnlyObservableCollection<ActivityEntry> Items { get; }
        public void Record(ActivityKind kind, string title, string? detail = null) =>
            _items.Add(new ActivityEntry { TimestampUtc = DateTimeOffset.UtcNow, Kind = kind, Title = title, Detail = detail });
        public void Clear() => _items.Clear();
    }

    private sealed class NoOpWatchController : IAddonWatchController
    {
        public string? ActiveNormalizedInstallRoot { get; private set; }
        public bool IsWatching => false;
        public event Action<AddonWatchBatch>? BatchReady;
        public void Publish(AddonWatchBatch batch) => BatchReady?.Invoke(batch);
        public Task SwitchInstallationAsync(GameInstallation? installation, CancellationToken cancellationToken = default)
        {
            ActiveNormalizedInstallRoot = installation is null ? null : GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
            return Task.CompletedTask;
        }
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void PlayerFlow_navigate_search_toggle_apply_undo_restores_config_and_clears_draft()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var path = env.Installation.AddonListPath;
                var before = File.ReadAllBytes(path);
                window.Show();
                await SelectPage(window, "Mods");
                Assert.Equal("Mods", vm.ActiveSection);
                var search = Visuals<TextBox>(window).First(t => t.Name == "SearchBox" && t.IsVisible);
                search.SetCurrentValue(TextBox.TextProperty, "8100002");
                search.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var mod = Assert.Single(vm.FilteredMods);
                var toggle = Visuals<CheckBox>(window).First(c => c.IsVisible && c.DataContext == mod &&
                    c.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == "DraftEnabled");
                ((IToggleProvider)new CheckBoxAutomationPeer(toggle)).Toggle();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(vm.HasPendingChanges);
                Assert.Equal(before, File.ReadAllBytes(path));
                var apply = Visuals<Button>(window).First(b => b.IsVisible && b.Command == vm.ApplyDraftCommand);
                Assert.True(apply.IsEnabled);
                ((IInvokeProvider)new ButtonAutomationPeer(apply)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (vm.ApplyDraftCommand.ExecutionTask is { } writing) await writing;
                Assert.False(vm.HasPendingChanges);
                Assert.True(vm.CanUndoLastApply);
                Assert.NotEqual(before, File.ReadAllBytes(path));
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.False(vm.HasPendingChanges);
                Assert.False(vm.CanUndoLastApply);
                await vm.RefreshAllAsync();
                Assert.False(vm.HasPendingChanges);
            }
            finally { window.Close(); }
        });
    }

    private static async Task VerifyImportReceiptAsync(MainViewModel vm)
    {
        var dir = Environment.GetEnvironmentVariable("L4D2MODS_LAYOUT_DIR");
        var window = NewHiddenWindow(vm);
        var previousLanguage = vm.CurrentLanguage;
        var previousFont = vm.FontScalePercent;
        try
        {
            window.Show();
            vm.DismissToastCommand.Execute(null);
            foreach (var (width, height, scale, lang) in new[] { (1360, 820, 100, "zh-CN"), (780, 520, 140, "en-US") })
            {
                window.Width = width;
                window.Height = height;
                vm.SelectLanguageCommand.Execute(lang);
                vm.FontScalePercent = scale;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var root = (FrameworkElement)window.Content;
                var panel = Visuals<Border>(root).Single(b => b.Name == "ReceiptPanel");
                Assert.True(panel.IsVisible && panel.ActualWidth > 250);
                Assert.False(Visuals<Border>(root).Single(b => b.Name == "ImportActions").IsVisible);
                var watermark = Visuals<TextBlock>(root).Single(t => t.Name == "WorkspaceWatermarkText");
                var page = Visuals<Grid>(root).Single(g => g.Name == "PageHost");
                Assert.True(page.TranslatePoint(new Point(0, page.ActualHeight), root).Y <=
                    watermark.TranslatePoint(new Point(0, 0), root).Y + 1);
                Assert.Contains(Visuals<TextBlock>(panel), t => t.Text.Contains(lang == "en-US" ? "2 reused" : "复用 2 项", StringComparison.Ordinal));
                Assert.DoesNotContain(Visuals<TextBlock>(root), t => t.IsVisible && t.Text == vm.LoadedPackPath);
                Assert.False(vm.CanCommitImport);
                Assert.Contains(lang == "en-US" ? "complete" : "完成", vm.LoadedPackSummary);
                if (string.IsNullOrWhiteSpace(dir)) continue;
                Directory.CreateDirectory(dir);
                await Task.Delay(320);
                var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var stream = File.Create(Path.Combine(dir, $"receipt-{width}-{lang}.png"));
                encoder.Save(stream);
            }

            var dismiss = Visuals<Button>(window).Single(b => ReferenceEquals(b.Command, vm.DismissImportReceiptCommand));
            ((IInvokeProvider)new ButtonAutomationPeer(dismiss)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(vm.HasImportReceipt);
            Assert.False(vm.CanCommitImport);
        }
        finally
        {
            vm.SelectLanguageCommand.Execute(previousLanguage);
            vm.FontScalePercent = previousFont;
            window.Close();
        }
    }

    private static MainWindow NewHiddenWindow(MainViewModel vm) => new(vm, enableAutoLoad: false, enableTrayIcon: false)
    {
        Width = 1360, Height = 820, WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
    };

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var desc in Visuals<T>(child)) yield return desc;
        }
    }

    private static async Task SelectPage(Window window, string page)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var radio = Visuals<RadioButton>(window).First(r => r.GroupName == "MainNav" &&
            r.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.ConverterParameter as string == page);
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio)).Select();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    [Fact]
    public void PlayerFlow_responsive_navigation_and_optional_screenshots()
    {
        RunOnStaAndWait(async () =>
        {
            var dir = Environment.GetEnvironmentVariable("L4D2MODS_LAYOUT_DIR");
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            using var data = scope;
            var window = NewHiddenWindow(vm);
            // A Canvas is an unconstrained layout host. The real HWND may be narrower
            // than 1920 DIPs on this monitor. Render its actual WPF content, not the HWND clip.
            var viewport = (FrameworkElement)window.Content;
            window.Content = null;
            window.Content = new Canvas { Children = { viewport } };
            var previousFont = vm.FontScalePercent;
            var previousLanguage = vm.CurrentLanguage;
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                foreach (var (wide, high, scale, language) in new[]
                {
                    (780,520,140,"zh-CN"), (1024,640,125,"en-US"), (1360,820,100,"zh-CN"),
                    (780,520,140,"en-US"), (1600,900,110,"zh-CN"),
                    (1366,768,100,"zh-CN"), (1920,1080,85,"en-US"), (1366,768,140,"en-US"),
                    (780,520,85,"zh-CN"), (1920,1080,140,"zh-CN")
                })
                {
                    if (string.IsNullOrEmpty(dir) && wide != 780) continue;
                    window.Width = wide;
                    window.Height = high;
                    viewport.Width = wide;
                    viewport.Height = high;
                    vm.SelectLanguageCommand.Execute(language);
                    vm.FontScalePercent = scale;
                    foreach (var section in new[] { "Home", "Mods", "Conflicts", "Profiles", "Diagnostics" })
                    {
                        await SelectPage(window, section);
                        Assert.Equal(section, vm.ActiveSection);
                        var root = viewport;
                        Assert.True(root.ActualWidth > 0 && root.ActualHeight > 0);
                        // WPF limits the HWND to the monitor. Explicitly arrange the content at
                        // the requested DIP dimensions so larger snapshots have no empty margins.
                        if (root.ActualWidth != wide || root.ActualHeight != high)
                        {
                            vm.UpdateViewportSize(wide, high);
                            root.Measure(new Size(wide, high));
                            root.Arrange(new Rect(0, 0, wide, high));
                            root.UpdateLayout();
                        }
                        if (section == "Mods")
                        {
                            var list = Visuals<ListBox>(root).First(l => l.Name == "ModListBox" && l.IsVisible);
                            Assert.True(list.ActualWidth > 300 && list.ActualHeight > 65);
                            var searchLabel = language == "en-US" ? "Search mods" : "搜索 MOD";
                            Assert.Contains(Visuals<TextBox>(root), box => box.IsVisible &&
                                System.Windows.Automation.AutomationProperties.GetName(box) == searchLabel);
                            var rowSwitch = Visuals<CheckBox>(list).First(b => b.IsVisible && b.DataContext is ModItemViewModel);
                            Assert.Equal(((ModItemViewModel)rowSwitch.DataContext).DisplayName,
                                System.Windows.Automation.AutomationProperties.GetName(rowSwitch));
                            Assert.Equal(language == "en-US" ? "Enable or disable this mod" : "启用或停用此项",
                                System.Windows.Automation.AutomationProperties.GetHelpText(rowSwitch));
                            Assert.Contains(Visuals<TextBlock>(list), t => t.IsVisible && t.ActualWidth > 145);
                        }
                        if (section == "Profiles")
                        {
                            Assert.Contains(Visuals<ListBox>(root), l => l.IsVisible && l.ActualHeight > 100);
                        }
                        if (string.IsNullOrEmpty(dir)) continue;
                        Directory.CreateDirectory(dir);
                        var name = $"{wide}-{scale}-{language}-{section}";
                        await Task.Delay(260);
                        window.UpdateLayout();
                        void Capture(string label)
                        {
                            vm.UpdateViewportSize(wide, high);
                            root.Measure(new Size(wide, high));
                            root.Arrange(new Rect(0, 0, wide, high));
                            root.UpdateLayout();
                            Assert.Equal(wide, root.ActualWidth);
                            Assert.Equal(high, root.ActualHeight);
                            var bitmap = new RenderTargetBitmap(wide, high, 96, 96, PixelFormats.Pbgra32);
                            bitmap.Render(root);
                            var edge = new byte[4];
                            bitmap.CopyPixels(new Int32Rect(wide - 4, high / 2, 1, 1), edge, 4, 0);
                            Assert.True(edge[3] > 0, $"Clipped right edge: {label}");
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var image = File.Create(Path.Combine(dir, label + ".png"));
                            encoder.Save(image);
                        }
                        Capture(name);
                        if (section == "Home" && wide == 1360)
                        {
                            var initialTheme = vm.CurrentTheme;
                            foreach (var theme in ThemeService.AllPresets)
                            {
                                vm.SelectThemeCommand.Execute(theme.Id);
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                window.UpdateLayout();
                                Capture($"theme-{theme.Id}");
                                Assert.Equal(theme.Id, vm.CurrentTheme);
                            }
                            vm.SelectThemeCommand.Execute(initialTheme);
                        }
                        if (section == "Conflicts" && vm.IsCompactWindow)
                        {
                            var outer = Visuals<ScrollViewer>(root).First(x => x.IsVisible && x.Name == "WorkspaceScroll");
                            Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.None));
                            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                            Assert.True(outer.VerticalOffset > 0);
                            Capture(name + "-matrix");
                            outer.ScrollToTop();
                        }
                        if (section == "Home" && wide is 780 or 1360)
                        {
                            vm.OpenNewProfileEditorCommand.Execute(null);
                            await Task.Delay(360);
                            Capture(name + "-editor");
                            vm.CloseProfileEditorCommand.Execute(null);
                            vm.ToggleCommandPaletteCommand.Execute(null);
                            await Task.Delay(360);
                            Capture(name + "-commands");
                            vm.Palette.Close();
                        }
                        if (section == "Mods" && vm.IsCompactWindow)
                        {
                            vm.ToggleLibraryDrawerCommand.Execute(null);
                            await Task.Delay(260);
                            Capture(name + "-inspector");
                            vm.ToggleLibraryDrawerCommand.Execute(null);
                        }
                        if (section == "Profiles")
                        {
                            if (vm.IsShareStacked)
                            {
                                var jump = Visuals<Button>(root).First(b => b.IsVisible && b.Name == "JumpExport");
                                ((IInvokeProvider)new ButtonAutomationPeer(jump)).Invoke();
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                var outer = Visuals<ScrollViewer>(root).First(x => x.IsVisible && x.Name == "WorkspaceScroll");
                                Assert.True(outer.VerticalOffset > 0);
                                Capture(name + "-export");
                                outer.ScrollToTop();
                            }
                            vm.ShareSubTab = "Import";
                            await Task.Delay(260);
                            Capture(name + "-import");
                            vm.ShareSubTab = "Export";
                        }
                        if (section == "Diagnostics")
                        {
                            var switcher = Visuals<CheckBox>(root).First(b => b.Name == "AutoSyncSwitch");
                            Assert.False(switcher.IsChecked);
                            var jump = Visuals<Button>(root).First(b => b.IsVisible && b.Tag is FrameworkElement { Name: "HealthSection" });
                            ((IInvokeProvider)new ButtonAutomationPeer(jump)).Invoke();
                            await Task.Delay(260);
                            Capture(name + "-health");
                            var scroll = Visuals<ScrollViewer>(root).First(s => s.Name == "SettingsScroll");
                            Assert.True(scroll.VerticalOffset > 100);
                            scroll.ScrollToTop();
                        }
                        var clipped = Visuals<TextBlock>(root).Where(t => t.IsVisible && t.Text.Length > 0
                            && (t.ActualWidth < 2 || t.ActualHeight < 2 || t.DesiredSize.Width > t.ActualWidth + 8))
                            .Select(t => t.Text.ReplaceLineEndings(" ")).Distinct();
                        File.AppendAllText(Path.Combine(dir,"layout.log"), $"{name} {root.ActualWidth}x{root.ActualHeight} body={Application.Current.Resources["FontSize.Body"]} max={Visuals<TextBlock>(root).Where(t => t.IsVisible).Max(t => t.FontSize)} | {string.Join(" / ",clipped)}\n");
                    }
                }
            }
            finally
            {
                vm.FontScalePercent = previousFont;
                vm.SelectLanguageCommand.Execute(previousLanguage);
                window.Close();
            }
        });
    }

    [Fact]
    public void Missing_loadout_and_empty_search_never_stage_unrelated_mods()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                Assert.False(vm.Capabilities.Single(c => c.Code == "L4D2").Usable);
                var missing = new ModProfile { Id = "absent", Name = "missing",
                    States = new Dictionary<string, bool> { ["absent.vpk"] = true } };
                vm.SwitchProfileToDraftCommand.Execute(missing);
                Assert.False(vm.HasPendingChanges);
                Assert.Null(vm.PendingProfile);
                vm.SearchText = "not-a-real-mod-12345";
                Assert.Empty(vm.FilteredMods);
                Assert.Null(vm.SelectedMod);
                vm.ClearFiltersCommand.Execute(null);
                Assert.NotNull(vm.SelectedMod);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Reordering_can_be_undone_and_does_not_leave_a_false_success_receipt()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                vm.SelectedMod = vm.FilteredMods.Single(m => m.WorkshopId == "8100002");
                await vm.MoveSelectedModToTopCommand.ExecuteAsync(null);
                Assert.True(vm.CanUndoLastApply);
                Assert.True(vm.IsApplyReceiptVisible);
                await vm.RevertLastApplyCommand.ExecuteAsync(null);
                Assert.False(vm.IsApplyReceiptVisible);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Updates_shortcut_resets_stale_filters_and_opens_the_matching_list()
    {
        StaTestRunner.Run(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            try
            {
                vm.SearchText = "nothing-matches";
                vm.UpdateViewportSize(780, 520);
                vm.IsLibraryDrawerOpen = true;
                vm.ViewWorkshopUpdatesCommand.Execute(null);
                Assert.Equal("Mods", vm.ActiveSection);
                Assert.False(vm.IsLibraryDrawerOpen);
                Assert.True(vm.OnlyHasUpdate);
                Assert.NotEmpty(vm.FilteredMods);
                Assert.All(vm.FilteredMods, m => Assert.True(m.HasRemoteUpdate));
            }
            finally { vm.ShutdownOnExit(); scope.Dispose(); }
        });
    }

    [Fact]
    public void Nested_lists_only_pass_wheel_to_an_outer_view_when_their_edge_is_reached()
    {
        StaTestRunner.Run(() =>
        {
            var child = new Border { Height = 600 };
            var inner = new ScrollViewer { Content = child, Height = 180 };
            var outer = new ScrollViewer { Content = new StackPanel { Children = { inner, new Border { Height = 400 } } } };
            var window = new Window { Width = 480, Height = 340, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false, Content = outer };
            try
            {
                window.Show();
                window.UpdateLayout();
                Assert.Null(WorkspaceNavigation.ScrollParent(child, -120));
                inner.ScrollToBottom();
                window.UpdateLayout();
                Assert.Same(outer, WorkspaceNavigation.ScrollParent(child, -120));
                Assert.Null(WorkspaceNavigation.ScrollParent(child, 120));
                outer.ScrollToBottom();
                inner.ScrollToTop();
                window.UpdateLayout();
                Assert.Same(outer, WorkspaceNavigation.ScrollParent(child, 120));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Navigation_shortcuts_and_F6_respect_modal_focus_and_restore_the_list()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(24);
            using var data = scope;
            var window = NewHiddenWindow(vm);
            try
            {
                window.Width = 780;
                window.Height = 520;
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(window.TryNavigateWorkspace(Key.D2, ModifierKeys.Control));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("Mods", vm.ActiveSection);
                Assert.False(vm.IsLibraryDrawerOpen);
                Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.None));
                Assert.True(vm.IsLibraryDrawerOpen);
                Assert.True(window.TryNavigateWorkspace(Key.F6, ModifierKeys.Shift));
                Assert.False(vm.IsLibraryDrawerOpen);
                vm.ToggleCommandPaletteCommand.Execute(null);
                Assert.False(window.TryNavigateWorkspace(Key.D5, ModifierKeys.Control));
                Assert.Equal("Mods", vm.ActiveSection);
                vm.Palette.Close();
                Assert.True(window.TryNavigateWorkspace(Key.NumPad5, ModifierKeys.Control));
                Assert.Equal("Diagnostics", vm.ActiveSection);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saving_or_cancelling_the_editor_preserves_share_state(bool save)
    {
        StaTestRunner.Run(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(24);
            using var data = scope;
            try
            {
                vm.ClearAllPickedForProfileCommand.Execute(null);
                var selected = vm.FilteredMods[1];
                selected.IsPickedForProfile = true;
                vm.ProfilePickerSearch = selected.DisplayName;
                vm.ProfilePickerFilter = "Picked";
                vm.OpenNewProfileEditorCommand.Execute(null);
                Assert.True(vm.IsProfileEditorOpen);
                vm.NewProfileName = "Temporary loadout";
                vm.PickFromCurrentEnabledCommand.Execute(null);
                if (save) vm.SavePickedAsProfileCommand.Execute(null);
                else vm.CloseTopModal();
                Assert.False(vm.IsProfileEditorOpen);
                Assert.Equal(1, vm.PickedModCount);
                Assert.Equal("Picked", vm.ProfilePickerFilter);
                Assert.Equal(selected.DisplayName, vm.ProfilePickerSearch);
                Assert.Same(selected, Assert.Single(vm.ProfilePickerMods));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Changed_filter_and_share_exclusions_do_not_edit_disk_or_other_selections()
    {
        StaTestRunner.Run(() =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            using var data = scope;
            try
            {
                var disk = vm.FilteredMods.Count(m => m.DiskEnabled);
                Assert.Equal($"{disk} → {vm.EnabledModCount}", vm.EnabledComparison);
                var broken = vm.FilteredMods.First(m => m.HasEffectiveProblem);
                broken.IsPickedForProfile = true;
                var before = vm.PickedModCount;
                var problems = vm.PickedBrokenModCount;
                var pending = vm.PendingChangeCount;
                vm.UnpickBrokenForExportCommand.Execute(null);
                Assert.False(broken.IsPickedForProfile);
                Assert.Equal(before - problems, vm.PickedModCount);
                Assert.Equal(pending, vm.PendingChangeCount);
                vm.OnlyModified = true;
                Assert.Equal(pending, vm.FilteredMods.Count);
                Assert.All(vm.FilteredMods, item => Assert.True(item.IsModified));
                vm.DiscardDraftCommand.Execute(null);
                Assert.Empty(vm.FilteredMods);
                Assert.Equal(disk.ToString(), vm.EnabledComparison);
                vm.ClearFiltersCommand.Execute(null);
                Assert.Equal(120, vm.FilteredMods.Count);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Unresolved_or_updated_sources_cannot_be_used_by_imported_order_and_patches()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                var a = MakeWorkshopItem("8100001", "A", env.ModAVpkPath);
                var b = MakeWorkshopItem("8100002", "B", env.ModBVpkPath);
                var manifest = new ModPackManifest
                {
                    SchemaVersion = 2, Items = [a, b], LoadOrder = [b.Key, a.Key],
                    OverrideRules = [new ModPackOverrideRule { WinnerKey = b.Key,
                        ConflictPaths = ["materials/weapons/skin.vmt"] }],
                };
                var partial = vm.ApplyImportedV2OrderAndOverrides(env.Installation, manifest, false, false,
                    new Dictionary<string, string> { [a.Key] = @"workshop\8100001.vpk" });
                Assert.False(partial.OrderApplied);
                Assert.Equal(1, partial.SkippedOverrideRuleCount);
                Assert.Equal(0, partial.AppliedOverrideRuleCount);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
                File.AppendAllText(env.ModBVpkPath, "external change");
                var different = vm.ApplyImportedV2OrderAndOverrides(env.Installation, manifest with { LoadOrder = null }, false, false);
                Assert.Equal(1, different.SkippedOverrideRuleCount);
                Assert.Equal(0, different.AppliedOverrideRuleCount);
                Assert.False(File.Exists(Path.Combine(env.Installation.AddonsRoot, ConflictOverrideService.PatchFileName)));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Palette_hit_scrolls_to_last_virtualized_mod_and_keeps_compatible_filters()
    {
        RunOnStaAndWait(async () =>
        {
            var (vm, scope) = MainViewModel.CreateDemoViewModel(120);
            using var data = scope;
            var window = NewHiddenWindow(vm);
            try
            {
                window.Show();
                await SelectPage(window, "Mods");
                var last = vm.FilteredMods[^1];
                vm.SearchText = "should not match any demo item";
                vm.OnlyModified = true;
                Assert.Empty(vm.FilteredMods);
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.Palette.Query = last.StableKey;
                var hit = Assert.Single(vm.Palette.FilteredEntries, e => e.Id == $"mod:{last.StableKey}");
                vm.Palette.ExecuteEntryCommand.Execute(hit);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var list = Visuals<ListBox>(window).Single(l => l.Name == "ModListBox");
                Assert.Same(last, list.SelectedItem);
                Assert.Empty(vm.Palette.FilteredEntries);
                var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(last));
                var pos = row.TranslatePoint(new Point(0, 0), list);
                Assert.True(pos.Y < list.ActualHeight && pos.Y + row.ActualHeight > 0, $"row {pos.Y}, viewport {list.ActualHeight}");

                vm.OnlyHasUpdate = true;
                var updated = vm.FilteredMods.Last();
                vm.SearchText = "this search excludes everything";
                vm.OpenCommandPaletteCommand.Execute(null);
                vm.Palette.Query = updated.StableKey;
                vm.Palette.ExecuteEntryCommand.Execute(vm.Palette.FilteredEntries.Single(e => e.Id == $"mod:{updated.StableKey}"));
                Assert.True(vm.OnlyHasUpdate);
                Assert.Empty(vm.SearchText);
                Assert.Same(updated, vm.SelectedMod);
                vm.Palette.ExecuteEntryCommand.Execute(hit);
                Assert.Same(updated, vm.SelectedMod);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Manual_recovery_check_explains_unreadable_records_and_can_be_retried()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var root = Path.Combine(env.RootDir, "appdata", "work");
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
            var before = File.ReadAllBytes(env.Installation.AddonListPath);
            var blocked = Path.Combine(root, "library-journal");
            Directory.CreateDirectory(root);
            File.WriteAllText(blocked, "player file");
            try
            {
                await vm.InspectStartupRecoveryNowCommand.ExecuteAsync(null);
                Assert.True(vm.IsStartupRecoveryDialogOpen);
                Assert.False(vm.HasAutoRecoverableStartupItems);
                Assert.Contains("未完成", Assert.Single(vm.StartupRecoveryItems).Summary);
                Assert.Equal("player file", File.ReadAllText(blocked));
                vm.DismissStartupRecoveryDialogCommand.Execute(null);
                File.Move(blocked, blocked + ".saved");
                await vm.InspectStartupRecoveryNowCommand.ExecuteAsync(null);
                Assert.False(vm.HasPendingStartupRecovery);
                Assert.False(vm.IsStartupRecoveryDialogOpen);
                Assert.Equal(Tone.Ok, vm.ToastTone);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Diagnostics_index_check_rereads_unchanged_timestamps_without_editing_game_files()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var window = NewHiddenWindow(vm);
            try
            {
                VpkPatchWriter.WriteVpk1(env.ModAVpkPath, new Dictionary<string, byte[]> { ["sound/old.wav"] = "old"u8.ToArray() });
                var stamp = File.GetLastWriteTimeUtc(env.ModAVpkPath);
                var size = new FileInfo(env.ModAVpkPath).Length;
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var baseline = File.ReadAllBytes(env.Installation.AddonListPath);
                VpkPatchWriter.WriteVpk1(env.ModAVpkPath, new Dictionary<string, byte[]> { ["sound/new.wav"] = "new"u8.ToArray() });
                File.SetLastWriteTimeUtc(env.ModAVpkPath, stamp);
                Assert.Equal(size, new FileInfo(env.ModAVpkPath).Length);
                var payload = File.ReadAllBytes(env.ModAVpkPath);
                window.Show();
                await SelectPage(window, "Diagnostics");
                var button = Visuals<Button>(window).Single(b => b.Name == "VerifyIndexButton");
                Assert.True(button.IsEnabled && button.IsVisible);
                ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Assert.IsAssignableFrom<Task>(vm.VerifyLibraryIndexCommand.ExecutionTask);
                Assert.Equal(1, vm.LatestScanTelemetry!.DigestMismatched);
                Assert.True(vm.LatestScanTelemetry.DigestVerified >= 2);
                Assert.False(vm.IsBusy);
                Assert.False(vm.IsVerifyingIndex);
                await vm.RefreshAllAsync();
                Assert.Equal(0, vm.LatestScanTelemetry.PhysicalVpkOpens);
                Assert.Equal(baseline, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.Equal(payload, File.ReadAllBytes(env.ModAVpkPath));
            }
            finally { window.Close(); }
        });
    }

    private sealed class PausedVerificationScanner : ILibraryScanCoordinator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default)
        {
            if (request.VerifyDigests)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await new LibraryScanCoordinator().ScanAsync(request with
            {
                DatabasePath = Path.Combine(request.Installation.InstallRoot, "isolated.db"),
            }, cancellationToken);
        }
    }

    [Fact]
    public void Canceling_an_index_check_preserves_selection_and_the_pending_draft()
    {
        RunOnStaAndWait(async () =>
        {
            var scanner = new PausedVerificationScanner();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(scanner);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var baseline = File.ReadAllBytes(env.Installation.AddonListPath);
                var item = vm.SelectedMod!;
                item.DraftEnabled = !item.DiskEnabled;
                var checking = vm.VerifyLibraryIndexCommand.ExecuteAsync(null);
                await scanner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.True(vm.IsVerifyingIndex);
                vm.VerifyLibraryIndexCancelCommand.Execute(null);
                await checking;
                Assert.False(vm.IsBusy);
                Assert.False(vm.IsVerifyingIndex);
                Assert.Same(item, vm.SelectedMod);
                Assert.True(item.IsModified);
                Assert.True(vm.HasPendingChanges);
                Assert.Equal(baseline, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    private sealed class SimulatedSubscriptions : ISteamUgcClient, IDialogService
    {
        public bool Confirm { get; set; }
        public int Confirmations { get; private set; }
        public List<ulong> Requests { get; } = [];
        public bool TryInit(uint appId, out string? error) { error = null; return appId == 550; }
        public ulong? GetCurrentUserSteamId64() => 76561198000000088UL;
        public void PumpCallbacks() { }
        public uint GetItemState(ulong id) => 0;
        public void Shutdown() { }
        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
        {
            Confirmations++;
            Assert.Equal(ConfirmDefaultFocus.Cancel, request.EffectiveDefaultFocus);
            Assert.Contains("8100003", request.DetailText);
            return Task.FromResult(Confirm ? ConfirmResult.Primary : ConfirmResult.Cancel);
        }
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct) =>
            throw new InvalidOperationException();
        public Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct)
        {
            Requests.Add(id);
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        }
    }

    [Fact]
    public void Workshop_batch_must_be_confirmed_and_success_is_not_resent_before_refresh()
    {
        RunOnStaAndWait(async () =>
        {
            var service = new SimulatedSubscriptions();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(steamClient: service, dialogService: service);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var pack = Path.Combine(env.RootDir, "missing.l4d2mods.json");
                var manifest = new ModPackManifest
                {
                    Name = "Missing Workshop fixture", SchemaVersion = 2, PackId = "test-missing",
                    Items = [MakeWorkshopItem("8100003", "Missing item", env.ModAVpkPath) with
                    {
                        Members = [new ModPackMember
                        {
                            Name = "8100003.vpk", Role = "vpk", Bytes = 24681357, Sha256 = new string('e', 64)
                        }]
                    }],
                };
                File.WriteAllText(pack, JsonSerializer.Serialize(manifest, ManifestJson));
                await vm.LoadPackForImportAsync(pack);
                Assert.True(vm.HasSubscribableItems, vm.LoadedPackSummary);
                await vm.SubscribeMissingOnSteamCommand.ExecuteAsync(null);
                Assert.Empty(service.Requests);
                service.Confirm = true;
                await vm.SubscribeMissingOnSteamCommand.ExecuteAsync(null);
                Assert.Equal([8100003UL], service.Requests.ToArray());
                Assert.False(vm.HasSubscribableItems);
                Assert.NotNull(vm.SubscriptionNotice);
                await vm.SubscribeMissingOnSteamCommand.ExecuteAsync(null);
                Assert.Single(service.Requests);
                Assert.Equal(2, service.Confirmations);
                vm.ClearLoadedPackCommand.Execute(null);
                Assert.Null(vm.SubscriptionNotice);
                Assert.False(vm.IsBusy);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Launch_waits_for_a_real_process_and_allows_retry_only_after_timeout()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Empty(env.Shell.Opened);
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.True(vm.IsLaunchPending);
                Assert.NotEqual(Tone.Ok, vm.ToastTone);
                Assert.False(vm.CanLaunchGame);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Single(env.Shell.Opened);
                vm.ObserveGameLaunch(System.Environment.TickCount64 + 46000);
                Assert.False(vm.IsLaunchPending);
                Assert.True(vm.CanLaunchGame);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                await vm.LaunchGameCommand.ExecuteAsync(null);
                Assert.Equal(2, env.Shell.Opened.Count);
                vm.ObserveRunningCopy(matches: true);
                Assert.False(vm.IsLaunchPending);
                Assert.False(vm.CanLaunchGame);
                Assert.Equal(Tone.Ok, vm.ToastTone);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PatchGuard_a_new_import_or_another_writer_invalidates_the_old_undo(bool viaImport) =>
        WithPatchScenario(async (env, _) =>
        {
            var vm = env.ViewModel;
            await vm.RequestOverridePatchForAsync(PatchConflict(vm), PatchSource(vm).StableKey);
            var undo = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(vm.LatestPatchReceipt?.UndoRuleCommand);
            var manifest = new ModPackManifest
            {
                SchemaVersion = 2, PackId = "replacement", Name = "Replacement",
                Items = new[] { MakeWorkshopItem("8100001", "Mod A", env.ModAVpkPath),
                    MakeWorkshopItem("8100002", "Mod B", env.ModBVpkPath) },
                OverrideRules = new[]
                {
                    new ModPackOverrideRule { WinnerKey = "workshop:8100001", ConflictPaths = new[] { "materials/weapons/skin.vmt" } },
                    new ModPackOverrideRule { WinnerKey = "workshop:8100002", ConflictPaths = new[] { "materials/weapons/skin.vmt" } },
                },
            };
            if (viaImport)
            {
                var path = Path.Combine(env.RootDir, "mixed.l4d2mods.json");
                File.WriteAllText(path, JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false));
                await vm.LoadPackForImportAsync(path);
                Assert.True(vm.CanCommitImport);
                await vm.CommitLoadedPackCommand.ExecuteAsync(null);
                Assert.Null(vm.LatestPatchReceipt);
                Assert.True(vm.LastImportReceipt!.RequiresAttention);
                Assert.Equal(1, vm.LastImportReceipt.RulesApplied);
            }
            else
            {
                var outcome = vm.ApplyImportedV2OrderAndOverrides(env.Installation, manifest, false, false);
                Assert.Equal(1, outcome.AppliedOverrideRuleCount);
                Assert.Equal(1, outcome.SkippedOverrideRuleCount);
                Assert.True(outcome.HasProblems);
                Assert.NotEmpty(outcome.Warnings);
            }
            var expected = File.ReadAllBytes(PatchFile(env));
            await undo.ExecuteAsync(null);
            Assert.Equal(expected, File.ReadAllBytes(PatchFile(env)));
        });

    [Fact]
    public void Diagnostics_screen_reader_labels_follow_language_changes()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var language = vm.CurrentLanguage;
            var window = NewHiddenWindow(vm);
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                window.Show();
                await SelectPage(window, "Diagnostics");
                var panel = window.SettingsWorkspace;
                foreach (var locale in new[] { "zh-CN", "en-US", "zh-CN" })
                {
                    await Language(vm, locale);
                    panel.UpdateLayout();
                    var sliders = Visuals<Slider>(panel).ToArray();
                    var font = Assert.Single(sliders, s => s.Minimum == 85 && s.Maximum == 140);
                    Assert.Equal((string)panel.FindResource("Str.Diag.FontSizeTitle"), new SliderAutomationPeer(font).GetName());
                    Assert.All(sliders, s => Assert.False(string.IsNullOrWhiteSpace(new SliderAutomationPeer(s).GetName())));
                    var box = Assert.Single(Visuals<TextBox>(panel), t =>
                        t.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "CustomLaunchArguments");
                    Assert.Equal((string)panel.FindResource("Str.Hint.CustomArgs"), new TextBoxAutomationPeer(box).GetName());
                    var themes = Visuals<Button>(panel).Where(b => b.DataContext is ThemePresetItemViewModel).ToArray();
                    Assert.NotEmpty(themes);
                    foreach (var button in themes)
                    {
                        var preset = (ThemePresetItemViewModel)button.DataContext;
                        Assert.Equal(preset.DisplayName, new ButtonAutomationPeer(button).GetName());
                        Assert.Equal(preset.Description, button.ToolTip);
                        if (locale == "en-US") EnglishOnly(preset.Description);
                        else Assert.Equal(preset.Preset.Description, button.ToolTip);
                    }
                    var rows = Visuals<ItemsControl>(panel).SelectMany(list => list.Items.Cast<object>())
                        .Where(item => item is ThemePresetItemViewModel or CapabilityRowViewModel or UpdateComponent).ToList();
                    Assert.Contains(rows, row => row is UpdateComponent);
                    Assert.Contains(rows, row => row is CapabilityRowViewModel);
                    Assert.All(rows, row => Assert.DoesNotContain("L4D2Mods.Desktop.ViewModels.", row.ToString()));
                }
            }
            finally
            {
                await Language(vm, language);
                window.Close();
            }
        });
    }
}
