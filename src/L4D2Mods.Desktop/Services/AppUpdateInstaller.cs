using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.Services;

/// <summary>A temporary, byte-identical copy of the published executable acts as the updater.</summary>
public static class AppUpdateInstaller
{
    internal const string ApplyCommand = "--safehouse-apply-update";
    internal const string BootCommand = "--safehouse-verify-start";
    internal const string RollbackCommand = "--safehouse-recovered";
    private static string EventName(Guid id, string purpose) => $"Local\\Safehouse.Update.{id:N}.{purpose}";
    internal enum DistributionKind { Installed, Portable, Standalone }

    internal static DistributionKind DetectDistribution(string directory) =>
        File.Exists(Path.Combine(directory, "unins000.exe")) ? DistributionKind.Installed :
        Directory.Exists(Path.Combine(directory, AppDataPaths.PortableFolderName)) ? DistributionKind.Portable :
        DistributionKind.Standalone;

    public static bool IsPortable => DetectDistribution(AppContext.BaseDirectory) == DistributionKind.Portable;
    internal static string Distribution => DetectDistribution(AppContext.BaseDirectory) switch
    {
        DistributionKind.Installed => Loc.Pick("安装版", "Installed"),
        DistributionKind.Portable => Loc.Pick("便携版", "Portable"),
        _ => Loc.Pick("独立程序", "Standalone"),
    };

    internal enum LauncherPresence { Present, Missing, Unrecognized }

