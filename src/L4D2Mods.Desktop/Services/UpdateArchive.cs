using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using L4D2Mods.Infrastructure.Updates;
using Microsoft.Win32.SafeHandles;

namespace L4D2Mods.Desktop.Services;

// Only the specific package returned by the current transfer is eligible for cleanup.
// Do not traverse the cache or remove a new file at the same path, even with identical bytes.
internal sealed class UpdateArchive
{
    private readonly string _path;
    private readonly string _root;
    private readonly string _folder;
    private readonly record struct Stamp(uint Volume, uint High, uint Low, long Length, string Digest);
    private readonly Stamp _stamp;

    private UpdateArchive(string root, string folder, string path, Stamp stamp) =>
        (_root, _folder, _path, _stamp) = (root, folder, path, stamp);

    internal string FilePath => _path;

    internal static UpdateArchive? Capture(DirectoryInfo root, DownloadedPackage package, ReleaseInfo release,
        UpdateTarget? target = null)
    {
        try
        {
            var file = new FileInfo(package.Path);
            var folder = file.Directory;
            if (folder?.Parent?.FullName != root.FullName ||
                !root.Name.StartsWith("Safehouse-Update-", StringComparison.Ordinal) ||
                !folder.Name.StartsWith("download-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(folder.Name[9..], "N", out _) ||
                file.Name != (target ?? UpdateTarget.Current).FileName(release.Version) ||
                release.Size <= 0) return null;
            using var handle = OpenPackage(folder.FullName, file.FullName, delete: false);
            if (handle.IsInvalid) return null;
            using var stream = new FileStream(handle, FileAccess.Read);
            var stamp = ReadStamp(stream, release.Size);
            if (stamp is not { } captured ||
                (package.Identity is { } id && id != $"{captured.Volume:X8}-{captured.High:X8}-{captured.Low:X8}") ||
                (package.Sha256 is { } sha && sha != captured.Digest) ||
                (release.Digest is { } digest && !string.Equals("sha256:" + captured.Digest, digest, StringComparison.OrdinalIgnoreCase)))
                return null;
            return new(root.FullName, folder.FullName, file.FullName, captured);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal bool IsIntact() => CheckPackage(delete: false);

    internal void Clean()
    {
        if (!CheckPackage(delete: true)) return;
        try
        {
            Directory.Delete(_folder, recursive: false);
            Directory.Delete(_root, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static SafeFileHandle OpenPackage(string folder, string path, bool delete)
    {
        UpdateSwap.CheckDirectory(folder);
        // FileInfo.FullName already normalized this local path. Win32 otherwise
        // fails to reopen long temp paths that .NET successfully downloaded to.
        if (path.Length >= 260 && Path.GetPathRoot(path)?.Length == 3) path = @"\\?\" + path;
        // FILE_FLAG_OPEN_REPARSE_POINT keeps the final component from redirecting the open.
        return CreateFileW(path, delete ? 0x80010000u : 0x80000000u, FileShare.Read, 0, FileMode.Open, 0x00200000, 0);
    }

    private bool CheckPackage(bool delete)
    {
        try
        {
            using var handle = OpenPackage(_folder, _path, delete);
            if (handle.IsInvalid) return false;
            using var stream = new FileStream(handle, FileAccess.Read);
            if (ReadStamp(stream, _stamp.Length, _stamp) != _stamp) return false;
            if (!delete) return true;
            // Never authorize a path-based delete with an earlier IsIntact result.
            int remove = 1;
            return SetFileInformationByHandle(handle, 4, ref remove, sizeof(int));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static Stamp? ReadStamp(FileStream stream, long length, Stamp? expected = null)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || info.Links != 1 ||
            ((long)info.SizeHigh << 32 | info.SizeLow) != length) return null;
        if (expected is { } prior && (info.Volume != prior.Volume || info.High != prior.High || info.Low != prior.Low))
            return null;
        return new(info.Volume, info.High, info.Low, length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int data, int length);
}
