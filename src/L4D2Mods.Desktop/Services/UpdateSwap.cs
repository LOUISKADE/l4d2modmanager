using System.IO;
using System.Security.Cryptography;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.Services;

internal sealed class UpdateStillRunningException() : IOException("The program may be in use.");

internal enum UpdateRecovery { None, NotApplied, Inspect, Restored, Restart }

// This is the entire write set of an update. Discovery is read-only and never authorizes a write.
internal sealed class UpdateSwap
{
    private const string Prefix = ".safehouse-update-";
    private UpdateRecovery _recovery;
    internal string DirectoryPath { get; }
    internal string Target { get; }
    internal string Candidate => Path.Combine(DirectoryPath, "candidate.exe");
    internal string Backup => Path.Combine(DirectoryPath, "previous.exe");
    internal string Helper => Path.Combine(DirectoryPath, "L4D2Mods.Updater.exe");

    internal UpdateSwap(string installation, Guid session)
    {
        var root = Path.GetFullPath(installation);
        if (root.StartsWith(@"\\", StringComparison.Ordinal) ||
            string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("A local application folder is required.");
        CheckDirectory(root);
        DirectoryPath = Path.Combine(root, Prefix + session.ToString("N"));
        Target = Path.Combine(root, SignedUpdate.ApplicationFile);
    }

    // File.Replace creates previous.exe as part of the swap, including on older clients.
    // It can outlive the helper on a crash or cleanup failure. Never run or restore it here.
    internal static string? FindUnconfirmed(string installation)
    {
        try
        {
            CheckDirectory(installation);
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var dir in Directory.EnumerateDirectories(installation, Prefix + "*", options))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out var id)) continue;
                var swap = new UpdateSwap(installation, id);
                if (swap.HasRecoveryCopy()) return swap.DirectoryPath;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The application can still run from a non-enumerable folder.
        }
        return null;
    }

    private bool HasRecoveryCopy()
    {
        if (!Directory.Exists(DirectoryPath)) return false;
        CheckDirectory(DirectoryPath);
        var file = new FileInfo(Backup);
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    internal static void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Update folder unavailable or redirected.");
    }

    internal static string Digest(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Redirected program file.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal void DiscardOwned(string path, string expected)
    {
        try
        {
            CheckDirectory(DirectoryPath);
            if (path != Backup && path != Candidate && path != Helper) return;
            if (File.Exists(path))
            {
                if (Digest(path) != expected) return;
                File.Delete(path);
            }
            Directory.Delete(DirectoryPath, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unrecognized or locked residual belongs to manual review.
        }
    }

    internal UpdateRecovery GetRecovery(string original, Func<bool> canStart)
    {
        if (_recovery == UpdateRecovery.None && HasRecoveryCopy()) return UpdateRecovery.Inspect;
        // Matching the old bytes alone does not prove that we restored them.
        if (_recovery != UpdateRecovery.Restored) return _recovery;
        bool allowed = canStart();
        CheckDirectory(DirectoryPath);
        if (Digest(Target) != original) return UpdateRecovery.Inspect;
        return allowed ? UpdateRecovery.Restart : UpdateRecovery.Restored;
    }

    internal bool Apply(string original, string approved, Func<bool> canStart, Func<bool> startAndConfirm)
    {
        _recovery = UpdateRecovery.NotApplied;
        bool healthy;
        try
        {
            RetrySharingViolation(() =>
            {
                CheckDirectory(DirectoryPath);
                if (!canStart() || Path.Exists(Backup) || new FileInfo(Backup).LinkTarget is not null ||
                    Digest(Candidate) != approved || Digest(Target) != original)
                    throw new IOException("The update preconditions changed.");

                // Replace can fail after creating the backup. Never retry or roll
                // back a pre-existing backup that failed the admission check.
                try
                {
                    File.Replace(Candidate, Target, Backup);
                    _recovery = UpdateRecovery.Inspect;
                }
                catch
                {
                    if (Path.Exists(Backup) || !Path.Exists(Target)) _recovery = UpdateRecovery.Inspect;
                    throw;
                }
            }, () => _recovery == UpdateRecovery.NotApplied);
            if (!canStart()) throw new UpdateStillRunningException();
            if (Digest(Target) != approved || Digest(Backup) != original)
                throw new IOException("Unexpected file after update.");
            healthy = startAndConfirm();
        }
        catch (UpdateStillRunningException)
        {
            // Another process may own the executable. Leave the recovery copy alone.
            throw;
        }
        catch (Exception launchError)
        {
            // A failed Replace can also leave a recovery file. Keep the original error
            // if the recovery itself fails, rather than throwing from a finally block.
            if (_recovery == UpdateRecovery.Inspect && File.Exists(Backup))
            {
                try { RestoreOriginal(original, approved); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("Update and rollback both failed.",
                        new AggregateException(launchError, restoreError));
                }
            }
            throw;
        }

        if (!healthy)
        {
            RestoreOriginal(original, approved);
            return false;
        }

        // Health belongs to the process we started. It cannot attest to a later replacement.
        CheckDirectory(DirectoryPath);
        if (Digest(Target) != approved) throw new IOException("The installed file changed during startup.");
        DiscardOwned(Backup, original);
        _recovery = UpdateRecovery.None;
        return true;
    }

    // Only a helper whose parent has already exited may request this second
    // check. A changed file or a partial swap always stays for inspection.
    internal bool CanResumeOriginal(string original, Func<bool> canStart)
    {
        if (_recovery != UpdateRecovery.NotApplied || !canStart()) return false;
        CheckDirectory(DirectoryPath);
        return !Path.Exists(Backup) && new FileInfo(Backup).LinkTarget is null && Digest(Target) == original;
    }

    private static void RetrySharingViolation(Action operation, Func<bool>? canRetry = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { operation(); return; }
            catch (Exception ex) when (attempt < 6 && (ex is IOException or UnauthorizedAccessException) &&
                (ex.HResult & 0xffff) is 5 or 32 or 33 && canRetry?.Invoke() != false)
            {
                Thread.Sleep(100);
            }
        }
    }

    private void RestoreOriginal(string original, string approved)
    {
        RetrySharingViolation(() =>
        {
            CheckDirectory(DirectoryPath);
            if (Digest(Backup) != original) throw new IOException("The recovery copy changed.");
            if (!Path.Exists(Target)) File.Move(Backup, Target);
            else
            {
                if (Digest(Target) != approved) throw new IOException("The installed file changed.");
                File.Replace(Backup, Target, null);
            }
        });
        if (Digest(Target) != original) throw new IOException("Could not verify rollback.");
        _recovery = UpdateRecovery.Restored;
    }
}
