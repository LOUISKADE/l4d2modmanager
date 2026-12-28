using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Desktop.Services;

internal sealed record RunningMenuSession(int Pid, long StartedUtc, IntPtr Window, string Executable);

internal interface IGameMenuRecovery
{
    RunningMenuSession? Inspect(GameInstallation installation);
    Task<bool> RequestAsync(GameInstallation installation, RunningMenuSession reviewed);
}

/// <summary>
/// Ask the running game to show its own UI via its single-instance launcher.
/// There is deliberately no arbitrary argument, config write, process termination or
/// fallback to a different installation. Console and launch preferences are not used.
/// </summary>
internal sealed class GameMenuRecovery : IGameMenuRecovery
{
    public RunningMenuSession? Inspect(GameInstallation installation)
    {
        try
        {
            if (!installation.IsUsable || !SteamLocator.IsProcessRunning("steam")) return null;
            var detected = GameProcessDetector.Probe(GameProbe.GameProcessName, installation.InstallRoot).AliveProcesses;
            if (detected.Count != 1 || detected[0] is not { ExecutablePath: { } executable, MatchesInstallRoot: true,
                Liveness: GameProcessLiveness.Alive }) return null;
            var steam = new SteamLocator();
            var steamRoot = steam.FindSteamRoot();
            if (steamRoot is null || !steam.FindLibraries(steamRoot).Any(library =>
                MatchesSteamInstallation(library, steam.ReadManifest(library), installation.InstallRoot, executable))) return null;

            using var process = Process.GetProcessById(detected[0].Pid);
            using var host = Process.GetCurrentProcess();
            var window = process.MainWindowHandle;
            if (process.SessionId != host.SessionId || process.HasExited || window == IntPtr.Zero ||
                FindWindowW("Valve001", null) != window || GetWindowThreadProcessId(window, out var owner) == 0 ||
                owner != process.Id || !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)
                || File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint)) return null;
            return new(process.Id, process.StartTime.ToUniversalTime().Ticks, window, executable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    internal static bool MatchesSteamInstallation(string library, AppManifest? manifest, string selectedRoot, string runningFile)
    {
        if (manifest is not { AppId: "550" } || string.IsNullOrWhiteSpace(manifest.InstallDir)
            || manifest.InstallDir.IndexOfAny(['/', '\\', ':']) >= 0 || manifest.InstallDir is "." or "..") return false;
        var expectedRoot = Path.GetFullPath(Path.Combine(library, "steamapps", "common", manifest.InstallDir));
        return string.Equals(expectedRoot, Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedRoot)), StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.Combine(expectedRoot, "left4dead2.exe"), runningFile, StringComparison.OrdinalIgnoreCase);
    }

    internal static ProcessStartInfo CreateRequest(RunningMenuSession session) => new()
    {
        FileName = session.Executable,
        WorkingDirectory = Path.GetDirectoryName(session.Executable)!,
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
        ArgumentList = { "-steam", "-hijack", "+gameui_activate" },
    };

    public async Task<bool> RequestAsync(GameInstallation installation, RunningMenuSession reviewed)
    {
        if (Inspect(installation) != reviewed) return false;
        using var pinned = new FileStream(reviewed.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Inspect(installation) != reviewed) return false;
        using var request = Process.Start(CreateRequest(reviewed));
        if (request is null) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await request.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        return request.ExitCode == 0 && Inspect(installation) == reviewed;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string className, string? windowName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
}