    // Local version resources are for display only. They do not establish publisher trust or update eligibility.
    internal static (LauncherPresence State, string? Version) InspectLauncher(string baseDirectory)
    {
        try
        {
            var path = Path.Combine(baseDirectory, SignedUpdate.LauncherFile);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return (LauncherPresence.Unrecognized, null);
            var info = SignedUpdate.ReadVersionInfo(path);
            return SignedUpdate.IsLauncherIdentity(info)
                ? (LauncherPresence.Present, info.ProductVersion)
                : (LauncherPresence.Unrecognized, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (LauncherPresence.Missing, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return (LauncherPresence.Unrecognized, null);
        }
    }

    internal static string DescribeLauncherStatus((LauncherPresence State, string? Version) launcher) => launcher switch
    {
        (LauncherPresence.Present, { } version) => Loc.Pick(
            $"本机启动器 v{version}。在线更新仅更新主程序。安装或修复启动器请使用官方完整安装包或便携包。",
            $"Local launcher v{version}. Online updates replace only the manager. To install or repair the launcher, use the full official installer or portable package."),
        (LauncherPresence.Missing, _) => Loc.Pick(
            $"未找到启动器（{SignedUpdate.LauncherFile}）。在线更新不会补装启动器。如需使用，请安装官方完整安装包或解压官方便携包。",
            $"Launcher file {SignedUpdate.LauncherFile} not found. Online updates do not install the launcher. Use the full official installer or portable package if needed."),
        _ => Loc.Pick(
            $"无法识别同目录的 {SignedUpdate.LauncherFile} 版本，已保留原文件。在线更新不会覆盖该文件；请先核对来源或使用官方完整安装包修复。",
            $"Could not identify {SignedUpdate.LauncherFile}; the existing file is preserved. Online updates will not overwrite it; verify its source or repair with the full official installer."),
    };

    internal static bool CanWriteInstallDirectory(string? directory = null)
    {
        try
        {
            var dir = Path.GetFullPath(directory ?? AppContext.BaseDirectory);
            if (dir.StartsWith(@"\\", StringComparison.Ordinal) ||
                string.Equals(Path.GetPathRoot(dir), dir, StringComparison.OrdinalIgnoreCase))
                return false;
            UpdateSwap.CheckDirectory(dir);
            var host = Path.Combine(dir, SignedUpdate.ApplicationFile);
            if (File.Exists(host) &&
                (File.GetAttributes(host) & (FileAttributes.ReadOnly | FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            var probe = Path.Combine(dir, $".safehouse-write-probe-{Guid.NewGuid():N}.tmp");
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            file.WriteByte(0x31);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    internal static async Task VerifyAsync(UpdateTarget target, string zipPath, string version, string? current,
        CancellationToken token)
    {
        try
        {
            if (current is null) throw new InvalidDataException();
            await Task.Run(() => SignedUpdate.VerifyPackage(target, zipPath, version, current, token), token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidDataException(Loc.Pick("更新包签名、版本或内容校验未通过。请重新下载或查看官方发布页。",
                "Update verification failed. Download again or visit the official release page."), ex);
        }
    }

    private static bool GameMayBeRunning() => !GameProcessDetector.Probe("left4dead2").IsConfirmedStopped;

    private static bool OtherInstance(string target, int except) =>
        OtherInstance(target, () => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target)),
            p => p.Id == except, p => p.HasExited, ImagePath);

    private static string? ImagePath(Process process)
    {
        using var module = process.MainModule;
        return module?.FileName;
    }

    private static bool ProcessCheckFailed(Exception ex) =>
        ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException
            or System.Security.SecurityException or IOException or ArgumentException or NotSupportedException;

    internal static bool OtherInstance<T>(string target, Func<T[]> enumerate,
        Func<T, bool> isSelf, Func<T, bool> exited, Func<T, string?> imagePath) where T : IDisposable
    {
        T[] instances = [];
        try
        {
            instances = enumerate();
            foreach (var process in instances)
            {
                if (isSelf(process) || exited(process)) continue;
                try
                {
                    var image = imagePath(process);
                    if (string.IsNullOrWhiteSpace(image) || !Path.IsPathFullyQualified(image) ||
                        string.Equals(Path.GetFullPath(image), target, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (InvalidOperationException) when (exited(process)) { /* Exited during lookup. */ }
            }
            return false;
        }
        catch (Exception ex) when (ProcessCheckFailed(ex))
        {
            // An inaccessible peer may be running the exact binary that would be replaced.
            return true;
        }
        finally { foreach (var instance in instances) instance.Dispose(); }
    }

    // Called only after explicit consent. No shutdown until the helper re-verifies the
    // download, stages it on the installation volume, and acknowledges the handoff.
    public static void Start(string zipPath, string version)
    {
        var id = Guid.NewGuid();
        var path = System.Environment.ProcessPath ?? "";
        if (!string.Equals(Path.GetFileName(path), SignedUpdate.ApplicationFile, StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length < 10 * 1024 * 1024
            || !ReleaseClient.IsNewerStable(version, AppVersionInfo.FullVersion))
            throw new InvalidOperationException(Loc.Pick("请使用已发布的单文件程序，或从官方发布页手动更新。",
                "Use a published single-file build or update manually from the official release page."));
        if (OtherInstance(path, System.Environment.ProcessId))
            throw new InvalidOperationException(Loc.Pick("其他管理器正在运行或无法核实。请先关闭其他管理器，再重试更新。",
                "Another instance is running or could not be verified. Close other instances and retry."));
        UpdateSwap? swap = null;
        string? oldHash = null;
        Process? helper = null;
        try
        {
            if (GameMayBeRunning()) throw new IOException("Game running.");
            swap = new UpdateSwap(Path.GetDirectoryName(path)!, id);
            var free = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
            using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
            var payloadBytes = archive.GetEntry(SignedUpdate.ApplicationFile)?.Length ?? 0;
            if (payloadBytes is <= 0 or > SignedUpdate.MaximumSize ||
                free < checked(new FileInfo(path).Length + payloadBytes + 16 * 1024 * 1024))
                throw new IOException("Insufficient installation space.");
            if (Path.Exists(swap.DirectoryPath)) throw new IOException("Occupied update folder.");
            Directory.CreateDirectory(swap.DirectoryPath);
            UpdateSwap.CheckDirectory(swap.DirectoryPath);
            oldHash = UpdateSwap.Digest(path);
            File.Copy(path, swap.Helper, false);
            if (UpdateSwap.Digest(swap.Helper) != oldHash) throw new IOException("Updater copy mismatch.");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "ready"));
            using var allow = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "allow"));
            using var self = Process.GetCurrentProcess();
            helper = Launch(swap.Helper, ApplyCommand, id.ToString("N"), version,
                self.Id.ToString(CultureInfo.InvariantCulture),
                self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), Path.GetFullPath(zipPath));
            var deadline = Stopwatch.StartNew();
            while (!ready.WaitOne(100))
                if (helper.HasExited || deadline.Elapsed > TimeSpan.FromSeconds(90))
                    throw new IOException("Updater unavailable.");
            if (helper.HasExited || GameMayBeRunning()) throw new IOException("Handoff interrupted.");
            allow.Set();
        }
        catch (Exception ex)
        {
            if (swap is not null && oldHash is not null)
            {
                // The executable is locked while the unacknowledged helper is still exiting.
                // Wait only for our own process and only clean up its verified image.
                if (helper is null) swap.DiscardOwned(swap.Helper, oldHash);
                else
                {
                    ScheduleHelperCleanup(swap, helper, oldHash);
                    helper = null;
                }
            }
            throw new IOException(Loc.Pick("无法交接更新。请关闭游戏，检查安装目录权限和剩余空间，或使用官方发布页手动更新。",
                "Could not start the update. Close the game and check folder permissions and free space, or update manually."), ex);
        }
        finally { helper?.Dispose(); }
    }

    internal static ProcessStartInfo ConfigureLaunch(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        // Resolve a relative data override before the helper changes working directory.
        if (start.Environment.TryGetValue("L4D2MODS_DATA_DIR", out var data) && !string.IsNullOrWhiteSpace(data))
            start.Environment["L4D2MODS_DATA_DIR"] = AppDataPaths.RootDirectory;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static Process Launch(string path, params string[] arguments) =>
        Process.Start(ConfigureLaunch(path, arguments)) ?? throw new IOException("Program did not start.");

    internal static int RunHelper(string[] args)
    {
        if (args.Length != 6 || !Guid.TryParseExact(args[1], "N", out var id) ||
            !int.TryParse(args[3], CultureInfo.InvariantCulture, out var pid) ||
            !long.TryParse(args[4], CultureInfo.InvariantCulture, out var started)) return 2;
        UpdateSwap? swap = null;
        string? original = null, next = null;
        bool CanStart() => swap is not null && !GameMayBeRunning() && !OtherInstance(swap.Target, 0);
        try
        {
            using var ready = EventWaitHandle.OpenExisting(EventName(id, "ready"));
            using var allow = EventWaitHandle.OpenExisting(EventName(id, "allow"));
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToUniversalTime().Ticks != started) return 3;
            var parentPath = ImagePath(parent) ?? throw new IOException();
            swap = new UpdateSwap(Path.GetDirectoryName(parentPath)!, id);
            if (!string.Equals(swap.Helper, System.Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(swap.Target, parentPath, StringComparison.OrdinalIgnoreCase)) return 4;
            UpdateSwap.CheckDirectory(swap.DirectoryPath);
            original = UpdateSwap.Digest(swap.Helper);
            if (original != UpdateSwap.Digest(swap.Target) || GameMayBeRunning()) return 5;
            next = SignedUpdate.Verify(args[5], args[2], AppVersionInfo.FullVersion, CancellationToken.None, swap.DirectoryPath);
            var staged = SignedUpdate.ReadVersionInfo(swap.Candidate);
            var expectedHost = UpdateTarget.Current.IsCompatibility
                ? "L4D2Mods.Desktop (Compatibility)" : "L4D2Mods.Desktop";
            if (staged.ProductName != "L4D2ModManager" || staged.FileDescription != expectedHost ||
                staged.ProductVersion?.Split('+')[0] != args[2] || UpdateSwap.Digest(swap.Candidate) != next)
                return 6;
            ready.Set();
            if (!allow.WaitOne(TimeSpan.FromSeconds(15)) || !parent.WaitForExit(90_000)) return 7;
            return swap.Apply(original, next, CanStart, () => StartAndConfirm(swap, id, original)) ? 0 : 8;
        }
        catch (Exception) { return 9; }
        finally
        {
            if (swap is not null && next is not null) swap.DiscardOwned(swap.Candidate, next);
            if (swap is not null && original is not null)
            {
                try
                {
                    var recovery = swap.GetRecovery(original, CanStart);
                    // A failed swap can leave the old executable unchanged. The
                    // original app then performs the same handoff cleanup as rollback.
                    if (recovery == UpdateRecovery.Restart ||
                        (recovery == UpdateRecovery.NotApplied && swap.CanResumeOriginal(original, CanStart)))
                    {
                        using var restored = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "restored"));
                        using var old = Launch(swap.Target, RollbackCommand, id.ToString("N"), original,
                            System.Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                        var deadline = Stopwatch.StartNew();
                        while (!restored.WaitOne(200))
                        {
                            if (!old.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(60)) continue;
                            System.Windows.MessageBox.Show(
                                $"已还原程序文件，未确认重启。请检查后手动启动。\nPrevious files restored. Verify and relaunch manually.\n{swap.Target}",
                                "L4D2 MOD Manager", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                            break;
                        }
                    }
                    else if (recovery != UpdateRecovery.None) ShowRecoveryPath(swap, recovery);
                }
                catch (Exception) { ShowRecoveryPath(swap); }
            }
        }
    }

    private static void ShowRecoveryPath(UpdateSwap swap, UpdateRecovery recovery = UpdateRecovery.Inspect)
    {
        var message = recovery switch
        {
            UpdateRecovery.NotApplied =>
                "未开始替换程序。请关闭游戏和其他管理器，检查程序目录后重试。\nNo replacement was attempted. Close the game and other instances, check the app folder, and retry.",
            UpdateRecovery.Restored =>
                "已还原程序文件，未自动重启。请确认游戏和其他管理器已关闭后手动启动。\nPrevious files restored. Close the game and other instances before starting manually.",
            _ => "更新未完成。请保留更新目录，退出管理器后核对程序和备份（如有 previous.exe）。\nUpdate incomplete. Keep the update folder. Close the app and verify the program and previous.exe if present."
        };
        var path = recovery == UpdateRecovery.Inspect ? swap.DirectoryPath : swap.Target;
        System.Windows.MessageBox.Show($"{message}\n{path}", "L4D2 MOD Manager",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }

    private static bool StartAndConfirm(UpdateSwap swap, Guid id, string original)
    {
        using var health = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "health"));
        using var child = Launch(swap.Target, BootCommand, id.ToString("N"), original,
            System.Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        return WaitForConfirmation(child.WaitForExit, () => health.WaitOne(0), () => child.CloseMainWindow(), TimeSpan.FromMinutes(5));
    }

    internal static bool WaitForConfirmation(Func<int, bool> waitForExit, Func<bool> healthy, Action requestClose, TimeSpan timeout)
    {
        var wait = Stopwatch.StartNew();
        try
        {
            while (!waitForExit(200))
            {
                if (healthy()) return true;
                if (wait.Elapsed < timeout) continue;
                // Never force an unresponsive process to exit during an active write.
                try { requestClose(); } catch (InvalidOperationException) { /* Check for exit below. */ }
                var closeDeadline = Stopwatch.StartNew();
                while (!waitForExit(200))
                {
                    if (healthy()) return true;
                    if (closeDeadline.Elapsed >= TimeSpan.FromSeconds(15))
                        throw new UpdateStillRunningException();
                }
                break;
            }
            return false;
        }
        catch (Exception ex) when (ex is not UpdateStillRunningException && ProcessCheckFailed(ex))
        {
            // Launch succeeded. An inaccessible child can still own the installed file.
            throw new UpdateStillRunningException();
        }
    }

    internal static void ObserveStart(string[] args, App app, Action<Action>? registerTick = null)
    {
        if (args.Length != 4 || args[0] is not (BootCommand or RollbackCommand) ||
            !Guid.TryParseExact(args[1], "N", out var id) || args[2].Length != 64 ||
            !int.TryParse(args[3], CultureInfo.InvariantCulture, out var helperId)) return;
        var recovery = args[0] == RollbackCommand;
        var signalName = EventName(id, recovery ? "restored" : "health");
        app.StartupState.BeginUpdateWait(signalName, helperId);
        if (app.StartupState.PendingUpdateSignal is null) return;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, app.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        void FinishWaiting()
        {
            timer.Stop();
            app.StartupState.PendingUpdateSignal = null;
        }
        // The helper owns the timeout and its close grace period. Never revoke permission
        // to close a still-loading window merely because a local timer ticked first.
        bool settled = false;
        void Tick()
        {
            if (app.StartupState.PendingUpdateSignal != signalName || !app.StartupState.IsPendingUpdateHelperAlive())
            {
                timer.Stop();
                return;
            }
            if (!settled) { settled = true; return; }
            if (!app.StartupState.FirstFrameObserved ||
                app.MainWindow is not MainWindow { IsLoaded: true, IsVisible: true } window ||
                System.Windows.PresentationSource.FromVisual(window) is null) return;
            if (!recovery && window.InitialLoadSucceeded is null) return;
            Process? helper = null;
            try
            {
                var swap = new UpdateSwap(AppContext.BaseDirectory, id);
                using var signal = EventWaitHandle.OpenExisting(signalName);
                helper = Process.GetProcessById(helperId);
                if (!string.Equals(ImagePath(helper), swap.Helper, StringComparison.OrdinalIgnoreCase))
                {
                    FinishWaiting();
                    return;
                }
                // Take the process handle before releasing the helper, including on rollback.
                _ = helper.Handle;
                if (!recovery && (window.InitialLoadSucceeded != true || app.StartupFaulted))
                {
                    FinishWaiting();
                    app.Shutdown(28);
                    return;
                }
                // Closing the new window immediately must not abandon a large temporary
                // updater half way through cleanup. The worker's wait is bounded.
                ScheduleHelperCleanup(swap, helper, args[2]);
                helper = null; // The worker owns the handle only after a successful start.
                signal.Set();
                FinishWaiting();
                if (recovery)
                    System.Windows.MessageBox.Show(window, Loc.Pick("本次更新未完成，已重新启动原版本。", "Update failed. The previous version has restarted."), "L4D2 MOD Manager");
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or ArgumentException or
                InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            {
                FinishWaiting();
                /* No valid handoff remains. Do not delete anything. */
            }
            finally { helper?.Dispose(); }
        }
        if (registerTick is not null) { registerTick(Tick); return; }
        timer.Tick += (_, _) => Tick();
        timer.Start();
    }

    private static void ScheduleHelperCleanup(UpdateSwap swap, Process helper, string expected)
    {
        var cleanup = new Thread(() => CleanHelper(swap, helper, expected))
        {
            Name = "Safehouse update cleanup", IsBackground = false,
        };
        cleanup.Start();
    }

    private static void CleanHelper(UpdateSwap swap, Process helper, string expected)
    {
        try
        {
            if (!helper.WaitForExit(30_000)) return;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                swap.DiscardOwned(swap.Helper, expected);
                if (!Directory.Exists(swap.DirectoryPath)) return;
                Thread.Sleep(250);
            }
        }
        catch (Exception) { /* Cleanup is optional. Never affect a healthy startup. */ }
        finally { helper.Dispose(); }
    }
}
