using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace L4D2Mods.Infrastructure.Environment;

/// <summary>进程存活状态判定结果（区分真实运行、已退出未回收的僵尸 PID、以及无权打开但有活跃线程的保守存活）。</summary>
public enum GameProcessLiveness
{
    Alive = 0,
    ZombieExited = 1,
    AccessDeniedFallbackAlive = 2,
}

/// <summary>单个探测到的目标进程快照（只读探测，绝不注入或修改目标进程）。</summary>
public sealed record DetectedGameProcess
{
    public required int Pid { get; init; }
    public required string ProcessName { get; init; }
    public string? ExecutablePath { get; init; }
    public required GameProcessLiveness Liveness { get; init; }
    public int ThreadCount { get; init; }
    public uint? ExitCode { get; init; }
    public bool MatchesInstallRoot { get; init; }

    public bool IsLive => Liveness is GameProcessLiveness.Alive or GameProcessLiveness.AccessDeniedFallbackAlive;
    public bool IsZombie => Liveness == GameProcessLiveness.ZombieExited;
}

/// <summary>一次游戏进程探测的完整结果，含活跃进程与已过滤的僵尸 PID 列表。</summary>
public sealed record GameProcessProbeResult
{
    public required IReadOnlyList<DetectedGameProcess> Processes { get; init; }

    public IReadOnlyList<DetectedGameProcess> AliveProcesses =>
        Processes.Where(p => p.IsLive).ToList();

    public IReadOnlyList<DetectedGameProcess> ZombieProcesses =>
        Processes.Where(p => p.IsZombie).ToList();

    public bool IsRunning => Processes.Any(p => p.IsLive);

    // Update handoffs require a successful snapshot. An error is not an empty process list.
    internal bool SnapshotComplete { get; init; }
    public bool IsConfirmedStopped => SnapshotComplete && !IsRunning;

    public int ZombieCount => Processes.Count(p => p.IsZombie);

    public bool HasZombies => ZombieCount > 0;
}

