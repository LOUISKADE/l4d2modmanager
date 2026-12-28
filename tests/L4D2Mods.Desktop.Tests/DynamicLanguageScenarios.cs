using System.IO;
using System.Windows.Threading;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed partial class Phase3ExternalReviewRegressionTests
{
    private sealed class LaunchPrompt : IDialogService
    {
        public ConfirmRequest? Last { get; private set; }
        public TaskCompletionSource Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConfirmDialogViewModel? ForwardTo { get; set; }

        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
        {
            Last = request;
            var result = ForwardTo?.ShowAsync(request, cancellationToken) ?? Task.FromResult(ConfirmResult.Cancel);
            Shown.TrySetResult();
            return result;
        }
    }

    private static async Task Language(MainViewModel vm, string locale)
    {
        vm.LocalizationService.Apply(locale, persist: false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(locale, vm.CurrentLanguage);
    }

    private static void EnglishOnly(params string?[] messages)
    {
        foreach (var message in messages)
        {
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.DoesNotMatch(@"[\u3000-\u303f\u3400-\u9fff\uff00-\uffef]", message);
        }
    }

    private static void WithDraftLibrary(Func<DesktopTestEnv, LaunchPrompt, Task> scenario)
    {
        RunOnStaAndWait(async () =>
        {
            var dialog = new LaunchPrompt();
            using var env = DesktopTestEnv.CreateTwoWorkshopMods(dialogService: dialog);
            var vm = env.ViewModel;
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "zh-CN");
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                await Language(vm, "en-US");
                await scenario(env, dialog);
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void DynamicLanguage_start_prompt_is_bilingual_and_cancel_does_not_launch_or_apply() =>
        WithDraftLibrary(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            var before = File.ReadAllBytes(env.Installation.AddonListPath);
            vm.FilteredMods[0].DraftEnabled = false;
            await vm.LaunchGameCommand.ExecuteAsync(null);
            var review = Assert.IsType<ConfirmRequest>(dialog.Last);
            EnglishOnly(review.Title, review.Message, review.PrimaryButtonText, review.SecondaryButtonText, review.CancelButtonText);
            Assert.Contains("1", review.Message);
            await Language(vm, "zh-CN");
            await vm.LaunchGameCommand.ExecuteAsync(null);
            Assert.Equal("启动前确认", dialog.Last!.Title);
            Assert.Equal("应用并启动", dialog.Last.PrimaryButtonText);
            Assert.True(vm.HasPendingChanges);
            Assert.Empty(env.Shell.Opened);
            Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
        });

    [Fact]
    public void DynamicLanguage_stage_batch_discard_and_pending_summary_switch_both_ways() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            EnglishOnly(vm.StatusLine, vm.PendingChanges.HeaderText);
            var mod = vm.FilteredMods[0];
            var name = mod.DisplayName;
            vm.DiagnosticLogs.Add("保留原始日志 — workshop");
            vm.StageDisableModCommand.Execute(mod.StableKey);
            var row = Assert.Single(vm.PendingChanges.Items);
            Assert.Equal(name, row.DisplayName);
            Assert.Contains(name, vm.ToastMessage);
            EnglishOnly(vm.ToastMessage, row.ActionLabel, row.Subtitle, vm.WorkspacePersistenceStatusText, vm.PendingChanges.HeaderText, vm.PendingSummaryText);
            vm.PendingChanges.IsExpanded = true;
            await Language(vm, "zh-CN");
            Assert.Contains("库内", vm.StatusLine);
            Assert.Contains("待停用", vm.ToastMessage);
            Assert.Contains("停用", vm.PendingChanges.HeaderText);
            Assert.Equal("待停用", Assert.Single(vm.PendingChanges.Items).ActionLabel);
            Assert.True(vm.PendingChanges.IsExpanded);
            await Language(vm, "en-US");
            vm.DisableAllFilteredCommand.Execute(null);
            EnglishOnly(vm.ToastMessage, vm.PendingChanges.HeaderText, vm.PendingSummaryText);
            Assert.Equal(2, vm.PendingChanges.Count);
            vm.DiscardDraftCommand.Execute(null);
            EnglishOnly(vm.ToastMessage, vm.PendingChanges.HeaderText);
            Assert.False(vm.HasPendingChanges);
            await Language(vm, "zh-CN");
            Assert.Contains("放弃", vm.ToastMessage);
            Assert.Equal("暂无待应用变更", vm.PendingChanges.HeaderText);
            Assert.Contains("保留原始日志 — workshop", vm.DiagnosticLogs);
        });

    [Fact]
    public void DynamicLanguage_apply_receipt_and_undo_follow_language_and_restore_exact_bytes() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var before = File.ReadAllBytes(env.Installation.AddonListPath);
            vm.FilteredMods[0].DraftEnabled = false;
            await vm.ApplyDraftCommand.ExecuteAsync(null);
            Assert.True(vm.CanUndoLastApply);
            EnglishOnly(vm.LastApplySummaryText, vm.ToastMessage, vm.StatusLine);
            await Language(vm, "zh-CN");
            Assert.Contains("配置已应用", vm.LastApplySummaryText);
            Assert.Contains("已应用", vm.ToastMessage);
            await Language(vm, "en-US");
            await vm.RevertLastApplyCommand.ExecuteAsync(null);
            Assert.False(vm.CanUndoLastApply);
            EnglishOnly(vm.ToastMessage, vm.StatusLine);
            await Language(vm, "zh-CN");
            Assert.Contains("回滚", vm.ToastMessage);
            Assert.Equal(before, File.ReadAllBytes(env.Installation.AddonListPath));
        });

    [Fact]
    public void DynamicLanguage_absent_game_rebuilds_installation_and_status_in_both_languages()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var vm = new MainViewModel(null,
                detectGame: _ => new GameDetectionResult
                {
                    Preferred = null, Candidates = [], Diagnostics = ["原始诊断"], Account = AccountScope.Unknown("fixture"),
                },
                watchController: new NoOpWatchController(),
                workspaceStateStore: new WorkspaceStateStore(Path.Combine(env.RootDir, "workspace.json")),
                profileStore: new ProfileStore(Path.Combine(env.RootDir, "profiles.json")),
                activityLog: new InMemoryActivityLog(),
                workDirectory: Path.Combine(env.RootDir, "state"));
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "en-US");
                await vm.LoadAndIndexAsync(null);
                EnglishOnly(vm.StatusLine, vm.InstallRootText, vm.ToastMessage);
                await Language(vm, "zh-CN");
                Assert.Contains("未找到", vm.InstallRootText);
                Assert.Contains("未找到游戏目录", vm.StatusLine);
                Assert.Contains("未找到", vm.ToastMessage);
                Assert.Contains("原始诊断", vm.DiagnosticLogs);
                await Language(vm, "en-US");
                EnglishOnly(vm.StatusLine, vm.InstallRootText, vm.ToastMessage);
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void DynamicLanguage_hidden_tray_refreshes_in_place_without_showing_an_icon() =>
        WithCompactWindow(async (window, vm) =>
        {
            await Language(vm, "zh-CN");
            window.SetupTrayIcon(visible: false);
            var field = typeof(MainWindow).GetField("_trayIcon", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var icon = Assert.IsType<System.Windows.Forms.NotifyIcon>(field!.GetValue(window));
            Assert.False(icon.Visible);
            var menu = Assert.IsType<System.Windows.Forms.ContextMenuStrip>(icon.ContextMenuStrip);
            Assert.Equal("显示主窗口", menu.Items[0].Text);
            await Language(vm, "en-US");
            EnglishOnly(icon.Text, menu.Items[0].Text, menu.Items[1].Text, menu.Items[3].Text);
            Assert.Equal("Exit", menu.Items[3].Text);
            await Language(vm, "zh-CN");
            Assert.Contains("安全屋", icon.Text);
            Assert.Equal("启动 Left 4 Dead 2", menu.Items[1].Text);
            Assert.Equal("退出", menu.Items[3].Text);
            Assert.Same(menu, icon.ContextMenuStrip);
            Assert.False(icon.Visible);
        });

    [Fact]
    public void DynamicLanguage_open_launch_prompt_updates_in_place_and_keeps_pending_user_titles() =>
        WithDraftLibrary(async (env, dialog) =>
        {
            var vm = env.ViewModel;
            dialog.ForwardTo = vm.Confirm;
            var source = vm.FilteredMods[0];
            source.DraftEnabled = false;
            Assert.True(vm.HasPendingChanges);
            var name = source.DisplayName;
            await Language(vm, "zh-CN");
            var pending = vm.LaunchGameCommand.ExecuteAsync(null);
            // The launch guard reads the current file asynchronously. An idle dispatcher
            // does not imply that the disk read has finished or a dialog has been shown.
            await dialog.Shown.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(vm.Confirm.IsOpen);
            Assert.Equal("启动前确认", vm.Confirm.Title);
            await Language(vm, "en-US");
            Assert.True(vm.Confirm.IsOpen);
            EnglishOnly(vm.Confirm.Title, vm.Confirm.Message, vm.Confirm.PrimaryButtonText,
                vm.Confirm.SecondaryButtonText, vm.Confirm.CancelButtonText);
            Assert.Equal(name, source.DisplayName);
            await Language(vm, "zh-CN");
            Assert.Equal("直接启动", vm.Confirm.SecondaryButtonText);
            vm.Confirm.CancelCommand.Execute(null);
            await pending;
            Assert.True(vm.HasPendingChanges);
        });

    [Fact]
    public void DynamicLanguage_legacy_workspace_can_be_imported_as_a_draft_without_rewriting_the_game()
    {
        RunOnStaAndWait(async () =>
        {
            using var env = DesktopTestEnv.CreateTwoWorkshopMods();
            var store = new WorkspaceStateStore(Path.Combine(env.RootDir, "legacy.json"));
            store.Save(new WorkspaceStateSnapshot
            {
                DraftOverrides = new Dictionary<string, bool> { ["workshop:8100001"] = false },
            });
            var original = File.ReadAllBytes(env.Installation.AddonListPath);
            var vm = new MainViewModel(null, workspaceStateStore: store,
                detectGame: _ => new GameDetectionResult
                {
                    Preferred = env.Installation, Candidates = [env.Installation, new GameInstallation
                    {
                        InstallRoot = Path.Combine(env.RootDir, "other-game"),
                        SteamLibraryRoot = env.RootDir, InstallDirectoryName = "other-game",
                        GameDataRoot = Path.Combine(env.RootDir, "other-game", "left4dead2"),
                    }], Diagnostics = [], Account = AccountScope.Unknown("fixture"),
                },
                watchController: new NoOpWatchController(),
                profileStore: new ProfileStore(Path.Combine(env.RootDir, "legacy-profiles.json")),
                scanCoordinator: new IsolatedScanCoordinator(Path.Combine(env.RootDir, "legacy-index.db")),
                activityLog: new InMemoryActivityLog(),
                dialogService: new LaunchPrompt(),
                workDirectory: Path.Combine(env.RootDir, "state"),
                fetchWorkshopMetadata: (_, _) => throw new InvalidOperationException("Offline check"));
            var previous = vm.CurrentLanguage;
            try
            {
                await Language(vm, "zh-CN");
                await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
                Assert.True(vm.HasUnassignedLegacyWorkspace);
                Assert.False(vm.HasPendingChanges);
                await Language(vm, "en-US");
                EnglishOnly(vm.UnassignedLegacySummaryText);
                await vm.ImportLegacyWorkspaceCommand.ExecuteAsync(null);
                Assert.True(vm.HasPendingChanges);
                EnglishOnly(vm.ToastMessage, vm.PendingSummaryText, vm.PendingChanges.HeaderText);
                await Language(vm, "zh-CN");
                Assert.Contains("导入", vm.ToastMessage);
                Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
                Assert.True(File.Exists(store.LegacyPreMigrationBackupPath));
            }
            finally
            {
                await Language(vm, previous);
                vm.ShutdownOnExit();
                env.ViewModel.ShutdownOnExit();
            }
        });
    }

    [Fact]
    public void DynamicLanguage_preview_and_load_order_track_the_current_language() =>
        WithDraftLibrary(async (env, _) =>
        {
            var vm = env.ViewModel;
            var original = File.ReadAllBytes(env.Installation.AddonListPath);
            vm.SelectedMod = Assert.Single(vm.FilteredMods, m => m.WorkshopId == "8100002");
            await vm.MoveSelectedModToTopCommand.ExecuteAsync(null);
            EnglishOnly(vm.ToastMessage, vm.LastApplySummaryText);
            await Language(vm, "zh-CN");
            Assert.Contains("加载顺序", vm.LastApplySummaryText);
            await vm.RevertLastApplyCommand.ExecuteAsync(null);
            Assert.Equal(original, File.ReadAllBytes(env.Installation.AddonListPath));
            await Language(vm, "en-US");
            await vm.PreviewDraftConflictsCommand.ExecuteAsync(null);
            EnglishOnly(vm.ToastMessage, vm.ConflictReportBannerText, vm.ConflictEmptyStateText);
            vm.FilteredMods[0].DraftEnabled = false;
            Assert.True(vm.IsDraftConflictPreviewStale);
            EnglishOnly(vm.ConflictReportBannerText, vm.ConflictEmptyStateText);
            await Language(vm, "zh-CN");
            Assert.Contains("草稿已变化", vm.ConflictReportBannerText);
        });

    [Theory]
    [InlineData(WorkspacePersistenceStatus.Saved, "success")]
    [InlineData(WorkspacePersistenceStatus.Failed, "error")]
    [InlineData(WorkspacePersistenceStatus.ConcurrencyConflict, "warning")]
    [InlineData(WorkspacePersistenceStatus.CorruptedDiskBlocked, "error")]
    [InlineData(WorkspacePersistenceStatus.PendingSave, "warning")]
    public void DynamicLanguage_workspace_status_preserves_severity_and_original_errors(
        WorkspacePersistenceStatus status, string expected)
    {
        var coordinator = new WorkspaceAutoSaveCoordinator(new WorkspaceStateStore(Path.Combine(Path.GetTempPath(), "unused-workspace.json")));
        var type = typeof(WorkspaceAutoSaveCoordinator);
        type.GetProperty(nameof(coordinator.Status))!.SetValue(coordinator, status);
        type.GetProperty(nameof(coordinator.LastErrorMessage))!.SetValue(coordinator, "原始错误");
        var (message, severity) = coordinator.FormatActionOutcome("Updated", "success", "Review the changes.", english: true);
        EnglishOnly(message, coordinator.GetShortPersistenceLabel(english: true));
        Assert.Equal(expected, severity);
        Assert.Contains("草稿", coordinator.FormatActionOutcome("已更新草稿").Message);
        Assert.Equal("原始错误", coordinator.LastErrorMessage);
    }

    [Fact]
    public void DynamicLanguage_localizes_defaults_but_keeps_user_names_and_logs_byte_for_byte() =>
        WithDraftLibrary(async (env, _) =>
        {
            const string title = "玩家命名 · Café 🎮 原稿";
            const string details = "原始日志\r\nC:\\demo\\本地条目.vpk";
            var vm = env.ViewModel;
            var source = vm.FilteredMods[0];
            source.UpdateWorkshopMetadata(new L4D2Mods.Infrastructure.Steam.WorkshopItemMetadata
            {
                WorkshopId = source.WorkshopId!, Title = title, Description = details,
            });
            vm.DiagnosticLogs.Add(details);
            EnglishOnly(vm.ExportPackName, vm.ProfileEditorTitle);
            await Language(vm, "zh-CN");
            Assert.Equal("我的联机方案", vm.ExportPackName);
            vm.ExportPackName = "我的联机方案";
            vm.StageDisableModCommand.Execute(source.StableKey);
            await Language(vm, "en-US");
            Assert.Equal("我的联机方案", vm.ExportPackName);
            Assert.Contains(title, vm.ToastMessage);
            EnglishOnly(vm.ToastMessage!.Replace(title, "", StringComparison.Ordinal));
            Assert.Equal(title, Assert.Single(vm.PendingChanges.Items).DisplayName);
            Assert.Equal(details, source.DescriptionText);
            Assert.Equal(details, vm.DiagnosticLogs.Last());
            await Language(vm, "zh-CN");
            Assert.Equal(title, source.DisplayName);
            Assert.Equal(details, source.DescriptionText);
            Assert.Equal(details, vm.DiagnosticLogs.Last());
        });
}
