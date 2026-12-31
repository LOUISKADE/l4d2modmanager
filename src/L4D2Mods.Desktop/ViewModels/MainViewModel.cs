using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly TimeSpan DefaultSearchDebounceDelay = TimeSpan.FromMilliseconds(120);

    private readonly ProfilePersistenceCoordinator _profilePersistence;
    private IWorkspaceStateStore _workspaceStateStore;
    private WorkspaceAutoSaveCoordinator _workspaceAutoSave;
    private readonly IConflictAnalyzer _conflictAnalyzer;
    private readonly bool _usesDefaultConflictAnalyzer;
    private readonly ILibraryScanCoordinator _scanCoordinator;
    private readonly IDiskSpaceProbe? _diskSpaceProbe;
    private readonly IDialogService _dialogService;
    private readonly IShellService _shellService;
    private readonly IFileDialogService _fileDialogService;
    private readonly Func<string?, GameDetectionResult> _detectGame;
    private readonly OperationTargetGuard _targetGuard = new();
    private readonly BusyOperationCoordinator _busyCoordinator;
    private readonly DraftConflictPreviewCoordinator _previewCoordinator = new();
    private readonly ConflictRebuildCoordinator _conflictRebuildCoordinator = new();
    private StartupRecoveryCoordinator _recoveryCoordinator;
    private readonly IAddonWatchController _watchController;
    private readonly AddonWatchNotificationCoordinator _watchNotification = new();
    private readonly SearchDebounceCoordinator _modSearchDebouncer;
    private readonly SearchDebounceCoordinator _conflictSearchDebouncer;
    private readonly SearchDebounceCoordinator _profilePickerSearchDebouncer;
    private readonly SearchDebounceCoordinator _launchPreferencesDebouncer;
    private readonly SynchronizationContext? _uiSyncContext;
    private readonly WorkshopMetadataClient _workshopClient;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<WorkshopSyncResult>> _fetchWorkshopMetadata;
    private readonly SteamSubscriptionReader _subscriptionReader = new();
    private readonly WorkshopPrefetcher _prefetcher;
    private readonly bool _hasInjectedOverrideService;
    private readonly string _workDirectory;
    private readonly bool _usesCustomDataRoot;
    private ConflictOverrideService _overrideService;
    private readonly SafehousePluginService _pluginService;
    private readonly LocalStagingService _localStagingService;
    private readonly VpkBundleService _vpkBundleService;
    private readonly SteamWorkshopUnsubscriber _unsubscriber;
    private readonly CrashAnalyzer _crashAnalyzer;
    private readonly List<ModItemViewModel> _allMods = new();
    private readonly List<ConflictItemViewModel> _allConflicts = new();
    private readonly HashSet<string> _ignoredConflictKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _whitelistedNonVpkKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _manualCampaignFamilyGroups = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _overrideApplyGate = new(1, 1);

    private ProfileLoadOutcome? _lastProfileLoadOutcome;
    private bool _suppressWorkspaceAutoSave;
    private bool _suppressFilterRefresh;
    private int _shutdownExecuted;
    private string _lastObservedDraftDigest = WorkspaceStateStore.EmptyContentDigest;
    private bool _lastToastWasFreshDraftPreviewSuccess;
    private GameInstallation? _installation;
    private GameDetectionResult? _lastDetection;
    private AddonListDocument? _baselineDocument;
    private ConflictReport? _lastConflictReport;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _monitorCts;
    private string? _manualRootOverride;

    public event Action? CrashPopupRequested;

    /// <summary>最近活动日志服务接缝（v3.0 §6.10；默认接入 <see cref="ActivityLogService"/> 持久化至 ui_activity.json）。</summary>
    public IActivityLog Activity { get; }

    /// <summary>v3.0 运行时主题服务（供壳层与诊断设置页复用）。</summary>
    internal ThemeService ThemeService { get; }

    /// <summary>v3.0 缩略图预览模式服务（供主窗口与诊断设置页复用）。</summary>
    internal PreviewModeService PreviewModeService { get; }

    /// <summary>跨全主题通用的自定义背景图片服务。</summary>
    internal CustomBackgroundService BackgroundService { get; }

    /// <summary>v3.4 运行时中英双语热切换服务。</summary>
    internal LocalizationService LocalizationService { get; }

    /// <summary>v3.5 运行时全局字体缩放引擎（固定槽位 0 原位更新，零闪烁零泄漏）。</summary>
    internal FontScaleService FontScaleService { get; }

    public MainViewModel() : this(
        conflictAnalyzer: null,
        workspaceStateStore: null,
        detectGame: null,
        recoveryService: null,
        watchController: null,
        searchDebounceDelay: null,
        fetchWorkshopMetadata: null,
        scanCoordinator: null,
        profileStore: null,
        diskSpaceProbe: null,
        dialogService: null,
        shellService: null,
        fileDialogService: null,
        activityLog: null,
        overrideService: null,
        themeService: null,
        previewModeService: null,
        workDirectory: null,
        backgroundService: null,
        localizationService: null,
        fontScaleService: null)
    {
    }

    public MainViewModel(
        IConflictAnalyzer? conflictAnalyzer,
        IWorkspaceStateStore? workspaceStateStore = null,
        Func<string?, GameDetectionResult>? detectGame = null,
        IOperationRecoveryService? recoveryService = null,
        IAddonWatchController? watchController = null,
        TimeSpan? searchDebounceDelay = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<WorkshopSyncResult>>? fetchWorkshopMetadata = null,
        ILibraryScanCoordinator? scanCoordinator = null,
        ProfileStore? profileStore = null,
        IDiskSpaceProbe? diskSpaceProbe = null,
        IDialogService? dialogService = null,
        IShellService? shellService = null,
        IFileDialogService? fileDialogService = null,
        IActivityLog? activityLog = null,
        ConflictOverrideService? overrideService = null,
        ThemeService? themeService = null,
        PreviewModeService? previewModeService = null,
        string? workDirectory = null,
        CustomBackgroundService? backgroundService = null,
        LocalizationService? localizationService = null,
        FontScaleService? fontScaleService = null,
        ISteamUgcClient? steamClient = null,
        Func<string?, AccountScope>? readSessionAccount = null)
    {
        _usesCustomDataRoot = !string.IsNullOrWhiteSpace(workDirectory);
        _workDirectory = _usesCustomDataRoot ? Path.GetFullPath(workDirectory!) : AddonListApplier.DefaultWorkDirectory;
        string DataFile(string name) => Path.Combine(_workDirectory, name);
        _databasePathText = CatalogPath;
        _workshopClient = new WorkshopMetadataClient(DataFile("workshop_meta.json"));
        _crashAnalyzer = new CrashAnalyzer(DataFile("crash-reports"));
        _unsubscriber = new SteamWorkshopUnsubscriber(steamClient, workRoot: _workDirectory);
        _syncPreferences = new UiPreferencesStore(DataFile(UiPreferencesStore.FileName));
        _autoSyncWorkshop = _syncPreferences.Load().AutoSyncWorkshop;
        _pluginService = new SafehousePluginService(_workDirectory);
        _localStagingService = new LocalStagingService(_workDirectory, diskSpaceProbe);
        _vpkBundleService = new VpkBundleService(_workDirectory, diskSpaceProbe);
        _usesDefaultConflictAnalyzer = conflictAnalyzer is null;
        _conflictAnalyzer = conflictAnalyzer ?? new ConflictAnalyzer();
        _scanCoordinator = scanCoordinator ?? new LibraryScanCoordinator();
        _diskSpaceProbe = diskSpaceProbe;
        ThemeService = themeService ?? new ThemeService(_syncPreferences);
        PreviewModeService = previewModeService ?? new PreviewModeService(_syncPreferences);
        BackgroundService = backgroundService ?? new CustomBackgroundService(_syncPreferences);
        LocalizationService = localizationService ?? new LocalizationService(_syncPreferences);
        FontScaleService = fontScaleService ?? new FontScaleService(_syncPreferences);
        BackgroundService.AttachThemeService(ThemeService);
        var currentApp = System.Windows.Application.Current;
        if (backgroundService is null && (currentApp is null || currentApp.Dispatcher is null || currentApp.Dispatcher.CheckAccess()))
        {
            BackgroundService.ApplySavedSettings();
        }
        if (localizationService is null && (currentApp is null || currentApp.Dispatcher is null || currentApp.Dispatcher.CheckAccess()))
        {
            LocalizationService.ApplySavedLanguage();
        }
        else
        {
            Loc.CurrentLanguage = LocalizationService.CurrentLanguage;
        }
        if (fontScaleService is null && (currentApp is null || currentApp.Dispatcher is null || currentApp.Dispatcher.CheckAccess()))
        {
            FontScaleService.ApplySavedFontScale();
        }
        LocalizationService.LanguageChanged += OnLanguageChanged;
        FontScaleService.FontScaleChanged += OnFontScaleChanged;
        _gameRunStatusText = Loc.Get("Status.GameNotRunning");
        _dialogService = dialogService ?? new ModalDialogService(Confirm, DispatchToUi);
        _shellService = shellService ?? new ShellService();
        _fileDialogService = fileDialogService ?? new FileDialogService();
        Activity = activityLog ?? new ActivityLogService(DataFile(ActivityLogService.FileName), DispatchToUi);
        _hasInjectedOverrideService = overrideService is not null;
        _overrideService = overrideService ?? new ConflictOverrideService(DataFile("override_patch_manifest.json"), _workDirectory);
        _profilePersistence = new ProfilePersistenceCoordinator(profileStore ?? new ProfileStore(DataFile("profiles.json")));
        _workspaceStateStore = workspaceStateStore ?? new WorkspaceStateStore(DataFile("workspace_state.json"));
        _readSessionAccount = readSessionAccount;
        if (detectGame is null && readSessionAccount is null) _readSessionAccount = SteamSessionAccount.Read;
        Func<string?, GameDetectionResult> detector = detectGame ??
            (manualPath => new GameProbe().Detect(manualPath, probeWriteCapability: false));
        _detectGame = readSessionAccount is null ? detector : path =>
        {
            var result = detector(path);
            return result with { Account = readSessionAccount(result.SteamRoot) };
        };
        _targetGuard.AccountWriteBlocker = AccountWriteBlocker;
        _workspaceAutoSave = new WorkspaceAutoSaveCoordinator(_workspaceStateStore);
        _busyCoordinator = new BusyOperationCoordinator(OnBusyCoordinatorStateChanged);
        _recoveryCoordinator = new StartupRecoveryCoordinator(recoveryService ??
            new OperationRecoveryService(_workDirectory, overrideService?.ManifestPath));
        _fetchWorkshopMetadata = fetchWorkshopMetadata ?? ((ids, ct) => _workshopClient.FetchAndCacheAsync(ids, ct));
        _prefetcher = new WorkshopPrefetcher(workDirectory: _workDirectory, diskSpaceProbe: _diskSpaceProbe);
        _uiSyncContext = SynchronizationContext.Current;

        var effectiveDebounce = searchDebounceDelay ??
            ((_uiSyncContext is not null || System.Windows.Application.Current?.Dispatcher is not null)
                ? DefaultSearchDebounceDelay
                : TimeSpan.Zero);
        _launchPreferencesDebouncer = new SearchDebounceCoordinator(PersistLaunchPreferences,
            TimeSpan.FromMilliseconds(250), DispatchToUi);
        _modSearchDebouncer = new SearchDebounceCoordinator(ApplyFilter, effectiveDebounce, DispatchToUi);
        _conflictSearchDebouncer = new SearchDebounceCoordinator(ApplyConflictFilter, effectiveDebounce, DispatchToUi);
        _profilePickerSearchDebouncer = new SearchDebounceCoordinator(ApplyProfilePickerFilter, effectiveDebounce, DispatchToUi);

        _watchController = watchController ?? new AddonWatchController();
        _watchController.BatchReady += OnAddonWatchBatchReady;

        Confirm.OpenStateChanged += OnShellChildModalStateChanged;
        Palette.OpenStateChanged += OnShellChildModalStateChanged;
        DraftApplied += OnProfileDraftApplied;
        DraftDiscarded += OnProfileDraftDiscarded;
        PropertyChanged += OnShellAndHomeDependencyChanged;
        ((System.Collections.Specialized.INotifyCollectionChanged)Activity.Items).CollectionChanged += OnActivityItemsChanged;

        RefreshDiagnosticContextText();
        LoadLaunchPreferences();
        LoadProfiles();
        LoadCapabilities();
    }

    private void DispatchToUi(Action action)
    {
        if (_uiSyncContext is not null)
        {
            if (SynchronizationContext.Current == _uiSyncContext)
            {
                action();
            }
            else
            {
                _uiSyncContext.Post(_ => action(), null);
            }

            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }

            return;
        }

        action();
    }

    // ==================== ENVIRONMENT ====================
    [ObservableProperty] private bool _hasInstallation;
    [ObservableProperty] private bool _hasTrustedSnapshot;
    [ObservableProperty] private bool _isGameDirectoryReadOnly;
    [ObservableProperty] private string _installRootText = Loc.Pick("尚未选择游戏目录", "No game folder selected");
    [ObservableProperty] private string _gameDataText = "-";
    [ObservableProperty] private string _steamRootText = "-";
    [ObservableProperty] private string _buildIdText = "-";
    [ObservableProperty] private string _accountText = "-";
    [ObservableProperty] private string _accountEvidenceText = "-";
    [ObservableProperty] private string _writeCapabilityText = Loc.Pick("未探测（只读扫描模式）", "Not tested (read-only scan)");
    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private string _gameRunStatusText = "游戏未运行";
    private string CatalogPath => Path.Combine(_workDirectory, "catalog.db");
    [ObservableProperty] private string _databasePathText;
    [ObservableProperty] private bool _isReadOnlyMode;

    partial void OnHasTrustedSnapshotChanged(bool value)
    {
        OnPropertyChanged(nameof(CanManagePlugins));
        OnPropertyChanged(nameof(CanExportNow));
        OnPropertyChanged(nameof(CanUndoLastApply));
    }

    partial void OnIsGameRunningChanged(bool value)
    {
        if (!value)
        {
            // A short-lived process may exit between the initial scan and path matching.
            // It no longer protects the list and must not leave "waiting" active.
            if (IsLaunchPending)
            {
                IsLaunchPending = false;
                _preLaunchConsole = null;
                ShowLocalizedToast("游戏已退出，未能确认启动目录。请检查 Steam 的安装位置。",
                    "The game exited before its installation could be verified. Check the Steam folder.", "warning");
            }
            else if (_gameNotice == GameNotice.Running) DismissToast();
        }
        NotifyWorkshopListReview();
        OnPropertyChanged(nameof(PendingSummaryText));
        // R-07：在 _conflictUiSyncGate 锁内检查 _allConflicts.Count 并重建混搭矩阵，彻底消除与后台重建之间的无锁竞态
        RebuildConflictSubjectsIfNonEmpty(allowReorder: false);
    }

    // ==================== STATS ====================
    [ObservableProperty] private int _totalModCount;
    [ObservableProperty] private int _enabledModCount;
    [ObservableProperty] private int _workshopModCount;
    [ObservableProperty] private int _localModCount;
    [ObservableProperty] private int _brokenModCount;
    [ObservableProperty] private int _remoteUpdateCount;
    [ObservableProperty] private int _conflictPathCount;
    [ObservableProperty] private int _conflictModCount;
    [ObservableProperty] private string _totalSizeText = "0 MB";

    // ==================== INITIALIZATION & SCAN ====================
    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        await LoadAndIndexAsync(_manualRootOverride);
    }

    public async Task LoadAndIndexAsync(string? manualPath)
    {
        await LoadAndIndexInternalAsync(manualPath, skipPreFlush: false);
    }

    internal Task<bool> LoadForStartupAsync(string? manualPath) =>
        LoadAndIndexInternalAsync(manualPath, skipPreFlush: false);

    private async Task<bool> LoadAndIndexInternalAsync(string? manualPath, bool skipPreFlush, bool triggerBackgroundWorkshopSync = true,
        bool verifyDigests = false, CancellationToken cancellationToken = default, string? acknowledgedListDigest = null,
        IReadOnlyDictionary<string, bool>? acknowledgedSwitches = null)
    {
        // 若仅有草稿预检在途，允许切目录或刷新取消旧预检并接管；若已有其他扫描/写入在途则互斥。
        if (_busyCoordinator.HasOtherActiveCategory(DraftConflictPreviewCoordinator.PreviewBusyCategory))
        {
            return false;
        }

        if (!skipPreFlush && _targetGuard.HasTrustedSnapshot)
        {
            FlushWorkspaceBeforeTransition();
        }

        _previewCoordinator.CancelActivePreview();
        CancelActiveWhitelistRefresh();
        _conflictRebuildCoordinator.CancelActive();
        CancelAutomaticSync();
        var lease = BeginBusy("load-index", Loc.Pick("正在定位 Left 4 Dead 2 安装与索引库…", "Locating Left 4 Dead 2 and its library index…"));
        SetStatus("正在扫描…", "Scanning…");

        var swTotal = Stopwatch.StartNew();
        var switchedDirectory = false;
        GameInstallation? detectedInstallation = null;

        try
        {
            var swProbe = Stopwatch.StartNew();
            var detection = await Task.Run(() => _detectGame(manualPath), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            swProbe.Stop();
            var probeMs = swProbe.Elapsed.TotalMilliseconds;
            var switchedAccount = HasChangedAccount(detection);
            if (_accountStore is not null && _workspaceAutoSave.HasUnsavedChanges && !skipPreFlush)
            {
                if (switchedAccount) MarkAccountStale();
                ShowLocalizedToast("原账号草稿尚未保存。请先处理工作区保存问题，再刷新账号。",
                    "The previous account has unsaved edits. Resolve the save problem before switching.", "warning");
                return false;
            }
            if (switchedAccount)
            {
                ResetAccountWorkshopState();
                ClearAccountContext();
                acknowledgedListDigest = null;
                acknowledgedSwitches = null;
                _draftUndoSwitches = null;
                _reorderedUndo = null;
                ActiveProfileId = null;
                IsApplyReceiptVisible = false;
            }
            _lastDetection = detection;

            SteamRootText = detection.SteamRoot ?? Loc.Pick("未检测到 Steam", "Steam not detected");
            IsGameRunning = detection.GameRunState != GameRunState.NotRunning;
            GameRunStatusText = detection.GameRunState == GameRunState.Unknown
                ? Loc.Pick("无法确认游戏是否已退出", "Could not verify that the game has stopped")
                : IsGameRunning ? Loc.Get("Status.GameRunning") : Loc.Get("Status.GameNotRunning");
            AccountText = detection.Account.IsKnown
                ? $"{GameProbe.MaskSteamId(detection.Account.SteamId64)} ({detection.Account.Confidence})"
                : Loc.Pick("账号未知", "Unknown account");
            AccountEvidenceText = detection.Account.Evidence;

            DiagnosticLogs.Clear();
            foreach (var d in detection.Diagnostics)
            {
                DiagnosticLogs.Add(d);
            }

            if (_lastProfileLoadOutcome is { DiagnosticLine: { Length: > 0 } profileDiag })
            {
                DiagnosticLogs.Add(profileDiag);
            }

            detectedInstallation = detection.Preferred;
            if (detectedInstallation is null)
            {
                ClearAccountContext();
                ClearInstallationUiSnapshot(
                    nextInstallation: null,
                    isIndexReadOnly: false,
                    indexReadOnlyReason: null,
                    resetWorkspaceCoordinator: true);
                await SwitchWatcherSafelyAsync(null);
                InstallRootText = Loc.Pick("未找到 Left 4 Dead 2。请手动选择游戏目录。", "No installation found. Choose the game folder manually.");
                GameDataText = "-";
                BuildIdText = "-";
                SetStatus("未找到游戏目录", "Game folder not found");
                if (manualPath is null)
                    ShowLocalizedToast("未找到游戏，请在「插件与诊断」中选择游戏目录。", "Game not found. Choose a game folder in Diagnostics.", "warning");
                else
                    ShowLocalizedToast("所选目录无效。请重新选择包含 left4dead2 的安装目录，未切换到其他游戏库。",
                        "Invalid folder. Select the L4D2 installation. No other library was selected.", "warning");
                return true; // The first-use UI is usable without a game installation.
            }

            var installation = BindAccountSession(detectedInstallation, detection);
            switchedDirectory = _targetGuard.BeginInstallationContext(installation) || switchedAccount;
            if (switchedDirectory)
            {
                // 切换游戏目录时立刻清空上一目录的 UI 快照与跨目录上下文，避免中途失败或只读缺索引时新旧混用
                ClearInstallationUiSnapshot(
                    nextInstallation: installation,
                    isIndexReadOnly: false,
                    indexReadOnlyReason: null,
                    resetWorkspaceCoordinator: true);
            }
            else
            {
                _previewCoordinator.BeginLibraryTransition(installation.InstallRoot);
            }

            _installation = installation;
            // Preload the target account's whitelist without detaching the current draft.
            // A cancelled or failed scan must leave its autosave baseline intact.
            var account = _readSessionAccount is null ? null :
                new AccountWorkspaceStore(_workDirectory, detection.Account, installation.InstallRoot);
            var workspaceStore = account is null ? _workspaceStateStore :
                new WorkspaceStateStore(Path.Combine(account.DirectoryPath, "workspace_state.json"));
            if (!_hasInjectedOverrideService)
            {
                _overrideService = ConflictOverrideService.ForInstallation(installation, _workDirectory);
            }
            HasInstallation = true;
            _manualRootOverride = installation.InstallRoot;
            InstallRootText = installation.InstallRoot;
            GameDataText = installation.GameDataRoot;
            BuildIdText = installation.BuildId ?? Loc.Pick("未知（手工路径）", "Unknown (manual path)");

            UpdateBusy(lease, verifyDigests
                ? Loc.Pick("正在重新读取 VPK 资源目录…", "Rechecking VPK directories…")
                : Loc.Pick("正在更新本机索引并分析冲突…", "Updating the local index and checking conflicts…"));

            var cachedWorkshopMeta = _workshopClient.LoadCache();
            // 预读该安装目录的白名单非 VPK 集合，使本轮冲突分析直接安全跳过白名单工坊包（不报未检查坏包警告）
            var preloadedWhitelist = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var preWs = workspaceStore.LoadForInstallation(installation.InstallRoot, allowAutoAttributeLegacy: false);
                if (preWs.Snapshot?.WhitelistedNonVpkKeys is { Count: > 0 } wl)
                {
                    foreach (var k in wl) preloadedWhitelist.Add(k);
                }
            }
            catch
            {
            }

            // D2 薄委托：热刷新走 SQLite VPK 条目缓存 + 多核并行，大幅缩短 100+ MOD 库刷新延迟。
            var scanOutcome = await _scanCoordinator.ScanAsync(new LibraryScanRequest
            {
                Installation = installation,
                DatabasePath = CatalogPath,
                BundleWorkDirectory = _workDirectory,
                CachedWorkshopMetadata = cachedWorkshopMeta,
                ConflictAnalyzerOverride = _usesDefaultConflictAnalyzer ? null : _conflictAnalyzer,
                VerifyDigests = verifyDigests,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                WhitelistedNonVpkKeys = preloadedWhitelist.Count > 0 ? preloadedWhitelist : null,
            }, cancellationToken);

            var indexResult = scanOutcome.IndexResult;
            var mods = scanOutcome.Mods;
            var dbPath = scanOutcome.DatabasePath;
            var baseline = scanOutcome.BaselineDocument;
            var hasTrustedSnapshot = scanOutcome.HasTrustedSnapshot;
            var isIndexReadOnly = scanOutcome.IsIndexReadOnly;
            var knownInstallCount = scanOutcome.KnownInstallationCount;
            var indexNotice = DescribeIndexFallback(scanOutcome.IndexUnavailableReason,
                hasTrustedSnapshot, scanOutcome.WriteLockOwner);
            var readOnlyReason = isIndexReadOnly ? indexNotice.Text : null;

            // A refresh of the same library retains its previous snapshot until the
            // post-scan checks finish. Latch the failure before any notification or
            // await: cancellation must not re-enable writes against that old snapshot.
            if (scanOutcome.IndexUnavailableReason is { } failure)
            {
                _indexFault = failure;
                IsReadOnlyMode = true;
                DiagnosticLogs.Add($"[index] {failure}");
            }
            DatabasePathText = dbPath;

            if (!hasTrustedSnapshot)
            {
                // 只读模式当前目录无匹配索引：清空上一目录 UI 快照，绝不覆盖当前目录已持久化在磁盘的草稿！
                ClearInstallationUiSnapshot(
                    nextInstallation: installation,
                    isIndexReadOnly: true,
                    indexReadOnlyReason: readOnlyReason,
                    resetWorkspaceCoordinator: true);
                InstallRootText = installation.InstallRoot;
                GameDataText = installation.GameDataRoot;
                BuildIdText = installation.BuildId ?? Loc.Pick("未知（手工路径）", "Unknown (manual path)");
                DatabasePathText = dbPath;
                _indexFault = scanOutcome.IndexUnavailableReason;
                SetStatus(indexNotice.Chinese, indexNotice.English);
                ShowStatusToast("warning");

                swTotal.Stop();
                LatestScanTelemetry = scanOutcome.BuildTelemetry(
                    probeMs: probeMs,
                    totalMs: swTotal.Elapsed.TotalMilliseconds);
                DiagnosticLogs.Add(LatestScanTelemetry.FormatSanitizedSummary());

                await SwitchWatcherSafelyAsync(installation);
                _watchController.AcknowledgeLoadedAddonListSha256(installation.InstallRoot, baseline.Exists ? baseline.Sha256 : null);
                LoadCapabilities();
                await RunStartupRecoveryInspectionAsync(installation, forceOpenIfActionable: false);
                return true; // Read-only mode is a supported startup state.
            }

            var scopeReport = scanOutcome.ScopeReport!;
            var conflictReport = scanOutcome.ConflictReport!;
            var effectByKey = scanOutcome.EffectsByKey;
            var conflictsByMod = scanOutcome.ConflictsByMod;

            var swUiCommit = Stopwatch.StartNew();

            var accountState = ReadAccountState(account);
            var rememberList = !isIndexReadOnly && !IsGameRunning && !IsLaunchPending &&
                (account is null || accountState?.IsCurrentOwner == true);
            var (workshopList, legacyPatch, subscriptions) = await Task.Run(() =>
                (new WorkshopListContinuity(account?.DirectoryPath ?? _workDirectory).Inspect(installation, baseline, mods,
                    rememberList && SteamLocator.IsGameConfirmedStopped(),
                    acknowledgedListDigest, acknowledgedSwitches), _overrideService.InspectLegacyPatch(installation),
                    account is not null && detection.Account.IsActiveSession
                        ? _subscriptionReader.ReadForExactAccount(detection.SteamRoot, detection.Account) : null),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var allowAutoAttributeLegacy = !isIndexReadOnly && detection.Candidates.Count <= 1 && knownInstallCount <= 1;
            var autoSave = account is null ? _workspaceAutoSave : new WorkspaceAutoSaveCoordinator(workspaceStore);
            var workspaceLoad = autoSave.LoadForInstallation(installation.InstallRoot, allowAutoAttributeLegacy);
            _accountStore = account;
            _accountState = accountState;
            _hasPreviousWorkspace = account is not null && File.Exists(Path.Combine(_workDirectory, "workspace_state.json"));
            _workspaceStateStore = workspaceStore;
            _workspaceAutoSave = autoSave;
            _installation = installation;
            _baselineDocument = baseline;
            _targetGuard.CommitTrustedSnapshot(installation, baseline.Path, isIndexReadOnly, readOnlyReason);
            if (switchedDirectory && !switchedAccount &&
                _crashAnalyzer.LoadLatest() is { InstallationRoot: { } root } saved &&
                string.Equals(root, GameInstallation.NormalizeInstallRoot(installation.InstallRoot), StringComparison.OrdinalIgnoreCase))
                LatestCrashReport = saved;
            HasInstallation = true;
            HasTrustedSnapshot = true;
            IsReadOnlyMode = isIndexReadOnly || _indexFault is not null;
            SetWorkshopListReview(workshopList, needsRefresh: false);
            SetLegacyPatch(legacyPatch);
            SyncWriteCapabilityDisplay();

            var scopeByKey = scopeReport.Items.ToDictionary(i => i.StableKey, StringComparer.Ordinal);
            Behaviors.ThumbnailLoader.RefreshFileMetadata();
            var prevSelectedKey = switchedDirectory ? null : SelectedMod?.StableKey;
            _allMods.Clear();
            foreach (var mod in mods)
            {
                scopeByKey.TryGetValue(mod.StableKey, out var scopeInfo);
                effectByKey.TryGetValue(mod.StableKey, out var effect);
                WorkshopItemMetadata? wMeta = null;
                if (!string.IsNullOrWhiteSpace(mod.WorkshopId))
                {
                    cachedWorkshopMeta.TryGetValue(mod.WorkshopId, out wMeta);
                }

                var paths = conflictsByMod.TryGetValue(mod.StableKey, out var pList)
                    ? (IReadOnlyList<string>)pList
                    : Array.Empty<string>();

                _allMods.Add(new ModItemViewModel(
                    mod,
                    scopeInfo,
                    effect,
                    wMeta,
                    paths,
                    RecalculatePending,
                    RecalculatePickedCount));
            }

            // A3 按安装目录隔离加载工作区状态（仅单安装时自动归属旧版 v1 数据，多安装保留旧数据供用户显式导入）
            var restoredDraftCount = 0;
            _suppressWorkspaceAutoSave = true;
            try
            {
                var savedWorkspace = workspaceLoad.Snapshot ?? new WorkspaceStateSnapshot();
                // A confirmed owner can still have unapplied choices that coincide
                // with another user's earlier writes. Keep those across reloads.
                if (_accountStore is not null) _pendingAccountChoices = savedWorkspace.DraftOverrides;
                RestoreWorkspaceCollections(savedWorkspace);

                if (savedWorkspace.DraftOverrides.Count > 0)
                {
                    foreach (var m in _allMods)
                    {
                        if (savedWorkspace.DraftOverrides.TryGetValue(m.StableKey, out var savedEnabled)
                            && (savedEnabled != m.DiskEnabled || m.IsUnlisted))
                        {
                            m.SetDraftSilent(savedEnabled, registerUnlisted: true);
                            restoredDraftCount++;
                        }
                    }
                }
            }
            finally
            {
                _suppressWorkspaceAutoSave = false;
            }

            _lastObservedDraftDigest = WorkspaceStateStore.ComputeContentDigest(BuildCurrentWorkspaceSnapshot());
            RefreshWorkspacePersistenceProperties();

            var patchModDiskEnabled = _allMods.FirstOrDefault(m =>
                string.Equals(m.AddonListKey, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase))?.DiskEnabled == true;
            _previewCoordinator.CommitDiskReport(installation, conflictReport, conflictsByMod, patchModDiskEnabled);

            swUiCommit.Stop();
            var conflictGroupMs = await RebuildConflictsFromActiveReportAsync(migrateMatchedLegacyKeys: true);
            swUiCommit.Start();

            ActiveOverrideRuleCount = _overrideService.LoadRules().Count;
            HasOrphanOverridePatchFile = ActiveOverrideRuleCount == 0
                && File.Exists(Path.Combine(installation.AddonsRoot, ConflictOverrideService.PatchFileName));
            LatestMemoryBudget = scanOutcome.MemoryBudget;
            RefreshMissingOverrideSourceStatus();
            await RefreshSafehousePluginStateAsync(scanOutcome.BundleStatus);
            UpdateStats();
            _suppressWorkspaceAutoSave = true;
            try
            {
                RecalculatePending();
            }
            finally
            {
                _suppressWorkspaceAutoSave = false;
            }

            RecalculatePickedCount();
            _modSearchDebouncer.CancelPending();
            ApplyFilter();
            _profilePickerSearchDebouncer.CancelPending();
            ApplyProfilePickerFilter();
            RebuildProfileCards();

            UpdateAccountSummary(subscriptions);

            // Watch the committed library even if Steam changed accounts during the scan.
            var loadedAddonListSha256 = baseline.Exists ? baseline.Sha256 : null;
            _watchNotification.SetCurrentInstallation(installation.InstallRoot);
            _watchNotification.ClearAfterRefresh(loadedAddonListSha256);
            SyncExternalWatchProperties();
            await SwitchWatcherSafelyAsync(installation);
            _watchController.AcknowledgeLoadedAddonListSha256(installation.InstallRoot, loadedAddonListSha256);
            if (!SessionStillMatches())
            {
                MarkAccountStale();
                return false;
            }
            _indexFault = scanOutcome.IndexUnavailableReason;
            IsReadOnlyMode = isIndexReadOnly;
            NotifyAccountContext();
            var portableWarning = _usesCustomDataRoot ? null : AppDataPaths.PortableDataWarning;
            if (!string.IsNullOrWhiteSpace(portableWarning))
            {
                DiagnosticLogs.Add(portableWarning);
                ShowToast(DataRootWarningText ?? portableWarning, "warning");
            }
            else if (workspaceLoad.IsUnsupportedVersion)
            {
                DiagnosticLogs.Add($"[workspace] {workspaceLoad.ErrorMessage}");
                ShowLocalizedToast("工作区由新版管理器保存。当前版本无法读写草稿，请升级后再打开。原文件和备份均已保留。",
                    "A newer manager saved this workspace. Update to read or save drafts. Your files and backups are unchanged.", "error");
            }
            else if (workspaceLoad.IsAllCorrupted)
            {
                DiagnosticLogs.Add($"[workspace] {workspaceLoad.ErrorMessage}");
                ShowLocalizedToast($"工作区进度文件及所有备份均无法解析（{workspaceLoad.ErrorMessage}），已保留原文件未覆盖。",
                    "Could not read the workspace or its backups. Original files were kept.", "error");
            }
            else if (workspaceLoad.IsRecovered)
            {
                var srcName = Path.GetFileName(workspaceLoad.SourcePath);
                ShowLocalizedToast($"工作区主文件异常，已自动从备份「{srcName ?? "备份"}」恢复（{restoredDraftCount} 项草稿 / {_ignoredConflictKeys.Count} 项已忽略冲突）。",
                    $"Restored workspace from {srcName ?? "backup"}. Draft changes {restoredDraftCount} · Ignored conflicts {_ignoredConflictKeys.Count}.", "warning");
            }
            else if (workspaceLoad.HasUnassignedLegacyState)
            {
                ShowLocalizedToast("检测到旧版全局草稿，未自动套用。可在底部导入旧版草稿。",
                    "An earlier draft was found. To use it in this game folder, import it manually.", "info");
            }
            else if (restoredDraftCount > 0)
            {
                ShowLocalizedToast($"已自动恢复当前目录上次未提交的 {restoredDraftCount} 项修改草稿。",
                    $"Restored {restoredDraftCount} draft changes for this game folder.", "info");
            }

            SelectedMod = FilteredMods.FirstOrDefault(m => m.StableKey == prevSelectedKey)
                          ?? FilteredMods.FirstOrDefault();

            swUiCommit.Stop();
            swTotal.Stop();

            LatestScanTelemetry = scanOutcome.BuildTelemetry(
                probeMs: probeMs,
                conflictGroupMs: conflictGroupMs,
                uiCommitMs: swUiCommit.Elapsed.TotalMilliseconds,
                totalMs: swTotal.Elapsed.TotalMilliseconds,
                conflictGroupCount: _allConflicts.Count);
            DiagnosticLogs.Add(LatestScanTelemetry.FormatSanitizedSummary());

            if (baseline.Problem is { } listProblem)
                DiagnosticLogs.Add($"[addonlist] {listProblem}");
            if (readOnlyReason is not null)
            {
                SetStatus(indexNotice.Chinese, indexNotice.English);
                ShowStatusToast("warning");
            }
            else if (baseline.Problem is { } listToastProblem && !workspaceLoad.IsAllCorrupted && !workspaceLoad.IsUnsupportedVersion)
            {
                ShowLocalizedToast(
                    $"addonlist.txt 存在读取异常（{listToastProblem}）。请点击顶部「检查并修复清单」查看处理方式。",
                    $"addonlist.txt issue ({listToastProblem}). Click 'Inspect & repair list' above for details.",
                    "warning");
            }
            else if (indexResult is not null)
            {
                SetStatus($"库内 {mods.Count} 项（解析 {indexResult.Inspected} / 复用 {indexResult.Reused}，{indexResult.Elapsed.TotalMilliseconds:F0} ms）",
                    $"{mods.Count} mods · {indexResult.Inspected} inspected · {indexResult.Reused} reused · {indexResult.Elapsed.TotalMilliseconds:F0} ms");
                foreach (var d in indexResult.Diagnostics)
                {
                    DiagnosticLogs.Add($"[index] {d}");
                }
            }

            if (verifyDigests && !isIndexReadOnly && indexResult is not null)
            {
                var problems = mods.Count(m => m.IsBroken);
                SetStatus(
                    $"目录复核结束 · 对比 {indexResult.DigestVerified} 项 · 发现变化 {indexResult.DigestMismatched} 项 · 异常 {problems} 项",
                    $"Directory check finished · {indexResult.DigestVerified} compared · {indexResult.DigestMismatched} changed · {problems} issues");
                DiagnosticLogs.Add(StatusLine);
                ShowStatusToast(problems > 0 || indexResult.RejectedStaleWrites > 0 ? "warning" : "info");
            }
            LoadCapabilities();

            // 0) B2 启动/切目录只读自检（绝不自动回滚；无未完成操作时零弹窗、零干扰）
            await RunStartupRecoveryInspectionAsync(installation, forceOpenIfActionable: false);

            // 扫描与首屏提交已全部完成，立即释放 BusyLease 解锁界面；
            // 后续外网工坊同步与 D 通道待预下载检测转入后台异步执行，避免弱网/无代理时卡住首屏转圈。
            EndBusy(ref lease);

            if (triggerBackgroundWorkshopSync && AutoSyncWorkshop && _indexFault is null)
            {
                var missingMetaIds = _allMods
                    .Where(m => (m.IsWorkshop || m.IsLocalStagedProxy)
                                && !string.IsNullOrWhiteSpace(m.WorkshopId)
                                && !m.HasWorkshopTitle
                                && !(m.WorkshopMeta?.IsInUnavailableCooldown ?? false))
                    .Select(m => m.WorkshopId!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                _ = RunPostScanBackgroundWorkshopTasksAsync(installation, missingMetaIds, subscriptions);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (switchedDirectory && !HasTrustedSnapshot) await SwitchWatcherSafelyAsync(null);
            SetStatus("已取消 VPK 目录复核。", "Directory check canceled.");
            ShowStatusToast("info");
            return false;
        }
        catch (Exception ex)
        {
            if (switchedDirectory)
            {
                ClearInstallationUiSnapshot(
                    nextInstallation: detectedInstallation,
                    isIndexReadOnly: false,
                    indexReadOnlyReason: null,
                    resetWorkspaceCoordinator: true);
                await SwitchWatcherSafelyAsync(null);
            }

            DiagnosticLogs.Add($"[scan] {ex.GetType().Name}: {ex.Message}");
            SetStatus($"扫描失败：{ex.Message}", "Scan failed. Review the diagnostic log and retry.");
            ShowStatusToast("error");
            return false;
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    private void ClearInstallationUiSnapshot(
        GameInstallation? nextInstallation,
        bool isIndexReadOnly,
        string? indexReadOnlyReason,
        bool resetWorkspaceCoordinator)
    {
        _installation = nextInstallation;
        _baselineDocument = null;
        SetWorkshopListReview(new WorkshopListReview(0), needsRefresh: false);
        SetLegacyPatch(null);
        _lastConflictReport = null;
        _targetGuard.MarkNoTrustedSnapshot(nextInstallation, isIndexReadOnly, indexReadOnlyReason);
        _indexFault = null;
        _previewCoordinator.ClearReport(nextInstallation?.InstallRoot);
        CancelActiveWhitelistRefresh();
        _conflictRebuildCoordinator.CancelActive();
        _modSearchDebouncer.CancelPending();
        _conflictSearchDebouncer.CancelPending();
        _profilePickerSearchDebouncer.CancelPending();
        _watchNotification.SetCurrentInstallation(nextInstallation?.InstallRoot);
        SyncExternalWatchProperties();

        if (resetWorkspaceCoordinator)
        {
            _workspaceAutoSave.ResetForNoInstallation();
        }

        if (nextInstallation is null)
        {
            _recoveryCoordinator.ResetForNoInstallation();
            SyncStartupRecoveryProperties();
        }

        _suppressWorkspaceAutoSave = true;
        try
        {
            _allMods.Clear();
            _allConflicts.Clear();
            _ignoredConflictKeys.Clear();
            _whitelistedNonVpkKeys.Clear();
            _manualCampaignFamilyGroups.Clear();
            FilteredMods.Clear();
            FilteredConflicts.Clear();
            ConflictSubjects.Clear();
            _stickySubjectOrder.Clear();
            ProfilePickerMods.Clear();
            PendingSyncItems.Clear();
            ImportItems.Clear();
            ResetImportFilter();

            SelectedMod = null;
            SelectedConflict = null;
            SelectedConflictSubject = null;
            LatestPatchReceipt = null;
            BenignConflictCount = 0;
            PendingOverridePreview = null;
            IsOverrideConfirmOpen = false;
            ActiveOverrideRuleCount = 0;
            HasOrphanOverridePatchFile = false;
            HasMissingOverrideSourceWarning = false;
            MissingOverrideSourceSummary = string.Empty;
            PendingProfile = null;
            PendingProfileDiverged = false;
            LastJournalPath = null;
            LastImportReceipt = null;
            IsLaunchPending = false;
            LoadedPackPath = null;
            LoadedPackInspectionFailed = false;
            LoadedPackSummary = null;
            LoadedPackSpaceSummary = null;
            HasLoadedPackSpaceWarning = false;
            HasLoadedPack = false;
            CanCommitImport = false;
            MissingWorkshopCountInLoadedPack = 0;
            _verifiedLoadedPackSha256 = null;
            _verifiedImportPlan = null;
            _previewSpace = null;
            _confirmedCurrentPlan = false;
            ClearSubscriptionState();
            PendingSyncBannerText = string.Empty;

            HasInstallation = nextInstallation is not null;
            HasTrustedSnapshot = false;
            IsReadOnlyMode = isIndexReadOnly;
            NotifyAccountContext();
            IsDraftConflictPreview = false;
            IsDraftConflictPreviewStale = false;
            UncheckedConflictModCount = 0;
            ConflictPathCount = 0;
            ConflictModCount = 0;
            PickedModCount = 0;
            PickedTotalSizeText = "0 MB";
            ClearPluginStatus();
            LatestMemoryBudget = null;
            LatestScanTelemetry = null;
            LatestCrashReport = null;
            IsCrashDialogOpen = false;
            IsCrashRawLogExpanded = false;

            SyncWriteCapabilityDisplay();
            LoadCapabilities();
            RefreshConflictBannerPresentation();
            RefreshWorkspacePersistenceProperties();
            UpdateStats();
            RebuildProfileCards();
            RecalculatePending();
            OnPropertyChanged(nameof(HasPendingSync));
            OnPropertyChanged(nameof(CanUndoLastApply));
        }
        finally
        {
            _suppressWorkspaceAutoSave = false;
            _lastObservedDraftDigest = WorkspaceStateStore.EmptyContentDigest;
        }
    }

    private void RefreshDiagnosticContextText()
    {
        NotifyAccountContext();
        if (_installation is null)
        {
            InstallRootText = _lastDetection is { Preferred: null }
                ? Loc.Pick("未找到 Left 4 Dead 2。请手动选择游戏目录。", "No installation found. Choose the game folder manually.")
                : Loc.Pick("尚未选择游戏目录", "No game folder selected");
        }
        else if (_installation.BuildId is null)
        {
            BuildIdText = Loc.Pick("未知（手工路径）", "Unknown (manual path)");
        }
        if (_lastDetection is { } detection)
        {
            if (!detection.Account.IsKnown) AccountText = Loc.Pick("账号未知", "Unknown account");
            if (detection.SteamRoot is null) SteamRootText = Loc.Pick("未检测到 Steam", "Steam not detected");
        }
        SyncWriteCapabilityDisplay();
    }

    private void SyncWriteCapabilityDisplay()
    {
        IsGameDirectoryReadOnly = _targetGuard.GameDirectoryWriteCapability == WriteCapability.ReadOnly;
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
        WriteCapabilityText = _targetGuard.GameDirectoryWriteCapability switch
        {
            WriteCapability.Writable => Loc.Pick("可写（已实测）", "Write test passed"),
            WriteCapability.ReadOnly => Loc.Pick($"游戏目录不可写：{_targetGuard.GameDirectoryWriteProblem ?? "无写入权限"}（只读查看仍可用）",
                "Write access denied. You can still browse this library."),
            _ => IsReadOnlyMode
                ? Loc.Pick("游戏目录未探测（当前仅索引库处于只读模式）", "Game folder not tested. The index is read-only.")
                : Loc.Pick("未探测（只读扫描模式）", "Not tested (read-only scan)"),
        };
    }

    private void UpdateStats()
    {
        TotalModCount = _allMods.Count;
        EnabledModCount = _allMods.Count(m => m.DraftEnabled);
        WorkshopModCount = _allMods.Count(m => m.Source == ModSource.Workshop);
        LocalModCount = _allMods.Count(m => m.Source == ModSource.Local);
        BrokenModCount = _allMods.Count(m => m.HasEffectiveProblem);
        RemoteUpdateCount = _allMods.Count(m => m.HasRemoteUpdate);

        TotalSizeText = ModItemViewModel.FormatBytes(_allMods.Sum(m => m.Mod.TotalBytes));
    }

    /// <summary>异步释放文件监听与后台协调器（供自动化测试或异步生命周期调用）。</summary>
    public async Task ShutdownWatchersAsync()
    {
        if (Interlocked.Exchange(ref _shutdownExecuted, 1) != 0)
        {
            return;
        }

        StopBackgroundWork();

        try
        {
            await _watchController.DisposeAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Watcher shutdown failed: {0}", ex.GetType().Name);
        }
    }

    /// <summary>窗口真正关闭（Closed）时调用，最小化到托盘绝不触发；同步等待句柄释放且避免 UI 线程死锁。</summary>
    public void ShutdownOnExit()
    {
        if (Interlocked.Exchange(ref _shutdownExecuted, 1) != 0)
        {
            return;
        }

        StopBackgroundWork();

        try
        {
            if (!Task.Run(() => _watchController.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3)))
                Trace.TraceWarning("Watcher shutdown exceeded three seconds.");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Watcher shutdown failed: {0}", ex.GetBaseException().GetType().Name);
        }
    }

    private void StopBackgroundWork()
    {
        _updates?.Shutdown();
        ((System.Collections.Specialized.INotifyCollectionChanged)Activity.Items).CollectionChanged -= OnActivityItemsChanged;
        PropertyChanged -= OnShellAndHomeDependencyChanged;
        Confirm.OpenStateChanged -= OnShellChildModalStateChanged;
        Palette.OpenStateChanged -= OnShellChildModalStateChanged;
        CancelAutomaticSync();
        _prefetchCts?.Cancel();
        _workshopCloudCts?.Cancel();
        if (IsVerifyingIndex) VerifyLibraryIndexCommand.Cancel();
        if (IsSubscribing) SubscribeMissingOnSteamCommand.Cancel();
        StopGameMonitor();
        (Activity as ActivityLogService)?.Dispose();
        CancelActiveWhitelistRefresh();
        FlushPendingBackgroundPersist(notifyOnError: false, disposeTimer: true);
        DetachAppearanceSubscriptions();
        BackgroundService.DetachThemeService();
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        FontScaleService.FontScaleChanged -= OnFontScaleChanged;
        _launchPreferencesDebouncer.FlushNow();
        _launchPreferencesDebouncer.Dispose();
        _modSearchDebouncer.Dispose();
        _conflictSearchDebouncer.Dispose();
        _profilePickerSearchDebouncer.Dispose();
        _conflictRebuildCoordinator.Dispose();
        _watchController.BatchReady -= OnAddonWatchBatchReady;
    }
}
