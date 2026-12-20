using System.Reflection;
using System.Windows.Input;
using L4D2Mods.Desktop.ViewModels;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// 锁定 <see cref="MainViewModel"/> 公共命令与关键契约属性表面（v3.0 Phase 0 保护网）：
/// 防止 Phase 1 W3 机械拆分 partial class 或 Phase 2 重构期间意外删除/重命名任何绑定命令或属性。
/// </summary>
public sealed class MainViewModelSurfaceTests
{
    /// <summary>全部既有公共命令（原始 56+ 命令 + Batch A–D 新增命令）。</summary>
    private static readonly string[] RequiredCommandNames =
    {
        // 原 v2.0.0 全部 56+ 命令
        "ApplyDraftCommand",
        "ApplyProfileDirectlyCommand",
        "CancelOverridePatchCommand",
        "CancelPrefetchCommand",
        "ChooseGameFolderCommand",
        "ClearAllOverridePatchesCommand",
        "ClearAllPickedForProfileCommand",
        "ClearFiltersCommand",
        "CloseCrashDialogCommand",
        "CloseProfileEditorCommand",
        "CommitLoadedPackCommand",
        "ConfirmOverridePatchCommand",
        "CopyCrashSummaryCommand",
        "DeleteProfileCommand",
        "DisableAllFilteredCommand",
        "DiscardDraftCommand",
        "DismissToastCommand",
        "DownloadMissingFromLoadedPackCommand",
        "DuplicateProfileCommand",
        "EditProfileInPickerCommand",
        "EnableAllFilteredCommand",
        "ExportCurrentProfileCommand",
        "ExportLatestCrashReportCommand",
        "ExportSelectedModCommand",
        "ExportSpecificProfileCommand",
        "InstallCoopFastJoinPluginCommand",
        "InstallVmtFixPluginCommand",
        "KeepOnlyConflictProviderCommand",
        "LaunchGameCommand",
        "LoadProfileToDraftCommand",
        "NavigateCommand",
        "OpenCrashDialogCommand",
        "OpenInExplorerCommand",
        "OpenNewProfileEditorCommand",
        "OpenWorkshopPageCommand",
        "PickAllVisibleForProfileCommand",
        "PickCoopRequiredForProfileCommand",
        "PickFromCurrentEnabledCommand",
        "PickFromSavedProfileCommand",
        "PickPackToImportCommand",
        "PlayWithProfileCommand",
        "PrefetchAllPendingCommand",
        "PreviewDraftConflictsCommand",
        "QuickSnapshotCurrentProfileCommand",
        "RefreshAllCommand",
        "RemoveCoopFastJoinPluginCommand",
        "RemoveVmtFixPluginCommand",
        "RequestOverridePatchCommand",
        "RevertLastApplyCommand",
        "RunManualCrashDiagnosisCommand",
        "RunWriteCheckCommand",
        "SavePickedAsProfileCommand",
        "SetExportModeCommand",
        "SetNewProfileRoleCommand",
        "SetProfilePickerFilterCommand",
        "SetScopeFilterCommand",
        "SetShareSubTabCommand",
        "SetSourceFilterCommand",
        "SetStatusFilterCommand",
        "StageDisableModCommand",
        "SyncWorkshopMetadataCommand",
        "ToggleConflictProviderDraftCommand",
        "ToggleIgnoreSelectedConflictCommand",
        "UnsubscribeWorkshopModCommand",

        // Batch A–D 新增命令
        "CancelDraftConflictPreviewCommand",
        "DismissExternalChangeBannerCommand",
        "DismissLegacyWorkspaceCommand",
        "DismissStartupRecoveryDialogCommand",
        "ImportLegacyWorkspaceCommand",
        "InspectStartupRecoveryNowCommand",
        "OpenStartupRecoveryDialogCommand",
        "RecoverAllSafeStartupItemsCommand",
        "RecoverStartupCandidateCommand",
        "ReloadWorkspaceFromDiskCommand",
    };

