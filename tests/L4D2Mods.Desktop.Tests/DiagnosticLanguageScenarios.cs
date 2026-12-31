using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Desktop.Views.Diagnostics;
using L4D2Mods.Desktop.Views.Modals;
using L4D2Mods.Infrastructure.Diagnostics;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private static CrashDiagnosisReport SampleDiagnosticReport() => new()
    {
        ReportId = "demo-1248",
        CapturedUtc = new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero),
        IsAbnormalExit = false,
        PrimaryCauseTitle = "游戏正常退出（发现非致命资源告警）",
        PrimaryCauseExplanation = "控制台日志存在告警。",
        SuggestedAction = "请检查贴图。",
        KeyErrorLines = ["中文原始日志 demo.vtf"],
        ConsoleLogTail = [],
        EnabledModNames = ["用户命名"],
        SuspectMods = [new CrashSuspectMod
        {
            StableKey = "fixture", DisplayName = "用户命名", MatchedPaths = ["demo.vtf"],
            Reason = "崩溃前引擎报错提到的 1 个资源文件由此 MOD 提供",
        }],
    };

    [Theory]
    [InlineData("same")]
    [InlineData("different")]
    [InlineData("broken")]
    public void Only_the_current_library_restores_a_usable_report_and_raw_details_never_carry_over(string state)
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var dir = Directory.CreateDirectory(Path.Combine(env.RootDir, "appdata", "work", "crash-reports"));
            var analyzer = new CrashAnalyzer(dir.FullName);
            var saved = SampleDiagnosticReport() with
            {
                InstallationRoot = state == "different" ? "elsewhere" : GameInstallation.NormalizeInstallRoot(env.RootDir)
            };
            var record = state == "broken" ? saved with { SuspectMods = null! } : saved;
            File.WriteAllText(analyzer.LatestReportPath, System.Text.Json.JsonSerializer.Serialize(record));
            try
            {
                Assert.Equal(state != "broken", analyzer.LoadLatest() is not null);
                await vm.LoadAndIndexAsync(env.RootDir);
                Assert.Equal(state == "same", vm.HasLatestCrashReport);
                if (state != "same") return;
                Assert.Equal(saved.ReportId, vm.LatestCrashReport!.ReportId);
                vm.IsCrashRawLogExpanded = true;
                vm.OpenCrashDialogCommand.Execute(null);
                Assert.False(vm.IsCrashRawLogExpanded);
                vm.IsCrashRawLogExpanded = true;
                vm.LatestCrashReport = saved with { ReportId = "second", KeyErrorLines = ["private B"] };
                Assert.False(vm.IsCrashRawLogExpanded);
                vm.IsCrashRawLogExpanded = true;
                vm.CloseCrashDialogCommand.Execute(null);
                Assert.False(vm.IsCrashRawLogExpanded);
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Diagnostics352_sampled_console_discloses_partial_counts_in_both_languages_without_changing_log_data()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                var saved = SampleDiagnosticReport() with { IsConsoleSampled = true };
                vm.LatestCrashReport = saved;
                await Language(vm, "zh-CN");
                Assert.Contains("分段取样", vm.LatestCrashRawLogText, StringComparison.Ordinal);
                await Language(vm, "en-US");
                Assert.Contains("Sampled log", vm.LatestCrashRawLogText, StringComparison.Ordinal);
                Assert.Equal("中文原始日志 demo.vtf", Assert.Single(saved.KeyErrorLines));
                vm.LatestCrashReport = saved with { IsConsoleSampled = false };
                Assert.Equal("中文原始日志 demo.vtf", vm.LatestCrashRawLogText);
            }
            finally { await Language(vm, previous); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void Diagnostics352_matched_resource_details_and_disable_action_are_bound_to_the_current_library()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var language = vm.CurrentLanguage;
            try
            {
                await vm.LoadAndIndexAsync(env.RootDir);
                var mod = vm.FilteredMods[0];
                var before = File.ReadAllBytes(env.Installation.AddonListPath);
                var sample = SampleDiagnosticReport();
                var suspect = sample.SuspectMods[0] with
                {
                    StableKey = mod.StableKey, StatFingerprint = mod.Mod.StatFingerprint,
                    ResourceWarnings = [new(ResourceWarningKind.FullWidthBrace, "materials/test.vmt")],
                };
                vm.LatestCrashReport = sample with { SuspectMods = [suspect], InstallationRoot = "elsewhere" };
                vm.StageDiagnosticDisableCommand.Execute(mod.StableKey);
                Assert.False(vm.HasPendingChanges);
                var root = GameInstallation.NormalizeInstallRoot(env.RootDir);
                vm.LatestCrashReport = sample with { SuspectMods = [suspect with { StatFingerprint = "old" }], InstallationRoot = root };
                vm.StageDiagnosticDisableCommand.Execute(mod.StableKey);
                Assert.False(vm.HasPendingChanges);
                vm.LatestCrashReport = sample with { SuspectMods = [suspect], InstallationRoot = root };
                await Language(vm, "en-US");
                Assert.Contains("full-width", Assert.Single(vm.DisplayedCrashReport!.SuspectMods).Reason);
                vm.StageDiagnosticDisableCommand.Execute(mod.StableKey);
                Assert.Equal(1, vm.PendingDisableCount);
                Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
            }
            finally { await Language(vm, language); vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void DiagnosticsLanguage_live_switch_rebuilds_actual_diagnostic_text_and_preserves_raw_data()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Diagnostics");
            vm.DiagnosticLogs.Clear();
            vm.DiagnosticLogs.Add("确切日志");
            vm.LatestCrashReport = SampleDiagnosticReport();
            vm.CustomLaunchArguments = "+exec 用户设置.cfg";
            vm.LatestMemoryBudget = new MemoryBudgetReport
            {
                EnabledTotalBytes = 4L << 30, EnabledTextureBytes = 1L << 30, EnabledModelBytes = 20L << 20,
                EnabledVpkCount = 83, RiskLevel = MemoryRiskLevel.Caution, OversizedTextureCount = 5,
                BrokenOrPlaceholderCount = 0, BrokenModKeys = [], HeavyAssets = [], Headline = "负载偏高", Advice = "请核对",
            };
            var diagnostics = Visuals<DiagnosticsView>(window).Single();
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                vm.SelectLanguageCommand.Execute(language);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var en = language == "en-US";
                var texts = Visuals<TextBlock>(diagnostics).Select(b => b.Text).ToArray();
                Assert.Contains(texts, t => t.Contains("用户设置.cfg", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains(en ? "83 enabled" : "启用 83", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains(en ? "Resource warnings" : "资源告警", StringComparison.Ordinal));
                if (en)
                {
                    Assert.DoesNotContain(texts, t => t.Contains("当前生效参数", StringComparison.Ordinal) || t.Contains("建议：", StringComparison.Ordinal) || t.Contains("请核对", StringComparison.Ordinal));
                    foreach (var label in new[] { vm.MemoryBudgetAdvice, vm.VmtFixStatusSummary, vm.LocalStagingStatusSummary,
                                 vm.VpkBundleStatusSummary, vm.VmtFixWrittenFilesText, vm.CoopFastJoinWrittenFilesText, vm.WriteCapabilityText })
                        Assert.DoesNotMatch("[一-龥]", label);
                }
                Assert.Equal("确切日志", vm.DiagnosticLogs[0]);
                Assert.Contains("中文原始日志", vm.LatestCrashRawLogText, StringComparison.Ordinal);
            }
            Assert.Equal(Tone.Pending, vm.LatestCrashTone);
            Assert.Equal("请检查贴图。", vm.LatestCrashReport.SuggestedAction);
            var pluginLink = Visuals<Button>(diagnostics).Single(b => b.Tag is Border { Name: "PluginSection" });
            ((IInvokeProvider)new ButtonAutomationPeer(pluginLink)).Invoke();
            await CaptureCaseAsync(window, "diagnostic-plugins-en");
            vm.IsCrashDialogOpen = true;
            await CaptureCaseAsync(window, "diagnostic-warning-en");
            var dialog = Visuals<CrashReportDialog>(window).Single();
            var details = Visuals<TextBlock>(dialog).Select(b => b.Text).ToArray();
            Assert.Contains(details, t => t.Contains("Resource warnings", StringComparison.Ordinal));
            Assert.Contains("用户命名", details);
            Assert.DoesNotContain(details, t => t.Contains("未捕获", StringComparison.Ordinal) || t.Contains("建议：", StringComparison.Ordinal) || t.Contains("由此 MOD 提供", StringComparison.Ordinal));
            AssertInsideModal(Visuals<Button>(dialog).Single(b => b.Command == vm.CloseCrashDialogCommand && b.Content is string), dialog);
            vm.CloseCrashDialogCommand.Execute(null);
        });
    }

    [Fact]
    public void DiagnosticsLanguage_broken_mod_cleanup_only_stages_after_confirmation_and_keeps_other_drafts()
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new PatchDialog();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            try
            {
                await File.WriteAllTextAsync(env.ModAVpkPath, "placeholder", TestContext.Current.CancellationToken);
                var original = await File.ReadAllBytesAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken);
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var broken = Assert.Single(vm.FilteredMods, m => m.WorkshopId == "8100001");
                var valid = Assert.Single(vm.FilteredMods, m => m.WorkshopId == "8100002");
                Assert.True(broken.HasEffectiveProblem);
                Assert.False(valid.HasEffectiveProblem);
                dialog.Respond = () =>
                {
                    broken.DraftEnabled = false;
                    return Task.FromResult(ConfirmResult.Primary);
                };
                await vm.CleanupBrokenPlaceholdersCommand.ExecuteAsync(null);
                Assert.True(valid.DraftEnabled);
                Assert.Equal(Tone.Pending, vm.ToastTone);
                Assert.Equal(original, await File.ReadAllBytesAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken));
                broken.DraftEnabled = true;
                dialog.Respond = () => Task.FromResult(ConfirmResult.Cancel);
                await vm.CleanupBrokenPlaceholdersCommand.ExecuteAsync(null);
                Assert.Equal(2, dialog.Count);
                Assert.True(broken.DraftEnabled);
                Assert.True(valid.DraftEnabled);
                valid.DraftEnabled = false;
                dialog.Respond = () => Task.FromResult(ConfirmResult.Primary);
                await vm.CleanupBrokenPlaceholdersCommand.ExecuteAsync(null);
                Assert.Equal(3, dialog.Count);
                Assert.False(broken.DraftEnabled);
                Assert.False(valid.DraftEnabled);
                Assert.Equal(2, vm.PendingChangeCount);
                Assert.Equal(original, await File.ReadAllBytesAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken));
            }
            finally { vm.ShutdownOnExit(); }
        });
    }

    [Fact]
    public void DiagnosticsLanguage_english_recovery_describes_original_records_without_modifying_review_fields()
    {
        var candidate = new RecoveryCandidate
        {
            OperationId = "fixture-42", Kind = RecoveryItemKind.LibraryTransaction,
            Status = RecoveryItemStatus.ExternalModified, Stage = "ConfigWritten",
            JournalPath = "demo.json", Summary = "退订后的本地清理（不改变 Steam 订阅）",
            Detail = "磁盘配置与摘要不一致。", ExternalModifiedFiles = ["用户文件.vpk"],
        };
        var english = new RecoveryCandidateViewModel(StartupRecoveryCoordinator.DescribeCandidate(candidate, true));
        Assert.Same(candidate, english.Candidate);
        Assert.Contains("Steam subscriptions stay unchanged", english.Summary, StringComparison.Ordinal);
        Assert.Contains("Files changed", english.DetailText, StringComparison.Ordinal);
        Assert.Contains("用户文件.vpk", english.DetailText, StringComparison.Ordinal);
        Assert.False(english.CanConfirmAction);
        var chinese = new RecoveryCandidateViewModel(StartupRecoveryCoordinator.DescribeCandidate(candidate, false));
        Assert.Equal(candidate.Summary, chinese.Summary);
        Assert.Contains(candidate.Detail, chinese.DetailText, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsLanguage_installed_library_reformats_status_when_switching_without_rescanning()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = env.ViewModel;
            var prev = vm.CurrentLanguage;
            try
            {
                vm.LocalizationService.Apply("zh-CN", persist: false);
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                var snapshot = vm.LatestScanTelemetry;
                Assert.NotNull(snapshot);
                Assert.False(vm.HasBrokenOrPlaceholderMods);
                Assert.Contains("可代理", vm.LocalStagingStatusSummary, StringComparison.Ordinal);
                vm.LocalizationService.Apply("en-US", persist: false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(snapshot, vm.LatestScanTelemetry);
                Assert.Contains("Workshop packages eligible", vm.LocalStagingStatusSummary, StringComparison.Ordinal);
                Assert.Contains("eligible", vm.VpkBundleStatusSummary, StringComparison.OrdinalIgnoreCase);
                foreach (var label in new[] { vm.MemoryBudgetHeadline, vm.MemoryBudgetAdvice, vm.LatestScanPerformanceSummary,
                    vm.WriteCapabilityText, vm.VmtFixStatusSummary, vm.LatestCrashCapturedTimeText, vm.AccountText, vm.BuildIdText })
                    Assert.DoesNotMatch("[一-龥]", label);
            }
            finally
            {
                vm.LocalizationService.Apply(prev, persist: false);
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void DiagnosticsLanguage_missing_library_clears_old_diagnostic_and_recovery_state()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var found = true;
            var vm = new MainViewModel(null,
                workspaceStateStore: new L4D2Mods.Infrastructure.Profiles.WorkspaceStateStore(Path.Combine(env.RootDir, "diagnostic-workspace.json")),
                profileStore: new L4D2Mods.Infrastructure.Profiles.ProfileStore(Path.Combine(env.RootDir, "diagnostic-profiles.json")),
                activityLog: new InMemoryActivityLog(),
                detectGame: _ => new GameDetectionResult
                {
                    Preferred = found ? env.Installation : null,
                    Candidates = found ? [env.Installation] : [],
                    Account = AccountScope.Unknown("fixture"),
                    Diagnostics = [],
                },
                watchController: new NoOpWatchController(),
                scanCoordinator: new IsolatedScanCoordinator(Path.Combine(env.RootDir, "diagnostic.db")),
                workDirectory: Path.Combine(env.RootDir, "diagnostic-state"),
                fetchWorkshopMetadata: (_, _) => throw new InvalidOperationException("Offline check"));
            try
            {
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                Assert.True(vm.CanManagePlugins);
                Assert.NotNull(vm.LatestScanTelemetry);
                vm.LatestCrashReport = SampleDiagnosticReport();
                vm.IsCrashDialogOpen = true;
                vm.IsCrashRawLogExpanded = true;
                found = false;
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                Assert.Null(vm.LatestCrashReport);
                Assert.Null(vm.LatestMemoryBudget);
                Assert.Null(vm.LatestScanTelemetry);
                Assert.False(vm.IsCrashDialogOpen);
                Assert.False(vm.IsCrashRawLogExpanded);
                Assert.False(vm.CanManagePlugins);
                Assert.False(Assert.Single(vm.Capabilities, row => row.Code == "ENGINE").Usable);
                Assert.False(Assert.Single(vm.Capabilities, row => row.Code == "L4D2").Usable);
            }
            finally
            {
                vm.ShutdownOnExit();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }

    [Theory]
    [InlineData("Host_Error: CEngineSoundServer::PrecacheSound: bad string")]
    [InlineData("Engine Error: invalid model")]
    public void Audit5_abnormal_reports_remain_consistent_in_both_languages(string error)
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Diagnostics");
            var original = SampleDiagnosticReport() with { IsAbnormalExit = true, KeyErrorLines = [error] };
            vm.LatestCrashReport = original;
            foreach (var language in new[] { "zh-CN", "en-US", "zh-CN" })
            {
                vm.SelectLanguageCommand.Execute(language);
                Assert.Equal(Tone.Danger, vm.LatestCrashTone);
                Assert.Equal(language == "en-US" ? "Abnormal exit" : "异常退出", vm.LatestCrashBadgeText);
                Assert.Equal(language == "en-US" ? "Game engine error" : "游戏引擎报错，异常退出",
                    vm.DisplayedCrashReport!.PrimaryCauseTitle);
                Assert.Same(original, vm.LatestCrashReport);
                Assert.Equal(error, Assert.Single(vm.DisplayedCrashReport.KeyErrorLines));
            }
        });
    }

    [Fact]
    public void Audit5_privacy_hint_tracks_caption_scale_and_update_labels_track_language()
    {
        WithCompactWindow(async (window, vm) =>
        {
            await SelectPage(window, "Mods");
            var thumbnail = Visuals<L4D2Mods.Desktop.Controls.Thumbnail>(window).First();
            var hint = Visuals<TextBlock>(thumbnail).Single(t =>
                t.Text == (string)thumbnail.FindResource("Str.Thumbnail.PrivacyHint"));
            var large = hint.FontSize;
            Assert.Equal((double)thumbnail.FindResource("FontSize.Caption"), large);
            vm.FontScaleService.Apply(85, persist: false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal((double)thumbnail.FindResource("FontSize.Caption"), hint.FontSize);
            Assert.True(hint.FontSize < large);

            var entry = new PendingSyncItemViewModel
            {
                WorkshopId = "12345", Title = "原始名称", KindText = "工坊有新版", IsWorkshopUpdate = true,
            };
            vm.PendingSyncItems.Add(entry);
            Assert.Equal("Update available", entry.KindText);
            vm.SelectLanguageCommand.Execute("zh-CN");
            Assert.Equal("工坊有新版", entry.KindText);
            Assert.Equal("原始名称", entry.Title);
        });
    }
}