/// <summary>
/// 工业级 Windows 进程真实存活检测器（只读 Win32 API，零注入）：
/// 解决 <see cref="Process.GetProcessesByName(string)"/> 会把“已退出但因外部内核句柄未释放而残留的僵尸 PID”
/// 误判为游戏仍在运行的问题。
///
/// 判定规则（任一命中即判为僵尸 PID 并忽略）：
/// 1) <c>GetExitCodeProcess != STILL_ACTIVE (259)</c>；
/// 2) <c>WaitForSingleObject(hProcess, 0) == WAIT_OBJECT_0</c>（进程对象已发退出信号）；
/// 3) 系统进程快照中活跃线程数 <c>Threads.Count == 0</c>（Windows 僵尸 EPROCESS 恒为 0 线程）。
/// </summary>
[SupportedOSPlatform("windows")]
public static class GameProcessDetector
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint STILL_ACTIVE = 259;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const int ERROR_INVALID_PARAMETER = 87;

    /// <summary>判断指定镜像名是否存在至少一个“真实存活”的进程（自动过滤僵尸 PID）。</summary>
    public static bool IsProcessAlive(string processNameWithoutExtension, string? expectedInstallRoot = null)
    {
        if (string.IsNullOrWhiteSpace(processNameWithoutExtension))
        {
            return false;
        }

        return Probe(processNameWithoutExtension, expectedInstallRoot).IsRunning;
    }

    /// <summary>探测指定镜像名的全部进程实例，分别给出真实存活列表与被过滤的僵尸 PID 列表。</summary>
    public static GameProcessProbeResult Probe(string processNameWithoutExtension, string? expectedInstallRoot = null) =>
        Probe(processNameWithoutExtension, expectedInstallRoot, Process.GetProcessesByName);

    internal static GameProcessProbeResult Probe(string processNameWithoutExtension, string? expectedInstallRoot,
        Func<string, Process[]> enumerate)
    {
        if (string.IsNullOrWhiteSpace(processNameWithoutExtension))
        {
            return new GameProcessProbeResult { Processes = Array.Empty<DetectedGameProcess>() };
        }

        string? normalizedRoot = null;
        if (!string.IsNullOrWhiteSpace(expectedInstallRoot))
        {
            try
            {
                normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedInstallRoot))
                                 + Path.DirectorySeparatorChar;
            }
            catch
            {
                normalizedRoot = null;
            }
        }

        Process[] processes;
        try
        {
            processes = enumerate(processNameWithoutExtension);
        }
        catch
        {
            return new GameProcessProbeResult { Processes = Array.Empty<DetectedGameProcess>() };
        }

        var detected = new List<DetectedGameProcess>(processes.Length);
        try
        {
            foreach (var proc in processes)
            {
                var info = InspectSingleProcess(proc, processNameWithoutExtension, normalizedRoot);
                if (info is not null)
                {
                    detected.Add(info);
                }
            }
        }
        finally
        {
            foreach (var proc in processes)
            {
                proc.Dispose();
            }
        }

        // A process that vanished or could not be inspected warrants a later retry.
        return new GameProcessProbeResult { Processes = detected, SnapshotComplete = detected.Count == processes.Length };
    }

    /// <summary>
    /// 查找并返回一个真实存活的 <see cref="Process"/> 对象供后台监控追踪（调用方负责 Dispose），
    /// 同时返回本轮忽略的僵尸 PID 列表。
    /// </summary>
    public static Process? TryAcquireLiveProcess(
        string processNameWithoutExtension,
        string? expectedInstallRoot,
        out IReadOnlyList<int> zombiePids)
    {
        var zombies = new List<int>();
        zombiePids = zombies;

        if (string.IsNullOrWhiteSpace(processNameWithoutExtension))
        {
            return null;
        }

        string? normalizedRoot = null;
        if (!string.IsNullOrWhiteSpace(expectedInstallRoot))
        {
            try
            {
                normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedInstallRoot))
                                 + Path.DirectorySeparatorChar;
            }
            catch
            {
                normalizedRoot = null;
            }
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(processNameWithoutExtension);
        }
        catch
        {
            return null;
        }

        Process? chosen = null;
        var chosenMatchesRoot = false;

        try
        {
            foreach (var proc in processes)
            {
                var info = InspectSingleProcess(proc, processNameWithoutExtension, normalizedRoot);
                if (info is null)
                {
                    proc.Dispose();
                    continue;
                }

                if (info.IsZombie)
                {
                    zombies.Add(info.Pid);
                    proc.Dispose();
                    continue;
                }

                // 若指定了安装目录且能读取路径，优先匹配当前安装目录的进程
                if (chosen is null || (!chosenMatchesRoot && info.MatchesInstallRoot))
                {
                    chosen?.Dispose();
                    chosen = proc;
                    chosenMatchesRoot = info.MatchesInstallRoot;
                }
                else
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            chosen?.Dispose();
            throw;
        }

        return chosen;
    }

    /// <summary>判定一个已被持有的 <see cref="Process"/>（例如监控循环追踪的进程）是否依然真实存活。</summary>
    public static bool IsTrackedProcessAlive(Process process, out int? exitCode)
    {
        ArgumentNullException.ThrowIfNull(process);
        exitCode = null;

        try
        {
            process.Refresh();
        }
        catch
        {
            return false;
        }

        var pid = process.Id;
        var inspection = InspectPidByWin32(pid, TryGetThreadCount(process));
        if (inspection.State == PidWin32State.Gone)
        {
            TryReadManagedExitCode(process, out exitCode);
            return false;
        }

        if (inspection.State == PidWin32State.ZombieExited)
        {
            exitCode = inspection.ExitCode.HasValue ? unchecked((int)inspection.ExitCode.Value) : null;
            if (!exitCode.HasValue)
            {
                TryReadManagedExitCode(process, out exitCode);
            }

            return false;
        }

        try
        {
            if (process.HasExited)
            {
                TryReadManagedExitCode(process, out exitCode);
                return false;
            }
        }
        catch
        {
            // 无权访问时以 Win32 检查结果为准
        }

        return true;
    }

    /// <summary>按 PID 检查单个进程的 Win32 真实存活状态（同时便于单元测试直接验证真实已退出但句柄未关闭的子进程）。</summary>
    public static DetectedGameProcess? InspectPid(int pid, string processName = "", string? expectedInstallRoot = null)
    {
        string? normalizedRoot = null;
        if (!string.IsNullOrWhiteSpace(expectedInstallRoot))
        {
            try
            {
                normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedInstallRoot))
                                 + Path.DirectorySeparatorChar;
            }
            catch
            {
                normalizedRoot = null;
            }
        }

        Process? proc = null;
        try
        {
            proc = Process.GetProcessById(pid);
            return InspectSingleProcess(proc, string.IsNullOrEmpty(processName) ? proc.ProcessName : processName, normalizedRoot);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch
        {
            // Process.GetProcessById 在部分系统状态可能失败，回退纯 PID Win32 探查
            var raw = InspectPidByWin32(pid, threadCountHint: -1);
            if (raw.State == PidWin32State.Gone)
            {
                return null;
            }

            return new DetectedGameProcess
            {
                Pid = pid,
                ProcessName = processName,
                ExecutablePath = raw.ExecutablePath,
                Liveness = raw.State switch
                {
                    PidWin32State.ZombieExited => GameProcessLiveness.ZombieExited,
                    PidWin32State.AccessDeniedFallbackAlive => GameProcessLiveness.AccessDeniedFallbackAlive,
                    _ => GameProcessLiveness.Alive,
                },
                ThreadCount = Math.Max(0, raw.ThreadCount),
                ExitCode = raw.ExitCode,
                MatchesInstallRoot = MatchesRoot(raw.ExecutablePath, normalizedRoot),
            };
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static DetectedGameProcess? InspectSingleProcess(Process proc, string fallbackName, string? normalizedInstallRoot)
    {
        int pid;
        string name;
        try
        {
            pid = proc.Id;
            name = string.IsNullOrWhiteSpace(proc.ProcessName) ? fallbackName : proc.ProcessName;
        }
        catch
        {
            return null;
        }

        var threadCount = TryGetThreadCount(proc);
        var win32 = InspectPidByWin32(pid, threadCount);
        if (win32.State == PidWin32State.Gone)
        {
            return null;
        }

        // 兜底：若 Win32 尚未明确判定退出，且托管 Process.HasExited 明确为 true，也按僵尸处理
        var liveness = win32.State switch
        {
            PidWin32State.ZombieExited => GameProcessLiveness.ZombieExited,
            PidWin32State.AccessDeniedFallbackAlive => GameProcessLiveness.AccessDeniedFallbackAlive,
            _ => GameProcessLiveness.Alive,
        };

        if (liveness == GameProcessLiveness.Alive)
        {
            try
            {
                if (proc.HasExited)
                {
                    liveness = GameProcessLiveness.ZombieExited;
                }
            }
            catch
            {
                // 权限受限时沿用 Win32 检查结果
            }
        }

        return new DetectedGameProcess
        {
            Pid = pid,
            ProcessName = name,
            ExecutablePath = win32.ExecutablePath,
            Liveness = liveness,
            ThreadCount = Math.Max(0, threadCount),
            ExitCode = win32.ExitCode,
            MatchesInstallRoot = MatchesRoot(win32.ExecutablePath, normalizedInstallRoot),
        };
    }

    private enum PidWin32State
    {
        Alive = 0,
        ZombieExited = 1,
        AccessDeniedFallbackAlive = 2,
        Gone = 3,
    }

    private readonly record struct Win32PidInspection(
        PidWin32State State,
        uint? ExitCode,
        string? ExecutablePath,
        int ThreadCount);

    private static Win32PidInspection InspectPidByWin32(int pid, int threadCountHint)
    {
        var hasSync = true;
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, (uint)pid);
        if (handle == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_INVALID_PARAMETER)
            {
                return new Win32PidInspection(PidWin32State.Gone, null, null, threadCountHint);
            }

            // 部分受保护进程拒绝 SYNCHRONIZE，降级为仅 PROCESS_QUERY_LIMITED_INFORMATION
            hasSync = false;
            handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (handle == IntPtr.Zero)
            {
                err = Marshal.GetLastWin32Error();
                if (err == ERROR_INVALID_PARAMETER)
                {
                    return new Win32PidInspection(PidWin32State.Gone, null, null, threadCountHint);
                }

                // 无法打开句柄（例如高权限进程）：若系统进程快照明确报告 0 线程，则必然是僵尸壳子
                if (threadCountHint == 0)
                {
                    return new Win32PidInspection(PidWin32State.ZombieExited, null, null, 0);
                }

                return new Win32PidInspection(PidWin32State.AccessDeniedFallbackAlive, null, null, threadCountHint);
            }
        }

        try
        {
            var exePath = TryQueryImagePath(handle);

            uint? exitCode = null;
            if (GetExitCodeProcess(handle, out var rawExitCode))
            {
                exitCode = rawExitCode;
                if (rawExitCode != STILL_ACTIVE)
                {
                    return new Win32PidInspection(PidWin32State.ZombieExited, exitCode, exePath, threadCountHint);
                }
            }

            if (hasSync)
            {
                var wait = WaitForSingleObject(handle, 0);
                if (wait == WAIT_OBJECT_0)
                {
                    return new Win32PidInspection(PidWin32State.ZombieExited, exitCode, exePath, threadCountHint);
                }
            }

            // 即使 exitCode == 259（极罕见情况：进程以 259 退出或内核态即将清理），0 线程依然意味着进程已死亡
            if (threadCountHint == 0)
            {
                return new Win32PidInspection(PidWin32State.ZombieExited, exitCode, exePath, 0);
            }

            return new Win32PidInspection(PidWin32State.Alive, exitCode, exePath, threadCountHint);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static int TryGetThreadCount(Process proc)
    {
        try
        {
            return proc.Threads.Count;
        }
        catch
        {
            return -1;
        }
    }

    private static void TryReadManagedExitCode(Process proc, out int? exitCode)
    {
        try
        {
            exitCode = proc.ExitCode;
        }
        catch
        {
            exitCode = null;
        }
    }

    private static string? TryQueryImagePath(IntPtr handle)
    {
        try
        {
            var capacity = 512;
            var sb = new StringBuilder(capacity);
            var size = (uint)capacity;
            if (QueryFullProcessImageName(handle, 0, sb, ref size) && size > 0)
            {
                return sb.ToString(0, (int)size);
            }
        }
        catch
        {
            // 忽略路径查询异常
        }

        return null;
    }

    private static bool MatchesRoot(string? executablePath, string? normalizedInstallRoot)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(normalizedInstallRoot))
        {
            return false;
        }

        return executablePath.StartsWith(normalizedInstallRoot, StringComparison.OrdinalIgnoreCase);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
