using System.Diagnostics;
using System.Security.Cryptography;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Infrastructure.Updates;

// The local identity and streaming hash belong to this transfer, not to the remote feed.
public sealed record DownloadedPackage(string Path, string? Identity = null, string? Sha256 = null);

public sealed partial class ReleaseClient
{
    public async Task<string> DownloadAsync(ReleaseInfo release, string directory,
        IProgress<DownloadProgress>? progress, CancellationToken token) =>
        (await DownloadPackageAsync(release, directory, progress, token).ConfigureAwait(false)).Path;

    public async Task<DownloadedPackage> DownloadPackageAsync(ReleaseInfo release, string directory,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(release);
        ValidatePackage(release);
        if (!Path.IsPathFullyQualified(directory) || Path.GetFullPath(directory).StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("更新缓存必须位于本地绝对路径。");
        var root = Path.GetFullPath(directory);
        await _state.Downloads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await RetryAsync(ct => DownloadOnceAsync(release, root, progress, ct),
                TimeSpan.FromMinutes(10), token).ConfigureAwait(false);
        }
        finally { _state.Downloads.Release(); }
    }

    private async Task<DownloadedPackage> DownloadOnceAsync(ReleaseInfo release, string root,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        CheckDirectory(root);
        RequireSpace(root, release.Size);
        using var response = await SendAsync(release.PackageUrl!, check: false, token).ConfigureAwait(false);
        RequireOk(response);
        if (response.Content.Headers.ContentLength is { } length && length != release.Size)
            throw new InvalidDataException("下载响应与更新包标明的长度不符。");

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(_idleTimeout);
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        var folder = Path.Combine(root, "download-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(folder, _target.FileName(release.Version));
        var part = output + ".part";
        token.ThrowIfCancellationRequested();
        CheckDirectory(root);
        Directory.CreateDirectory(folder);
        string? identity = null;
        var complete = false;
        try
        {
            CheckDirectory(folder);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var watch = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            var buffer = new byte[81920];
            long received = 0;
            byte[] sha256;
            long nextCheck = 8 * 1024 * 1024;
            var magic = new byte[4];
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                identity = LocalStagingService.IdentityOf(part) ?? throw new IOException("无法确认更新文件的归属。");
                progress?.Report(new DownloadProgress(0, release.Size, 0));
                while (true)
                {
                    idle.CancelAfter(_idleTimeout);
                    var count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (count == 0) break;
                    if (count > release.Size - received) throw new InvalidDataException("下载超过更新包标明的长度。");
                    if (received < magic.Length)
                        buffer.AsSpan(0, Math.Min(count, magic.Length - (int)received)).CopyTo(magic.AsSpan((int)received));
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    received += count;
                    if (received >= nextCheck)
                    {
                        RequireSpace(folder, release.Size - received);
                        nextCheck = received + 8 * 1024 * 1024;
                    }
                    if (watch.Elapsed - lastReport >= TimeSpan.FromMilliseconds(125))
                    {
                        lastReport = watch.Elapsed;
                        progress?.Report(new DownloadProgress(received, release.Size, received / lastReport.TotalSeconds));
                    }
                }
                if (received != release.Size || !magic.AsSpan().SequenceEqual("PK\u0003\u0004"u8))
                    throw new InvalidDataException("更新包内容不完整或格式不正确。");
                sha256 = hash.GetHashAndReset();
                if (release.Digest is { } digest &&
                    !CryptographicOperations.FixedTimeEquals(sha256, Convert.FromHexString(digest[7..])))
                    throw new InvalidDataException("更新包与 GitHub 提供的 SHA-256 摘要不符。");
                await file.FlushAsync(token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
                progress?.Report(new DownloadProgress(received, release.Size, received / Math.Max(.001, watch.Elapsed.TotalSeconds)));
            }
            token.ThrowIfCancellationRequested();
            CheckDirectory(folder);
            if (LocalStagingService.IdentityOf(part) != identity) throw new InvalidDataException("更新临时文件已改变。");
            File.Move(part, output, overwrite: false);
            complete = true;
            return new(output, identity, Convert.ToHexString(sha256));
        }
        finally
        {
            if (!complete)
            {
                // Never recursively clear the cache or a directory populated by another process.
                try
                {
                    CheckDirectory(folder);
                    if (identity is not null && LocalStagingService.IdentityOf(part) == identity) File.Delete(part);
                    Directory.Delete(folder, recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void RequireSpace(string directory, long remaining)
    {
        var space = _space.QueryAvailableSpace(directory);
        if (!space.Available) throw new IOException("无法确认更新缓存的剩余空间。");
        if (space.AvailableFreeBytes < remaining + DiskSpaceEstimator.DefaultSafetyMarginBytes)
            throw new IOException("磁盘空间不足，无法下载更新包。");
    }

    private static void CheckDirectory(string directory)
    {
        for (var entry = new DirectoryInfo(directory); entry is not null; entry = entry.Parent)
        {
            if (entry.LinkTarget is not null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("更新缓存路径不能包含链接或重定向。");
        }
    }
}
