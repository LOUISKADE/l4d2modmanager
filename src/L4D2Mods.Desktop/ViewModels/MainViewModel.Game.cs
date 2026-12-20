using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Diagnostics;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== GAME LAUNCH (F12) ====================
    [RelayCommand]
    private async Task LaunchGameAsync()
    {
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
            var uri = LaunchInDebugMode
                ? "steam://rungameid/550//-condebug -conclearlog +developer 1"
                : "steam://rungameid/550";
            _shellService.OpenUri(uri);
            ShowToast(LaunchInDebugMode
                ? "已以「诊断日志模式」启动 L4D2（-condebug，零 VAC 风险），后台将实时监控运行与崩溃。"
                : "已调用 Steam 启动 Left 4 Dead 2（AppID 550）。", "success");
        }
        catch (Exception ex)
        {
            ShowToast($"无法启动 Steam：{ex.Message}", "error");
        }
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
                    var procs = Process.GetProcessesByName("left4dead2");
                    if (procs.Length > 0)
                    {
                        trackedProc = procs[0];
                        for (var i = 1; i < procs.Length; i++) procs[i].Dispose();
                        sessionStart = trackedProc.StartTime.ToUniversalTime();
                        peakWsMb = 0;
                        peakVirtMb = 0;
                        IsGameRunning = true;
                        GameRunStatusText = "L4D2 运行中 · 监控中";
                    }
                    else if (_installation is not null)
                    {
                        consoleCheckpoint = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
                    }
                }
                else
                {
                    trackedProc.Refresh();
                    if (!trackedProc.HasExited)
                    {
                        var wsMb = trackedProc.WorkingSet64 / 1024.0 / 1024.0;
                        var virtMb = trackedProc.VirtualMemorySize64 / 1024.0 / 1024.0;
                        if (wsMb > peakWsMb) peakWsMb = wsMb;
                        if (virtMb > peakVirtMb) peakVirtMb = virtMb;

                        IsGameRunning = true;
                        GameRunStatusText = virtMb >= 2600
                            ? $"L4D2 运行中 · 内存偏高 {wsMb / 1024.0:F2} GB（接近 32 位上限）"
                            : $"L4D2 运行中 · 内存 {wsMb / 1024.0:F2} GB";
                    }
                    else
                    {
                        int? exitCode = null;
                        try { exitCode = trackedProc.ExitCode; } catch { }
                        var duration = DateTimeOffset.UtcNow - sessionStart;
                        trackedProc.Dispose();
                        trackedProc = null;

                        IsGameRunning = false;
                        GameRunStatusText = "游戏未运行";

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