    private static readonly string[] RequiredContractProperties =
    {
        // 导航与壳层状态
        "ActiveSection",
        "IsBusy",
        "IsNotBusy",
        "BusyMessage",
        "StatusLine",
        "ToastMessage",
        "HasToast",
        "IsAnyModalOpen",
        "IsProfileEditorOpen",
        "IsOverrideConfirmOpen",
        "IsCrashDialogOpen",
        "IsStartupRecoveryDialogOpen",

        // 环境与只读保护（A1 / C1 / C4）
        "HasInstallation",
        "HasTrustedSnapshot",
        "IsReadOnlyMode",
        "IsGameDirectoryReadOnly",
        "IsGameRunning",
        "InstallRootText",
        "GameDataText",
        "SteamRootText",
        "DatabasePathText",
        "LatestScanTelemetry",
        "HasExternalFileChanges",
        "ExternalFileChangeBannerText",
        "HasExternalWatchSourceWarning",

        // 模组库与筛选（C3）
        "FilteredMods",
        "SelectedMod",
        "HasSelectedMod",
        "SearchText",
        "SourceFilter",
        "StatusFilter",
        "ScopeFilter",
        "OnlyConflicts",
        "OnlyHasUpdate",
        "TotalModCount",
        "EnabledModCount",
        "BrokenModCount",
        "RemoteUpdateCount",

        // 草稿与持久化（A3）
        "HasPendingChanges",
        "PendingChangeCount",
        "PendingEnableCount",
        "PendingDisableCount",
        "PendingSummaryText",
        "CanUndoLastApply",
        "WorkspacePersistenceStatusText",
        "HasWorkspaceConcurrencyConflict",
        "HasUnassignedLegacyWorkspace",

        // 冲突与覆盖补丁（A2 / B1）
        "FilteredConflicts",
        "SelectedConflict",
        "HasSelectedConflict",
        "ShowSameContentConflicts",
        "IsDraftConflictPreview",
        "IsDraftConflictPreviewStale",
        "IsDraftPreviewRunning",
        "ConflictSearchText",
        "ConflictPathCount",
        "ConflictModCount",
        "ActiveOverrideRuleCount",
        "HasActiveOverrideRules",
        "HasClearableOverridePatch",

        // 方案、分享与预下载（D1 / D3）
        "Profiles",
        "ProfileCards",
        "ProfilePickerMods",
        "ImportItems",
        "PendingSyncItems",
        "LoadedPackPath",
        "LoadedPackSummary",
        "LoadedPackSpaceSummary",
        "HasLoadedPackSpaceWarning",
        "CanCommitImport",
        "IsPrefetching",
        "PrefetchPercent",
        "PrefetchProgressText",

        // 诊断、插件与启动恢复（B2）
        "Capabilities",
        "DiagnosticLogs",
        "StartupRecoveryItems",
        "HasPendingStartupRecovery",
        "LatestCrashReport",
        "LaunchInDebugMode",
    };

    private static readonly string[] RequiredPublicMethods =
    {
        "ShowToast",
        "LoadAndIndexAsync",
        "LoadPackForImportAsync",
        "StartGameMonitor",
        "FlushWorkspaceBeforeExit",
        "ShutdownOnExit",
    };

    [Fact]
    public void MainViewModel_exposes_all_required_public_commands()
    {
        var type = typeof(MainViewModel);
        var publicProps = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);

        var missing = new List<string>();
        var nonCommand = new List<string>();

        foreach (var name in RequiredCommandNames)
        {
            if (!publicProps.TryGetValue(name, out var prop))
            {
                missing.Add(name);
            }
            else if (!typeof(ICommand).IsAssignableFrom(prop.PropertyType))
            {
                nonCommand.Add($"{name} ({prop.PropertyType.Name})");
            }
        }

        Assert.True(missing.Count == 0, $"缺少公共命令：{string.Join(", ", missing)}");
        Assert.True(nonCommand.Count == 0, $"属性未实现 ICommand：{string.Join(", ", nonCommand)}");
    }

    [Fact]
    public void MainViewModel_exposes_all_required_contract_properties_methods_and_events()
    {
        var type = typeof(MainViewModel);
        var propNames = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missingProps = RequiredContractProperties.Where(p => !propNames.Contains(p)).ToList();
        Assert.True(missingProps.Count == 0, $"缺少契约属性：{string.Join(", ", missingProps)}");

        var methodNames = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);
        var missingMethods = RequiredPublicMethods.Where(m => !methodNames.Contains(m)).ToList();
        Assert.True(missingMethods.Count == 0, $"缺少契约方法：{string.Join(", ", missingMethods)}");

        var crashEvent = type.GetEvent("CrashPopupRequested", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(crashEvent);
    }
}
