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
    private readonly record struct Stamp(uint Volume, uint High, uint Low, string Digest);
    private readonly Stamp _stamp;

    private UpdateArchive(string root, string folder, string path, Stamp stamp) =>
        (_root, _folder, _path, _stamp) = (root, folder, path, stamp);

    internal static UpdateArchive? Capture(DirectoryInfo root, string path, ReleaseInfo release)
    {
        try
        {
            var file = new FileInfo(path);
            var folder = file.Directory;
            if (folder?.Parent?.FullName != root.FullName ||
                !root.Name.StartsWith("Safehouse-Update-", StringComparison.Ordinal) ||
                !folder.Name.StartsWith("download-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(folder.Name[9..], "N", out _) ||
                file.Name != $"L4D2ModManager-Update-v{release.Version}-win-x64.zip" ||
                !Plain(root.FullName) || !Plain(folder.FullName) || !Plain(file.FullName) ||
                file.Length != release.Size) return null;
            using var stream = File.OpenRead(file.FullName);
            var stamp = ReadStamp(stream);
            if (stamp is null || (release.Digest is { } digest &&
                !string.Equals("sha256:" + stamp.Value.Digest, digest, StringComparison.OrdinalIgnoreCase)))
                return null;
            return new(root.FullName, folder.FullName, file.FullName, stamp.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal void Clean()
    {
        try
        {
            if (!Plain(_root) || !Plain(_folder) || !Plain(_path)) return;
            // Open the existing file with read + delete access, excluding writers. Mark
            // that exact handle for deletion only after identity and content match.
            using (var handle = CreateFileW(_path, 0x80010000, FileShare.Read, 0, FileMode.Open, 0x00200000, 0))
            {
                if (handle.IsInvalid) return;
                using var stream = new FileStream(handle, FileAccess.Read);
                if (ReadStamp(stream) != _stamp) return;
                int delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, sizeof(int))) return;
            }
            Directory.Delete(_folder, recursive: false);
            Directory.Delete(_root, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool Plain(string path) => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static Stamp? ReadStamp(FileStream stream)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || info.Links != 1) return null;
        return new(info.Volume, info.High, info.Low, Convert.ToHexString(SHA256.HashData(stream)));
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
