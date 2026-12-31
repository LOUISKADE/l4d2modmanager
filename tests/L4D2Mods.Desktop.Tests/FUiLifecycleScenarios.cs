using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    [Theory]
    [InlineData("switch")]
    [InlineData("load")]
    [InlineData("apply")]
    [InlineData("play")]
    public void FUi_failed_profile_save_preserves_prior_draft_and_retry_works(string route)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var profile = OneItemLoadout();
                var path = Path.Combine(env.RootDir, "appdata", "workspace_state.json");
                var original = File.ReadAllBytes(env.Installation.AddonListPath);
                var command = route switch
                {
                    "switch" => vm.SwitchProfileToDraftCommand,
                    "load" => vm.LoadProfileToDraftCommand,
                    "apply" => vm.ApplyProfileDirectlyCommand,
                    _ => vm.PlayWithProfileCommand,
                };
                using (var held = WriteLock.TryAcquire(path, "hold-workspace"))
                {
                    Assert.True(held.IsHeld);
                    await command.ExecuteAsync(profile);
                    Assert.Empty(env.Shell.Opened);
                    Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
                    Assert.Null(vm.PendingProfile);
                    Assert.False(vm.HasPendingChanges);
                    Assert.All(vm.FilteredMods, m => Assert.True(m.DraftEnabled));
                }
                await command.ExecuteAsync(profile);
                if (route is "apply" or "play")
                {
                    Assert.False(vm.HasPendingChanges);
                    Assert.NotEqual(original, File.ReadAllBytes(env.Installation.AddonListPath));
                    Assert.Equal(route == "play", env.Shell.Opened.Count > 0);
                }
                else
                {
                    Assert.Same(profile, vm.PendingProfile);
                    Assert.Equal(1, vm.PendingChangeCount);
                    await vm.ApplyDraftCommand.ExecuteAsync(null);
                    Assert.False(vm.HasPendingChanges);
                }
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Theory]
    [InlineData("index")]
    [InlineData("launch")]
    [InlineData("typing")]
    [InlineData("toggle")]
    [InlineData("share")]
    public void FUi_explicit_work_root_applies_to_default_services_and_launch_preferences(string scenario)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var previous = Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
            var other = Directory.CreateDirectory(Path.Combine(env.RootDir, "default")).FullName;
            var work = Path.Combine(env.RootDir, "custom");
            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", other);
            var game = env.Installation;
            var prefs = new UiPreferencesStore(Path.Combine(work, UiPreferencesStore.FileName));
            var vm = new MainViewModel(null, workDirectory: work,
                detectGame: _ => new GameDetectionResult
                {
                    GameRunState = GameRunState.NotRunning, Candidates = [game], Preferred = game,
                    SteamRoot = env.RootDir, Account = new AccountScope(), Diagnostics = [],
                },
                fetchWorkshopMetadata: (_, _) => Task.FromResult(new WorkshopSyncResult
                {
                    NetworkSucceeded = true, Requested = 0, UpdatedCount = 0,
                    Items = new Dictionary<string, WorkshopItemMetadata>(),
                }),
                watchController: env.Watcher, shellService: env.Shell, dialogService: new AutoConfirmDialogService());
            try
            {
                Assert.Equal(work, vm.DataRootPathText);
                if (scenario == "share")
                {
                    await vm.LoadAndIndexAsync(game.InstallRoot);
                    vm.ShareQuickInputText = ShareCodeCodec.Encode(new ShareCodePayload
                    {
                        Name = "isolated", WorkshopIds = ["8100001", "8100002"],
                    });
                    await vm.ImportFromShareCodeOrCollectionCommand.ExecuteAsync(null);
                    Assert.Single(Directory.GetFiles(Path.Combine(work, "imported-manifests"), "*.l4d2mods.json"));
                }
                if (scenario == "index")
                {
                    await vm.LoadAndIndexAsync(game.InstallRoot);
                    Assert.Equal(Path.Combine(work, "catalog.db"), vm.DatabasePathText);
                    Assert.True(File.Exists(vm.DatabasePathText));
                }
                if (scenario == "launch")
                {
                    vm.AutoSyncWorkshop = true;
                    vm.LaunchEnableConsole = true;
                    Assert.True(prefs.Load().AutoSyncWorkshop);
                    Assert.True(prefs.Load().LaunchEnableConsole);
                }
                if (scenario == "toggle")
                {
                    vm.CustomLaunchArguments = "-tickrate 60";
                    vm.LaunchHighPriority = true;
                    var saved = prefs.Load();
                    Assert.True(saved.LaunchHighPriority);
                    Assert.Equal("-tickrate 60", saved.CustomLaunchArguments);
                }
                if (scenario == "typing")
                {
                    foreach (var c in "-tickrate") vm.CustomLaunchArguments += c;
                    Assert.Empty(new UiPreferencesStore().Load().CustomLaunchArguments);
                    Assert.Empty(prefs.Load().CustomLaunchArguments);
                }
            }
            finally
            {
                vm.ShutdownOnExit();
                Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", previous);
                env.ViewModel.ShutdownOnExit();
            }
            if (scenario is "typing" or "toggle") Assert.False(File.Exists(prefs.ResolvedFilePath + ".bak"));
            if (scenario == "typing") Assert.Equal("-tickrate", prefs.Load().CustomLaunchArguments);
            Assert.Empty(Directory.EnumerateFiles(other, "*", SearchOption.AllDirectories));
        });
    }

    [Fact]
    public void FUi_rejected_profile_never_replaces_previous_personal_edit_or_the_retry_snapshot()
    {
        RunOnStaAndWait(async () =>
        {
            var account = WorkshopTestAccount(101);
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(readSessionAccount: _ => account);
            var vm = env.ViewModel;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                await vm.ReviewAccountCommand.ExecuteAsync(null);
                var original = new ModProfile
                {
                    Id = "original", Name = "original",
                    States = new Dictionary<string, bool> { ["workshop/8100002.vpk"] = true },
                };
                await vm.LoadProfileToDraftCommand.ExecuteAsync(original);
                Assert.Same(original, vm.PendingProfile);
                var store = PersonalDraft(env, account);
                var before = File.ReadAllBytes(store.FilePath);
                var replacement = OneItemLoadout();
                using (var locked = WriteLock.TryAcquire(store.FilePath, "held-personal-draft"))
                {
                    Assert.True(locked.IsHeld);
                    await vm.ApplyProfileDirectlyCommand.ExecuteAsync(replacement);
                    Assert.Same(original, vm.PendingProfile);
                    Assert.False(vm.PendingProfileDiverged);
                    Assert.Equal(1, vm.PendingChangeCount);
                    Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                    Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
                    Assert.Equal(before, File.ReadAllBytes(store.FilePath));
                }
                vm.FlushWorkspaceBeforeExit();
                var persisted = store.LoadForInstallation(env.RootDir).Snapshot!.DraftOverrides;
                Assert.False(persisted["workshop:8100001"]);
                Assert.DoesNotContain("workshop:8100002", persisted.Keys);
                await vm.ApplyProfileDirectlyCommand.ExecuteAsync(replacement);
                Assert.False(vm.HasPendingChanges);
                Assert.True(vm.FilteredMods.Single(m => m.WorkshopId == "8100001").DraftEnabled);
                Assert.False(vm.FilteredMods.Single(m => m.WorkshopId == "8100002").DraftEnabled);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void FUi_private_export_prompt_tracks_language_without_resetting_confirmation() =>
        WithDraftLibrary(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            vm.LatestCrashReport = SampleDiagnosticReport();
            dialog.ForwardTo = vm.Confirm;
            var pending = vm.ExportFullCrashReportCommand.ExecuteAsync(null);
            await dialog.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("Export a report with raw logs?", vm.Confirm.Title);
            await Language(vm, "zh-CN");
            Assert.Equal("导出含原始日志的完整报告？", vm.Confirm.Title);
            Assert.True(vm.Confirm.IsOpen);
            vm.Confirm.CancelCommand.Execute(null);
            await pending;
            Assert.False(vm.Confirm.IsOpen);
        });
}
