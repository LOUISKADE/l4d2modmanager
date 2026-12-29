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
    public static bool IsPortable => Directory.Exists(Path.Combine(AppContext.BaseDirectory, AppDataPaths.PortableFolderName));
    internal static string Distribution => IsPortable ? Loc.Pick("便携版", "Portable")
        : File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"))
            ? Loc.Pick("安装版", "Installed") : Loc.Pick("独立程序", "Standalone");

    public static async Task VerifyAsync(string zipPath, string version, CancellationToken token)
    {
        try
        {
            await Task.Run(() => SignedUpdate.Verify(zipPath, version, AppVersionInfo.FullVersion, token), token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidDataException(Loc.Pick("更新包签名、版本或内容校验未通过。请重新下载或查看官方发布页。",
                "Update verification failed. Download again or visit the official release page."), ex);
        }
    }

    private static bool GameRunning() => GameProcessDetector.IsProcessAlive("left4dead2");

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
        if (Path.GetFileName(path) != SignedUpdate.ApplicationFile || new FileInfo(path).Length < 10 * 1024 * 1024
            || !ReleaseClient.IsNewerStable(version, AppVersionInfo.FullVersion))
            throw new InvalidOperationException(Loc.Pick("请使用已发布的单文件程序，或从官方发布页手动更新。",
                "Use a published single-file build or update manually from the official release page."));
        if (OtherInstance(path, System.Environment.ProcessId))
            throw new InvalidOperationException(Loc.Pick("其他管理器正在运行或无法核实。请先关闭其他管理器，再重试更新。",
                "Another instance is running or could not be verified. Close other instances and retry."));
        UpdateSwap? swap = null;
        string? oldHash = null;
        try
        {
            if (GameRunning()) throw new IOException("Game running.");
            swap = new UpdateSwap(Path.GetDirectoryName(path)!, id);
            var free = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
            if (free < new FileInfo(path).Length + SignedUpdate.MaximumSize + 16 * 1024 * 1024)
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
            using var helper = Launch(swap.Helper, ApplyCommand, id.ToString("N"), version,
                self.Id.ToString(CultureInfo.InvariantCulture),
                self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), Path.GetFullPath(zipPath));
            var deadline = Stopwatch.StartNew();
            while (!ready.WaitOne(100))
                if (helper.HasExited || deadline.Elapsed > TimeSpan.FromSeconds(90))
                    throw new IOException("Updater unavailable.");
            if (helper.HasExited || GameRunning()) throw new IOException("Handoff interrupted.");
            allow.Set();
        }
        catch (Exception ex)
        {
            if (oldHash is not null) swap?.DiscardOwned(swap.Helper, oldHash);
            throw new IOException(Loc.Pick("无法交接更新。请关闭游戏，检查安装目录权限和剩余空间，或使用官方发布页手动更新。",
                "Could not start the update. Close the game and check folder permissions and free space, or update manually."), ex);
        }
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
        bool restart = false;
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
            if (original != UpdateSwap.Digest(swap.Target) || GameRunning()) return 5;
            next = SignedUpdate.Verify(args[5], args[2], AppVersionInfo.FullVersion, CancellationToken.None, swap.DirectoryPath);
            var staged = FileVersionInfo.GetVersionInfo(swap.Candidate);
            var expectedHost = UpdateTarget.Current.IsCompatibility
                ? "L4D2Mods.Desktop (Compatibility)" : "L4D2Mods.Desktop";
            if (staged.ProductName != "L4D2ModManager" || staged.FileDescription != expectedHost ||
                staged.ProductVersion?.Split('+')[0] != args[2] || UpdateSwap.Digest(swap.Candidate) != next)
                return 6;
            ready.Set();
            if (!allow.WaitOne(TimeSpan.FromSeconds(15)) || !parent.WaitForExit(90_000)) return 7;
            restart = true;
            var ok = swap.Apply(original, next, () => !GameRunning() && !OtherInstance(swap.Target, 0),
                () => StartAndConfirm(swap, id, original));
            if (ok) { restart = false; return 0; }
            return 8;
        }
        catch (Exception) { return 9; }
        finally
        {
            if (swap is not null && next is not null) swap.DiscardOwned(swap.Candidate, next);
            if (restart && swap is not null && original is not null)
            {
                try
                {
                    if (UpdateSwap.Digest(swap.Target) == original)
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
                    else ShowRecoveryPath(swap);
                }
                catch (Exception) { ShowRecoveryPath(swap); }
            }
        }
    }

    private static void ShowRecoveryPath(UpdateSwap swap) => System.Windows.MessageBox.Show(
        $"更新未完成。退出管理器，保留现场，核对 previous.exe 后再还原。\nUpdate incomplete. Close the app and verify previous.exe before restoring it.\n{swap.DirectoryPath}",
        "L4D2 MOD Manager", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);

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
                if (!waitForExit(15_000)) throw new UpdateStillRunningException();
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

    internal static void ObserveStart(string[] args, App app)
    {
        if (args.Length != 4 || args[0] is not (BootCommand or RollbackCommand) ||
            !Guid.TryParseExact(args[1], "N", out var id) || args[2].Length != 64 ||
            !int.TryParse(args[3], CultureInfo.InvariantCulture, out var helperId)) return;
        var recovery = args[0] == RollbackCommand;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, app.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        int tries = 0;
        timer.Tick += (_, _) =>
        {
            if (++tries > 295) { timer.Stop(); return; }
            if (app.MainWindow is not MainWindow { IsLoaded: true, IsVisible: true } window ||
                System.Windows.PresentationSource.FromVisual(window) is null || tries < 2) return;
            if (!recovery && window.InitialLoadSucceeded is null) return;
            timer.Stop();
            Process? helper = null;
            try
            {
                var swap = new UpdateSwap(AppContext.BaseDirectory, id);
                using var signal = EventWaitHandle.OpenExisting(EventName(id, recovery ? "restored" : "health"));
                helper = Process.GetProcessById(helperId);
                if (!string.Equals(ImagePath(helper), swap.Helper, StringComparison.OrdinalIgnoreCase)) return;
                // Take the process handle before releasing the helper, including on rollback.
                _ = helper.Handle;
                if (!recovery && (window.InitialLoadSucceeded != true || app.StartupFaulted))
                {
                    app.Shutdown(28);
                    return;
                }
                // Closing the new window immediately must not abandon a large temporary
                // updater half way through cleanup. The worker's wait is bounded.
                var workerHandle = helper;
                var cleanup = new Thread(() => CleanHelper(swap, workerHandle, args[2]))
                {
                    Name = "Safehouse update cleanup", IsBackground = false,
                };
                cleanup.Start();
                helper = null; // The worker owns the handle only after a successful start.
                signal.Set();
                if (recovery)
                    System.Windows.MessageBox.Show(window, Loc.Pick("本次更新未完成，已重新启动原版本。", "Update failed. The previous version has restarted."), "L4D2 MOD Manager");
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or ArgumentException or
                InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            { /* No valid handoff remains. Do not delete anything. */ }
            finally { helper?.Dispose(); }
        };
        timer.Start();
    }

    private static void CleanHelper(UpdateSwap swap, Process helper, string expected)
    {
        try
        {
            if (!helper.WaitForExit(30_000)) return;
            swap.DiscardOwned(swap.Helper, expected);
        }
        catch (Exception) { /* Cleanup is optional. Never affect a healthy startup. */ }
        finally { helper.Dispose(); }
    }
}
