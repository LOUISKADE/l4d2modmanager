using System.Diagnostics;
using System.IO;
using System.Security;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.Services;

internal enum LauncherSyncOutcome
{
    NotEmbedded,
    MissingLocal,
    UnrecognizedLocal,
    UpToDate,
    InstallDirReadOnly,
    DeferredGameRunning,
    DeferredLauncherRunning,
    Updated,
    RolledBack,
    NeedsManualRepair,
}

internal sealed record LauncherSyncResult(
    LauncherSyncOutcome Outcome,
    string? PreviousVersion = null,
    string? CurrentVersion = null,
    int? CheckExitCode = null,
    string? Detail = null);

/// <summary>
/// Scheme S1: The native launcher exits once the desktop window renders its first frame.
/// Because it is not self-locked during normal operation, a newer embedded launcher inside
/// the signed Desktop executable can be replaced in-process with immediate --check verification
/// and instant rollback — without copying a 150 MiB updater helper or restarting the app.
/// </summary>
internal static class LauncherSyncService
{
    internal const string EmbeddedResourceName = "Safehouse.EmbeddedLauncher";
    private const string CandidateFile = "launcher-candidate.exe";
    private const string BackupFile = "previous-launcher.exe";
    private const int MaxLauncherBytes = 8 * 1024 * 1024;

