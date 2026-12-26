using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Environment;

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
    partial void OnCustomLaunchArgumentsChanged(string value) => OnLaunchOptionsChanged();

    private bool _suppressLaunchPrefSave;

    private void OnLaunchOptionsChanged()
    {
        OnPropertyChanged(nameof(EffectiveLaunchArgsPreview));
        if (!_suppressLaunchPrefSave)
        {
            PersistLaunchPreferences();
        }
    }

    private void PersistLaunchPreferences()
    {
        try
        {
            var store = new UiPreferencesStore();
            var existing = store.Load();
            store.Save(existing with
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
            var prefs = new UiPreferencesStore().Load();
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
        }
    }

    // ==================== GAME LAUNCH (F12) ====================
    [RelayCommand]
    private async Task LaunchGameAsync()
    {
        if (IsBusy || IsGameRunning)
        {
            ShowToast(IsBusy ? "正在处理任务，请稍后再启动游戏。" : "游戏已在运行。", "info");
            return;
        }
        if (HasPendingChanges)
        {
            var choice = await _dialogService.ConfirmAsync(new ConfirmRequest
            {
                Title = "启动前确认",
                Message = $"当前有 {PendingChangeCount} 项未应用的 MOD 更改（启用 +{PendingEnableCount} / 停用 -{PendingDisableCount}）。\n\n" +
                          "• 点击「应用并启动」：先应用更改，再启动 Left 4 Dead 2\n" +
                          "• 点击「直接启动」：保持磁盘当前配置直接启动\n" +
                          "• 点击「取消」：返回继续编辑",
                PrimaryButtonText = "应用并启动",
                SecondaryButtonText = "直接启动",
                CancelButtonText = "取消",
                Tone = Tone.Pending,
                IsDestructive = false,
                DefaultFocus = ConfirmDefaultFocus.Primary,
            });

            if (choice == ConfirmResult.Cancel) return;
            if (choice == ConfirmResult.Primary)
            {
                await ApplyDraftAsync();
                if (HasPendingChanges) return;
            }
        }

        try
        {
            var uri = BuildGameLaunchUri();
            _shellService.OpenUri(uri);
            ShowToast(LaunchInDebugMode
                ? "已以「诊断日志模式」启动 L4D2（-condebug -conclearlog，零 VAC 风险），后台将实时监控运行与崩溃。"
                : "已调用 Steam 启动 Left 4 Dead 2（AppID 550）。", "success");
        }
        catch (Exception ex)
        {
            ShowToast($"无法启动 Steam：{ex.Message}", "error");
        }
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
        if (LaunchInDebugMode)
        {
            parts.Add("-condebug");
            parts.Add("-conclearlog");
        }

        if (!string.IsNullOrWhiteSpace(CustomLaunchArguments))
        {
            var sanitized = CustomLaunchArguments.Trim().Replace("\r", " ").Replace("\n", " ");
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

    private async Task RunGameMonitorLoopAsync(CancellationToken ct)
    {
        Process? trackedProc = null;
        CrashAnalyzer.ConsoleCheckpoint? consoleCheckpoint = null;
        DateTimeOffset sessionStart = DateTimeOffset.UtcNow;
        double peakWsMb = 0;
        double peakVirtMb = 0;
        string lastZombieKey = string.Empty;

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
                if (trackedProc is null)
                {
                    var gameDataRoot = _installation?.GameDataRoot;
                    var installRoot = _installation?.InstallRoot;
                    var (foundProc, procStartUtc, capturedCheckpoint, zombiePids) = await Task.Run(() =>
                    {
                        var live = GameProcessDetector.TryAcquireLiveProcess(GameProbe.GameProcessName, installRoot, out var zombies);
                        if (live is not null)
                        {
                            DateTimeOffset startUtc;
                            try { startUtc = live.StartTime.ToUniversalTime(); }
                            catch { startUtc = DateTimeOffset.UtcNow; }
                            return (live, startUtc, (CrashAnalyzer.ConsoleCheckpoint?)null, zombies);
                        }

                        var cp = !string.IsNullOrWhiteSpace(gameDataRoot)
                            ? CrashAnalyzer.CaptureConsole(gameDataRoot)
                            : null;
                        return ((Process?)null, DateTimeOffset.UtcNow, cp, zombies);
                    }, ct);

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
                        trackedProc = foundProc;
                        sessionStart = procStartUtc;
                        peakWsMb = 0;
                        peakVirtMb = 0;
                        IsGameRunning = true;
                        GameRunStatusText = Loc.Get("Status.GameRunningMonitoring");
                    }
                    else
                    {
                        if (IsGameRunning)
                        {
                            IsGameRunning = false;
                            GameRunStatusText = Loc.Get("Status.GameNotRunning");
                        }

                        if (capturedCheckpoint is not null)
                        {
                            consoleCheckpoint = capturedCheckpoint;
                        }
                    }
                }
                else
                {
                    var procRef = trackedProc;
                    var sample = await Task.Run(() =>
                    {
                        if (GameProcessDetector.IsTrackedProcessAlive(procRef, out var code))
                        {
                            double wsMb = 0;
                            double virtMb = 0;
                            try
                            {
                                wsMb = procRef.WorkingSet64 / 1024.0 / 1024.0;
                                virtMb = procRef.VirtualMemorySize64 / 1024.0 / 1024.0;
                            }
                            catch { }

                            return (Exited: false, ExitCode: (int?)null, WsMb: wsMb, VirtMb: virtMb);
                        }

                        return (Exited: true, ExitCode: code, WsMb: 0.0, VirtMb: 0.0);
                    }, ct);

                    if (!sample.Exited)
                    {
                        if (sample.WsMb > peakWsMb) peakWsMb = sample.WsMb;
                        if (sample.VirtMb > peakVirtMb) peakVirtMb = sample.VirtMb;

                        IsGameRunning = true;
                        GameRunStatusText = sample.VirtMb >= 2600
                            ? Loc.Format("Status.GameRunningHighMem", sample.WsMb / 1024.0)
                            : Loc.Format("Status.GameRunningMem", sample.WsMb / 1024.0);
                    }
                    else
                    {
                        var exitCode = sample.ExitCode;
                        var duration = DateTimeOffset.UtcNow - sessionStart;
                        trackedProc.Dispose();
                        trackedProc = null;

                        IsGameRunning = false;
                        GameRunStatusText = Loc.Get("Status.GameNotRunning");

                        if (_installation is not null)
                        {
                            // 给 Windows 事件日志与 .mdmp 留 1.2 秒落盘时间
                            await Task.Delay(1200, ct);
                            var inst = _installation;
                            var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
                            var report = await Task.Run(() =>
                                _crashAnalyzer.Analyze(inst, exitCode, peakWsMb, peakVirtMb, sessionStart, duration, titles, consoleCheckpoint), ct);

                            LatestCrashReport = report;
                            if (report.IsAbnormalExit)
                            {
                                IsCrashDialogOpen = true;
                                CrashPopupRequested?.Invoke();
                            }
                        }
                    }
                }
            }
            catch
            {
                // 单轮监控异常不影响后台轮询
            }
        }

        trackedProc?.Dispose();
    }
}
