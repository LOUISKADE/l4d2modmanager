using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private IReadOnlyList<int> _lastZombiePids = Array.Empty<int>();
    [ObservableProperty] private int _ignoredZombiePidCount;
    [ObservableProperty] private string _zombieProcessStatusText = string.Empty;
    public bool HasIgnoredZombieProcesses => IgnoredZombiePidCount > 0;

    partial void OnIgnoredZombiePidCountChanged(int value) =>
        OnPropertyChanged(nameof(HasIgnoredZombieProcesses));

    private void RefreshZombieProcessStatusText()
    {
        if (_lastZombiePids.Count > 0)
        {
            var pidList = string.Join(", ", _lastZombiePids);
            ZombieProcessStatusText = Loc.Format("Status.ZombiePidsIgnored", _lastZombiePids.Count, pidList);
        }
        else
        {
            ZombieProcessStatusText = string.Empty;
        }
    }
    // ==================== LAUNCH OPTIONS MANAGER ====================
    [ObservableProperty] private bool _launchSkipIntro = true;
    [ObservableProperty] private bool _launchEnableConsole;
    [ObservableProperty] private bool _launchHighPriority;
    [ObservableProperty] private bool _launchLowViolence;
    [ObservableProperty] private string _customLaunchArguments = string.Empty;

    public string EffectiveLaunchArgsPreview
    {
        get
        {
            var args = BuildGameLaunchArguments();
            return string.IsNullOrWhiteSpace(args)
                ? Loc.Pick("纯净启动（无额外参数）", "Clean launch (no extra args)")
                : args;
        }
    }

    partial void OnLaunchSkipIntroChanged(bool value) => OnLaunchOptionsChanged();
    partial void OnLaunchEnableConsoleChanged(bool value) => OnLaunchOptionsChanged();
    partial void OnLaunchHighPriorityChanged(bool value) => OnLaunchOptionsChanged();
    partial void OnLaunchLowViolenceChanged(bool value) => OnLaunchOptionsChanged();
    partial void OnCustomLaunchArgumentsChanged(string value) => OnLaunchOptionsChanged(typing: true);

    private bool _suppressLaunchPrefSave;

    private void OnLaunchOptionsChanged(bool typing = false)
    {
        OnPropertyChanged(nameof(EffectiveLaunchArgsPreview));
        OnPropertyChanged(nameof(LaunchArgsSummary));
        if (_suppressLaunchPrefSave) return;
        if (typing)
        {
            _launchPreferencesDebouncer.Schedule();
            return;
        }

        // An immediate checkbox save also captures any pending argument edits.
        _launchPreferencesDebouncer.CancelPending();
        PersistLaunchPreferences();
    }

    private void PersistLaunchPreferences()
    {
        try
        {
            var existing = _syncPreferences.Load();
            _syncPreferences.Save(existing with
            {
                LaunchSkipIntro = LaunchSkipIntro,
                LaunchEnableConsole = LaunchEnableConsole,
                LaunchHighPriority = LaunchHighPriority,
                LaunchLowViolence = LaunchLowViolence,
                LaunchInDebugMode = LaunchInDebugMode,
                CustomLaunchArguments = CustomLaunchArguments ?? string.Empty,
            });
        }
        catch
        {
            // 启动偏好持久化失败不阻塞交互
        }
    }

    private void LoadLaunchPreferences()
    {
        _suppressLaunchPrefSave = true;
        try
        {
            var prefs = _syncPreferences.Load();
            LaunchSkipIntro = prefs.LaunchSkipIntro;
            LaunchEnableConsole = prefs.LaunchEnableConsole;
            LaunchHighPriority = prefs.LaunchHighPriority;
            LaunchLowViolence = prefs.LaunchLowViolence;
            LaunchInDebugMode = prefs.LaunchInDebugMode;
            CustomLaunchArguments = prefs.CustomLaunchArguments ?? string.Empty;
        }
        catch
        {
        }
        finally
        {
            _suppressLaunchPrefSave = false;
            OnPropertyChanged(nameof(EffectiveLaunchArgsPreview));
            OnPropertyChanged(nameof(LaunchArgsSummary));
        }
    }

    // ==================== GAME LAUNCH (F12) ====================
    internal IGameMenuRecovery MenuRecovery { get; set; } = new GameMenuRecovery();
    private enum GameNotice { None, TimedOut, Running }
    private GameNotice _gameNotice;

    [RelayCommand]
    private async Task RestoreGameMenuAsync()
    {
        var installation = _installation;
        if (!IsGameRunning || IsBusy || IsLaunchPending || installation is null) return;
        var service = MenuRecovery;
        var target = await Task.Run(() => service.Inspect(installation));
        if (target is null || !ReferenceEquals(_installation, installation) || IsBusy || !IsGameRunning)
        {
            ShowLocalizedToast("无法核对当前 Steam 游戏窗口。请确认只运行了这一份游戏，并检查所选目录。",
                "Could not verify the Steam game window. Check the selected installation and close other game instances.", "warning");
            return;
        }
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("唤回游戏菜单", "Restore game menu"),
            Message = Loc.Pick(
                "从「附加内容」返回后只剩背景时，可请游戏重新显示菜单。请先确认不在对局中，等待工坊加载完成。游戏可能重新整理清单，退出后请刷新核对。\n\n下次从附件页返回，请用鼠标点「完成」。",
                "If only the background remains after leaving Add-ons, ask the game to show its menu. Wait for Workshop loading and make sure you are outside a match. The game may refresh its list. Review it after exiting.\n\nNext time, click Done in Add-ons."),
            DetailText = Loc.Pick($"已核对游戏进程 {target.Pid}。只请求 gameui_activate，不强制退出或写入游戏配置。",
                $"Verified game process {target.Pid}. Requests only gameui_activate. No force quit or configuration edits."),
            PrimaryButtonText = Loc.Pick("唤回菜单", "Restore menu"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
        });
        if (choice != ConfirmResult.Primary || IsBusy || !IsGameRunning || IsLaunchPending ||
            !ReferenceEquals(_installation, installation)) return;
        var lease = BeginBusy("restore-game-menu", Loc.Pick("正在核对游戏窗口…", "Checking the game window…"));
        try
        {
            if (await Task.Run(async () => service.Inspect(installation) == target &&
                await service.RequestAsync(installation, target).ConfigureAwait(false)) && IsGameRunning &&
                ReferenceEquals(installation, _installation))
            {
                ShowLocalizedToast("已发送唤回请求。请切回游戏核对菜单，退出后刷新清单。",
                    "Request sent. Check the menu in-game and refresh your list after exiting.", "info");
                _gameNotice = GameNotice.Running;
            }
            else
                ShowLocalizedToast("窗口已变化或游戏未确认请求。请检查游戏，不会自动重试。",
                    "The window changed or the game did not acknowledge the request. Check the game. No automatic retry.", "warning");
        }
        catch (Exception ex)
        {
            ShowOperationError("唤回菜单未完成", "Menu request failed.", ex.Message);
        }
        finally { EndBusy(ref lease); }
    }

    private long _launchRequestedAt;
    private CrashAnalyzer.ConsoleCheckpoint? _preLaunchConsole;
    [ObservableProperty] private bool _isLaunchPending;
    public string DisplayGameStatus => IsLaunchPending ? Loc.Pick("等待游戏进程", "Waiting for game") : GameRunStatusText;

    partial void OnIsLaunchPendingChanged(bool value)
    {
        NotifyWorkshopListReview();
        OnPropertyChanged(nameof(CanLaunchGame));
        OnPropertyChanged(nameof(DisplayGameStatus));
    }

    partial void OnGameRunStatusTextChanged(string value) => OnPropertyChanged(nameof(DisplayGameStatus));

    // A running process protects every installation. It can confirm a launch only
    // after the monitor has matched its executable and PID to the selected copy.
    internal void ObserveRunningCopy(bool matches)
    {
        IsGameRunning = true;
        if (matches)
        {
            ObserveGameLaunch(System.Environment.TickCount64, matched: true);
            return;
        }

        _preLaunchConsole = null;
        IsLaunchPending = false;
        if (_installation is null) return;
        DiagnosticLogs.Add(Loc.Pick("正在运行的游戏与当前目录未能唯一匹配。继续保护游戏文件，本次不关联此库的清单或退出报告。",
            "The running instance could not be matched to this folder. Game files stay protected. The list and exit report will not be linked to this library."));
        ShowLocalizedToast("游戏已启动，尚未匹配所选目录。请核对 Steam 中的安装位置。",
            "Game detected. Check whether Steam launched the selected installation.", "warning");
        _gameNotice = GameNotice.Running;
    }

    internal void ObserveGameLaunch(long now, bool matched = false)
    {
        if (!IsLaunchPending && !(IsGameRunning && _gameNotice == GameNotice.TimedOut)) return;
        if (IsGameRunning)
        {
            if (!matched) return;
            IsLaunchPending = false;
            ShowLocalizedToast("游戏已启动。请等工坊加载完成，从附件页返回时点击「完成」。",
                "Game detected. Wait for Workshop loading, then click Done when leaving Add-ons.", "success");
            _gameNotice = GameNotice.Running;
        }
        else if (now - _launchRequestedAt >= 45000)
        {
            _preLaunchConsole = null;
            IsLaunchPending = false;
            ShowLocalizedToast("尚未检测到游戏进程。请检查 Steam 登录、启动确认或下载队列后重试。",
                "Game process not detected. Check Steam sign-in, launch prompts and downloads before retrying.", "warning");
            _gameNotice = GameNotice.TimedOut;
        }
    }

    private async Task<bool> LaunchListStillCurrentAsync()
    {
        var selected = _installation;
        var baseline = _baselineDocument;
        if (selected is null || !EnsureAccountCurrent() || !CanLaunchGame) return false;
        if (baseline is null) return true; // No snapshot in a read-only, unindexed library.
        var current = await Task.Run(() => new AddonListReader().Read(selected.AddonListPath));
        if (!CanLaunchGame || !ReferenceEquals(selected, _installation) || !ReferenceEquals(baseline, _baselineDocument) || !EnsureAccountCurrent())
            return false;
        if (current.Sha256 == baseline.Sha256 && current.HasSameSemantics(baseline))
            return true;
        ShowLocalizedToast("启动前发现清单在其他地方发生变化。请先刷新，核对启用项后再启动。",
            "The add-on list changed elsewhere. Refresh and review enabled items before launching.", "warning");
        return false;
    }

    private async Task RequestGameLaunchAsync(string reviewedArguments, string? reviewedRoot)
    {
        if (!await LaunchListStillCurrentAsync() || _installation is null) return;
        if (reviewedArguments != BuildGameLaunchArguments() ||
            !OperationTargetGuard.PathsEqual(reviewedRoot, _installation.InstallRoot))
        {
            ShowLocalizedToast("启动选项或游戏目录已变化，请重新核对后启动。", "The launch options or game folder changed. Review before launching.", "warning");
            return;
        }
        try
        {
            _preLaunchConsole = _installation is { } game ? CrashAnalyzer.CaptureConsole(game.GameDataRoot) : null;
            // Another copy can start while the launch confirmation or an apply is open.
            if (!SteamLocator.IsGameConfirmedStopped() || !EnsureAccountCurrent())
            {
                _preLaunchConsole = null;
                if (!_accountStale)
                    ShowLocalizedToast("无法确认游戏已退出，请刷新后重试。",
                        "Could not verify that the game has stopped. Refresh and retry.", "warning");
                return;
            }
            _shellService.OpenUri(BuildGameLaunchUri());
            _launchRequestedAt = System.Environment.TickCount64;
            IsLaunchPending = true;
            ShowLocalizedToast("已发送启动请求，正在等待 Steam 启动游戏。", "Launch requested. Waiting for Steam to start the game.", "info");
        }
        catch (Exception ex)
        {
            _preLaunchConsole = null;
            IsLaunchPending = false;
            ShowOperationError("无法向 Steam 发送请求", "Could not contact Steam.", ex.Message);
        }
    }

    // Both launch buttons ultimately send an AppID to Steam. It cannot be told
    // to use a specific copy by passing the selected add-on folder in the URI.
    private async Task<bool> ReviewGameLaunchAsync(string reviewedArguments, bool viaLoadout)
    {
        var original = _installation;
        if (original is null || !EnsureAccountCurrent() || !CanLaunchGame) return false;
        var digest = _lastObservedDraftDigest;
        if (!await LaunchListStillCurrentAsync()) return false;
        var ambiguous = !original.ManifestValid || _lastDetection?.Candidates.Any(candidate =>
            candidate.IsUsable && candidate.ManifestValid && candidate.NormalizedKey != original.NormalizedKey) == true;
        var tokens = reviewedArguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim('"')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directMap = tokens.Contains("+map") && _allMods.Any(m => m.IsWorkshop &&
            (viaLoadout || m.DraftEnabled || m.DiskEnabled || m.IsUnlisted));
        var clearLog = tokens.Contains("-conclearlog");
        var switched = _listReview.SwitchedOnCount;
        var orderChanged = _listReview.HasOrderChange;
        var missing = _listReview.MissingCount + (_listReview.MissingOverride ? 1 : 0);
        var reviewList = switched > 0 || missing > 0 || orderChanged;
        if (directMap || clearLog || ambiguous || reviewList)
        {
            var proceed = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = reviewList ? Loc.Pick("启动前核对 MOD 清单", "Review add-ons before launching") :
                    ambiguous ? Loc.Pick("核对 Steam 启动目录", "Check the Steam installation") :
                    Loc.Pick("核对启动参数", "Review launch options"),
                Message = string.Join("\n\n", new[]
                {
                    switched > 0 ? Loc.Pick($"有 {switched} 个原本停用的项目重新启用，可能在进关时加载。可以取消启动，核对这些开关。",
                        $"{switched} previously disabled items are enabled and could load in-game. Cancel to review the switches.") : null,
                    orderChanged ? Loc.Pick("已启用的工坊 MOD 顺序改变了。同名资源可能由另一份 MOD 提供。可取消启动，先核对清单或冲突页。",
                        "The order of active Workshop mods changed. A different mod may supply the same resource. Cancel to review the list or check Conflicts.") : null,
                    missing > 0 ? Loc.Pick($"本地有 {missing} 个项目未列入清单，游戏仍可能加载。继续启动后，请等待附加内容加载完成再进关。",
                        $"{missing} local items are missing from the list but could still load. Wait for Add-ons to finish loading before starting a map.") : null,
                    ambiguous ? Loc.Pick("Steam 将按游戏编号 550 启动，可能打开另一份安装。应用更改只会修改下方所选目录。请先在 Steam 中核对安装位置。",
                        "Steam will launch AppID 550 and may open a different installation. Changes will apply only to the folder below. Check the installation in Steam first.") : null,
                    directMap ? Loc.Pick("使用 +map 直接进关时，游戏可能尚未挂载工坊内容，退出后清单也可能缺项。建议移除 +map，等主菜单的附加内容加载后再进关。",
                        "+map can start a map before Workshop files mount and leave entries missing on exit. Remove +map and wait for Add-ons at the main menu first.") : null,
                    clearLog ? Loc.Pick("自定义参数 -conclearlog 会清空原有控制台日志。要保留记录，请移除该参数。",
                        "The custom -conclearlog option clears the existing console log. Remove it to keep your history.") : null,
                }.Where(s => s is not null)),
                DetailText = ambiguous ? original.InstallRoot : null,
                PrimaryButtonText = Loc.Pick("确认并继续", "Confirm and continue"),
                CancelButtonText = Loc.Pick("取消启动", "Cancel launch"),
                DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending, IsDestructive = clearLog,
            });
            if (proceed != ConfirmResult.Primary || !await LaunchListStillCurrentAsync()) return false;
        }
        return CanLaunchGame && ReferenceEquals(original, _installation) &&
            digest == _lastObservedDraftDigest && reviewedArguments == BuildGameLaunchArguments();
    }

    [RelayCommand]
    private async Task LaunchGameAsync()
    {
        if (IsLaunchPending) return;
        if (!HasInstallation)
        {
            ShowLocalizedToast("请先在插件与诊断中定位游戏目录。", "Select the game folder in Diagnostics first.", "warning");
            return;
        }
        if (IsBusy || IsGameRunning)
        {
            ShowToast(IsBusy ? Loc.Pick("正在处理任务，请稍后再启动游戏。", "Wait for the current task to finish before starting the game.")
                : Loc.Pick("游戏已在运行。", "The game is already running."), "info");
            return;
        }
        var reviewedArguments = BuildGameLaunchArguments();
        var reviewedRoot = _installation?.InstallRoot;
        if (!await ReviewGameLaunchAsync(reviewedArguments, viaLoadout: false)) return;
        if (HasPendingChanges)
        {
            var count = PendingChangeCount;
            var enabled = PendingEnableCount;
            var disabled = PendingDisableCount;
            var digest = _lastObservedDraftDigest;
            var installation = _installation;
            var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("启动前确认", "Before launch"),
                Message = Loc.Pick(
                    $"当前有 {count} 项 MOD 更改待应用（启用 {enabled} 项，停用 {disabled} 项）。\n\n选择「应用并启动」会先写入配置。选择「直接启动」将沿用磁盘配置，保留草稿。",
                    $"{count} pending changes · Enable {enabled} · Disable {disabled}\n\nApply the changes before launching, or launch with the saved configuration and keep the draft."),
                PrimaryButtonText = Loc.Pick("应用并启动", "Apply and launch"),
                SecondaryButtonText = Loc.Pick("直接启动", "Launch without applying"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                Tone = Tone.Pending,
                IsDestructive = false,
                DefaultFocus = ConfirmDefaultFocus.Primary,
            });

            if (choice == ConfirmResult.Cancel) return;
            if (!CanLaunchGame || !ReferenceEquals(installation, _installation) || digest != _lastObservedDraftDigest ||
                reviewedArguments != BuildGameLaunchArguments())
            {
                ShowLocalizedToast("游戏状态或草稿已变化，请核对后重新启动。", "The game or draft changed. Review it before launching again.", "warning");
                return;
            }
            if (choice == ConfirmResult.Primary)
            {
                if (!await TryApplyDraftAsync(forLaunch: true)) return;
            }
        }

        await RequestGameLaunchAsync(reviewedArguments, reviewedRoot);
    }

    internal string BuildGameLaunchUri()
    {
        var args = BuildGameLaunchArguments();
        return string.IsNullOrWhiteSpace(args)
            ? "steam://rungameid/550"
            : $"steam://rungameid/550//{args}";
    }

    internal string BuildGameLaunchArguments()
    {
        var parts = new List<string>();
        if (LaunchSkipIntro) parts.Add("-novid");
        if (LaunchEnableConsole) parts.Add("-console");
        if (LaunchHighPriority) parts.Add("-high");
        if (LaunchLowViolence) parts.Add("-lv");
        if (LaunchInDebugMode) parts.Add("-condebug");

        if (!string.IsNullOrWhiteSpace(CustomLaunchArguments))
        {
            var sanitized = CustomLaunchArguments.Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                parts.Add(sanitized);
            }
        }

        return string.Join(" ", parts);
    }

    // ==================== LIVE GAME MONITOR & PCL2 CRASH REPORT ====================
    public void StartGameMonitor()
    {
        if (_monitorCts is not null) return;
        _monitorCts = new CancellationTokenSource();
        _ = RunGameMonitorLoopAsync(_monitorCts.Token);
    }

    public void StopGameMonitor()
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;
    }

    // The presence of any game still blocks writes. Linking per-library logs
    // to its exit code additionally requires one known executable at this root.
    internal static bool IsSelectedGameSession(string? installRoot, int pid, GameProcessProbeResult probe)
    {
        if (string.IsNullOrWhiteSpace(installRoot) || probe.AliveProcesses is not
            [{ Liveness: GameProcessLiveness.Alive, MatchesInstallRoot: true, ExecutablePath: { } exe } game])
            return false;
        return game.Pid == pid && GameProcessDetector.IsSameExecutable(exe,
            System.IO.Path.Combine(installRoot, GameProbe.GameExecutable));
    }

    private static string OtherGameStatus => Loc.Pick("游戏运行中，未匹配当前目录", "Game running, folder not verified");

    private static DateTimeOffset? ProcessStartUtc(Process process)
    {
        try { return process.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private async Task RunGameMonitorLoopAsync(CancellationToken ct)
    {
        Process? trackedProc = null;
        L4D2Mods.Core.Environment.GameInstallation? trackedGame = null;
        AddonListDocument? launchList = null;
        (long Size, DateTime Modified)? lastListStamp = null;
        CrashAnalyzer.ConsoleCheckpoint? consoleCheckpoint = null;
        DateTimeOffset sessionStart = DateTimeOffset.UtcNow;
        double peakWsMb = 0;
        double peakVirtMb = 0;
        string lastZombieKey = string.Empty;
        long nextSessionCheck = 0;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                var now = System.Environment.TickCount64;
                if (_accountStore is not null && !_accountStale && now >= nextSessionCheck)
                {
                    nextSessionCheck = now + 5000;
                    var context = _lastDetection;
                    if (!await Task.Run(SessionStillMatches, ct) && ReferenceEquals(context, _lastDetection))
                        MarkAccountStale();
                }
                if (trackedProc is null)
                {
                    var gameDataRoot = _installation?.GameDataRoot;
                    var installRoot = _installation?.InstallRoot;
                    var (foundProc, procStartUtc, capturedCheckpoint, zombiePids, matches) = await Task.Run(() =>
                    {
                        var live = GameProcessDetector.TryAcquireLiveProcess(GameProbe.GameProcessName, installRoot, out var zombies);
                        if (live is not null)
                        {
                            var startUtc = ProcessStartUtc(live);
                            var selected = startUtc is not null && IsSelectedGameSession(installRoot, live.Id,
                                GameProcessDetector.Probe(GameProbe.GameProcessName, installRoot));
                            return (live, startUtc, (CrashAnalyzer.ConsoleCheckpoint?)null, zombies, selected);
                        }

                        var cp = !string.IsNullOrWhiteSpace(gameDataRoot)
                            ? CrashAnalyzer.CaptureConsole(gameDataRoot)
                            : null;
                        return ((Process?)null, (DateTimeOffset?)null, cp, zombies, false);
                    }, ct);

                    if (ct.IsCancellationRequested || !string.Equals(_installation?.InstallRoot, installRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        foundProc?.Dispose();
                        continue;
                    }

                    var zombieKey = zombiePids.Count > 0
                        ? string.Join(",", zombiePids.OrderBy(p => p))
                        : string.Empty;
                    if (!string.Equals(zombieKey, lastZombieKey, StringComparison.Ordinal))
                    {
                        lastZombieKey = zombieKey;
                        var sortedZombies = zombiePids.OrderBy(p => p).ToArray();
                        _lastZombiePids = sortedZombies;
                        IgnoredZombiePidCount = sortedZombies.Length;
                        RefreshZombieProcessStatusText();
                        if (sortedZombies.Length > 0)
                        {
                            var pidList = string.Join(", ", sortedZombies);
                            DiagnosticLogs.Add($"[process] 检测到 {sortedZombies.Length} 个已退出但内核句柄未回收的残留 left4dead2.exe (PID: {pidList})，已自动忽略，不阻塞排错与写入。");
                        }
                    }

                    if (foundProc is not null)
                    {
                        if (procStartUtc is null)
                        {
                            // An inaccessible PID still blocks writes, but cannot identify a session.
                            foundProc.Dispose();
                            ObserveRunningCopy(false);
                            GameRunStatusText = OtherGameStatus;
                            continue;
                        }
                        trackedProc = foundProc;
                        trackedGame = matches ? _installation : null;
                        launchList = matches ? _baselineDocument : null;
                        lastListStamp = null;
                        if (!matches) consoleCheckpoint = null;
                        else if (_preLaunchConsole is { } before && IsLaunchPending)
                            consoleCheckpoint = before;
                        _preLaunchConsole = null;
                        sessionStart = procStartUtc.Value;
                        peakWsMb = 0;
                        peakVirtMb = 0;
                        ObserveRunningCopy(matches);
                        GameRunStatusText = matches ? Loc.Get("Status.GameRunningMonitoring") : OtherGameStatus;
                    }
                    else
                    {
                        if (IsGameRunning)
                        {
                            if (!await Task.Run(SteamLocator.IsGameConfirmedStopped, ct)) continue;
                            IsGameRunning = false;
                            GameRunStatusText = Loc.Get("Status.GameNotRunning");
                        }

                        consoleCheckpoint = capturedCheckpoint;
                    }
                }
                else
                {
                    var procRef = trackedProc;
                    var canSampleList = !IsBusy && ReferenceEquals(launchList, _baselineDocument)
                        && ReferenceEquals(trackedGame, _installation);
                    WorkshopListReview? liveReview = null;
                    (long Size, DateTime Modified)? sampledStamp = null;
                    var sample = await Task.Run(() =>
                    {
                        if (GameProcessDetector.IsTrackedProcessAlive(procRef, out var code) &&
                            ProcessStartUtc(procRef) == sessionStart)
                        {
                            double wsMb = 0;
                            double virtMb = 0;
                            try
                            {
                                wsMb = procRef.WorkingSet64 / 1024.0 / 1024.0;
                                virtMb = procRef.VirtualMemorySize64 / 1024.0 / 1024.0;
                            }
                            catch { }

                            if (canSampleList && launchList is not null)
                            {
                                try
                                {
                                    var info = new System.IO.FileInfo(launchList.Path);
                                    if (info.Exists && lastListStamp != (info.Length, info.LastWriteTimeUtc))
                                    {
                                        liveReview = WorkshopListContinuity.SampleRunning(launchList);
                                        sampledStamp = (info.Length, info.LastWriteTimeUtc);
                                    }
                                }
                                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
                            }
                            return (Exited: false, ExitCode: (int?)null, WsMb: wsMb, VirtMb: virtMb);
                        }

                        return (Exited: true, ExitCode: code, WsMb: 0.0, VirtMb: 0.0);
                    }, ct);

                    if (!sample.Exited)
                    {
                        if (sample.WsMb > peakWsMb) peakWsMb = sample.WsMb;
                        if (sample.VirtMb > peakVirtMb) peakVirtMb = sample.VirtMb;

                        IsGameRunning = true;
                        if (liveReview is not null && ReferenceEquals(launchList, _baselineDocument)
                            && ReferenceEquals(trackedGame, _installation) && !IsBusy)
                        {
                            SetWorkshopListReview(liveReview, needsRefresh: true);
                            // Busy rounds can drop a sample. Retry the same file on the next tick.
                            lastListStamp = sampledStamp;
                        }
                        GameRunStatusText = trackedGame is null ||
                            !OperationTargetGuard.PathsEqual(trackedGame.InstallRoot, _installation?.InstallRoot)
                            ? OtherGameStatus : sample.VirtMb >= 2600
                            ? Loc.Format("Status.GameRunningHighMem", sample.WsMb / 1024.0)
                            : Loc.Format("Status.GameRunningMem", sample.WsMb / 1024.0);
                    }
                    else
                    {
                        var exitCode = sample.ExitCode;
                        var duration = DateTimeOffset.UtcNow - sessionStart;
                        trackedProc.Dispose();
                        trackedProc = null;

                        // Keep the write gate closed until all copies have exited.
                        if (!await Task.Run(SteamLocator.IsGameConfirmedStopped, ct)) continue;
                        IsGameRunning = false;
                        GameRunStatusText = Loc.Get("Status.GameNotRunning");

                        if (!_accountStale && trackedGame is not null && _installation is not null &&
                            string.Equals(_installation.InstallRoot, trackedGame.InstallRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            // 给 Windows 事件日志与 .mdmp 留 1.2 秒落盘时间
                            await Task.Delay(1200, ct);
                            var inst = trackedGame;
                            if (!string.Equals(_installation?.InstallRoot, inst.InstallRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            await ReviewWorkshopListAfterExitAsync(ct);
                            if (!string.Equals(_installation?.InstallRoot, inst.InstallRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
                            var report = await Task.Run(() =>
                                _crashAnalyzer.Analyze(inst, exitCode, peakWsMb, peakVirtMb, sessionStart, duration, titles, consoleCheckpoint), ct);

                            if (ct.IsCancellationRequested ||
                                !string.Equals(_installation?.InstallRoot, inst.InstallRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            LatestCrashReport = report;
                            if (!report.IsAbnormalExit && duration.TotalSeconds < 15)
                                ShowLocalizedToast("游戏进程很快退出。请核对 Steam 登录和启动选项。",
                                    "Game process exited quickly. Check Steam sign-in and launch options.", "warning");
                            if (report.IsAbnormalExit)
                            {
                                IsCrashDialogOpen = true;
                                CrashPopupRequested?.Invoke();
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch
            {
                // 单轮监控异常不影响后台轮询
            }
            if (!ct.IsCancellationRequested) ObserveGameLaunch(System.Environment.TickCount64);
        }

        trackedProc?.Dispose();
    }
}