    internal static LauncherSyncResult SyncFromEmbeddedResource(string baseDirectory)
    {
        using var stream = typeof(LauncherSyncService).Assembly.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null || stream.Length <= 0 || stream.Length > MaxLauncherBytes)
            return new LauncherSyncResult(LauncherSyncOutcome.NotEmbedded);
        using var buffer = new MemoryStream((int)stream.Length);
        stream.CopyTo(buffer);
        return Sync(baseDirectory, buffer.ToArray());
    }

    internal static LauncherSyncResult Sync(
        string baseDirectory,
        ReadOnlySpan<byte> embeddedBytes,
        Func<bool>? isGameRunning = null,
        Func<string, bool>? isLauncherRunning = null,
        Func<string, string, int>? runCheck = null,
        Func<string, string?, string>? verifyLauncher = null)
    {
        if (embeddedBytes.IsEmpty || embeddedBytes.Length > MaxLauncherBytes)
            return new LauncherSyncResult(LauncherSyncOutcome.NotEmbedded);

        string root;
        try
        {
            root = Path.GetFullPath(baseDirectory);
            if (root.StartsWith(@"\\", StringComparison.Ordinal) ||
                string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase))
                return new LauncherSyncResult(LauncherSyncOutcome.InstallDirReadOnly, Detail: "A local application folder is required.");
            UpdateSwap.CheckDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return new LauncherSyncResult(LauncherSyncOutcome.InstallDirReadOnly, Detail: ex.Message);
        }

        var launcherPath = Path.Combine(root, SignedUpdate.LauncherFile);
        var local = AppUpdateInstaller.InspectLauncher(root);
        if (local.State == AppUpdateInstaller.LauncherPresence.Missing)
            return new LauncherSyncResult(LauncherSyncOutcome.MissingLocal);
        if (local.State != AppUpdateInstaller.LauncherPresence.Present || local.Version is not { } localVersion)
            return new LauncherSyncResult(LauncherSyncOutcome.UnrecognizedLocal);

        var verifier = verifyLauncher ?? SignedUpdate.VerifyLauncherImage;

        // Inspect the embedded image in %TEMP% first so an already up-to-date or read-only
        // installation folder is never touched with a write probe or staging directory.
        string embeddedVersion;
        var inspectDir = Directory.CreateTempSubdirectory("Safehouse-LauncherInspect-");
        try
        {
            var probePath = Path.Combine(inspectDir.FullName, SignedUpdate.LauncherFile);
            using (var output = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(embeddedBytes);
                output.Flush(flushToDisk: true);
            }
            embeddedVersion = verifier(probePath, null);
        }
        catch (Exception ex)
        {
            return new LauncherSyncResult(LauncherSyncOutcome.NotEmbedded, localVersion, localVersion, Detail: ex.Message);
        }
        finally
        {
            TryDeleteTempDirectory(inspectDir.FullName);
        }

        if (!ReleaseClient.IsNewerStable(embeddedVersion, localVersion))
            return new LauncherSyncResult(LauncherSyncOutcome.UpToDate, localVersion, localVersion);

        if ((isGameRunning ?? AppUpdateInstaller.IsGameMayBeRunning)())
            return new LauncherSyncResult(LauncherSyncOutcome.DeferredGameRunning, localVersion, localVersion);

        var checkRunning = isLauncherRunning ?? (p => AppUpdateInstaller.IsOtherInstanceRunning(p, 0));
        if (checkRunning(launcherPath))
            return new LauncherSyncResult(LauncherSyncOutcome.DeferredLauncherRunning, localVersion, localVersion);

        if (!AppUpdateInstaller.CanWriteInstallDirectory(root))
            return new LauncherSyncResult(LauncherSyncOutcome.InstallDirReadOnly, localVersion, embeddedVersion);

        var syncDir = Path.Combine(root, ".safehouse-launcher-sync-" + Guid.NewGuid().ToString("N"));
        var candidate = Path.Combine(syncDir, CandidateFile);
        var backup = Path.Combine(syncDir, BackupFile);
        string? candidateHash = null;
        string? originalHash = null;
        var replaced = false;
        var cleaned = false;

        try
        {
            Directory.CreateDirectory(syncDir);
            UpdateSwap.CheckDirectory(syncDir);

            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(embeddedBytes);
                output.Flush(flushToDisk: true);
            }

            verifier(candidate, embeddedVersion);
            candidateHash = UpdateSwap.Digest(candidate);

            // Re-verify destination identity and process state immediately before swap.
            if (AppUpdateInstaller.InspectLauncher(root) is not { State: AppUpdateInstaller.LauncherPresence.Present, Version: var currentNow } ||
                currentNow != localVersion)
                return new LauncherSyncResult(LauncherSyncOutcome.UnrecognizedLocal, localVersion, null, Detail: "Launcher changed before swap.");

            if (checkRunning(launcherPath))
                return new LauncherSyncResult(LauncherSyncOutcome.DeferredLauncherRunning, localVersion, localVersion);

            originalHash = UpdateSwap.Digest(launcherPath);
            if (Path.Exists(backup))
                throw new IOException("Backup path already exists.");

            File.Replace(candidate, launcherPath, backup);
            replaced = true;

            if (UpdateSwap.Digest(launcherPath) != candidateHash || UpdateSwap.Digest(backup) != originalHash)
                throw new IOException("Post-replace hash mismatch.");

            int exitCode = (runCheck ?? DefaultRunCheck)(launcherPath, root);
            if (exitCode == 0 && UpdateSwap.Digest(launcherPath) == candidateHash)
            {
                DiscardOwnedFile(syncDir, backup, originalHash);
                TryDeleteEmptyDirectory(syncDir);
                cleaned = true;
                return new LauncherSyncResult(LauncherSyncOutcome.Updated, localVersion, embeddedVersion, 0);
            }

            // Verification failed — roll back immediately inside the running Desktop process.
            UpdateSwap.CheckDirectory(syncDir);
            if (UpdateSwap.Digest(backup) != originalHash)
                throw new IOException("Backup launcher changed before rollback.");
            if (UpdateSwap.Digest(launcherPath) != candidateHash)
                throw new IOException("Installed launcher changed before rollback.");

            File.Replace(backup, launcherPath, null);
            if (UpdateSwap.Digest(launcherPath) != originalHash)
                throw new IOException("Rollback verification hash mismatch.");

            TryDeleteEmptyDirectory(syncDir);
            cleaned = true;
            return new LauncherSyncResult(LauncherSyncOutcome.RolledBack, localVersion, localVersion, exitCode,
                "Launcher self-check failed; previous launcher restored.");
        }
        catch (Exception ex) when (replaced)
        {
            // Keep syncDir + backup intact whenever rollback cannot be confirmed.
            return new LauncherSyncResult(LauncherSyncOutcome.NeedsManualRepair, localVersion, null, Detail: $"{ex.Message} ({syncDir})");
        }
        catch (Exception ex)
        {
            return new LauncherSyncResult(LauncherSyncOutcome.InstallDirReadOnly, localVersion, localVersion, Detail: ex.Message);
        }
        finally
        {
            if (!cleaned)
            {
                if (candidateHash is not null) DiscardOwnedFile(syncDir, candidate, candidateHash);
                if (!replaced) TryDeleteEmptyDirectory(syncDir);
            }
        }
    }

    internal static int DefaultRunCheck(string launcherPath, string workingDirectory)
    {
        var start = new ProcessStartInfo(launcherPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workingDirectory,
        };
        start.ArgumentList.Add("--check");
        // Never leak an active launcher readiness token into the self-check child process.
        start.Environment.Remove("SAFEHOUSE_READY_TOKEN");

        try
        {
            using var process = Process.Start(start);
            if (process is null) return -1;
            if (!process.WaitForExit(60_000))
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    process.WaitForExit(3_000);
                }
                catch { }
                return -1;
            }
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static void DiscardOwnedFile(string syncDir, string path, string expectedHash)
    {
        try
        {
            UpdateSwap.CheckDirectory(syncDir);
            if (File.Exists(path) && UpdateSwap.Digest(path) == expectedHash)
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            var file = Path.Combine(dir, SignedUpdate.LauncherFile);
            if (File.Exists(file)) File.Delete(file);
            TryDeleteEmptyDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
    }
}
