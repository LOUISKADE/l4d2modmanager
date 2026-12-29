using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace L4D2Mods.Infrastructure.Updates;

/// <summary>Proof is the original five ASCII lines followed by the 64-byte signature.</summary>
public sealed record VerifiedUpdate(string Sha256, ReadOnlyMemory<byte> Proof);

/// <summary>One signed file per package. Never expand arbitrary paths from a release.</summary>
public static class SignedUpdate
{
    public const string ApplicationFile = "L4D2Mods.Desktop.exe";
    public const string LauncherFile = "SafehouseLauncher.exe";
    public const string LauncherProtocol = "Safehouse.Launcher.Protocol/1";
    public const string SignatureFile = "update.sig";
    public const long MaximumSize = 512L * 1024 * 1024;
    private const int SignatureSize = 64;
    private static readonly Lazy<string> Key = new(() =>
    {
        using var stream = typeof(SignedUpdate).Assembly.GetManifestResourceStream("Safehouse.ReleaseKey")
            ?? throw new InvalidOperationException("Release verification key unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // The original V1 API always selects the installed desktop host.
    public static string Verify(string zipPath, string version, string currentVersion,
        CancellationToken token, string? stagingDirectory = null) =>
        ReadPackage(zipPath, version, currentVersion, token, Key.Value, stagingDirectory);

    /// <summary>Checks the signed container. Staging additionally checks the native launcher PE.
    /// The caller provides a fresh, private staging directory and rechecks ownership before any swap.</summary>
    public static VerifiedUpdate VerifyPackage(UpdateTarget target, string zipPath, string version,
        string currentVersion, CancellationToken token, string? stagingDirectory = null) =>
        ReadVerifiedPackage(target, zipPath, version, currentVersion, token, Key.Value, stagingDirectory);

    internal static byte[] SignedData(string version, long length, string sha256, UpdateTarget? target = null)
    {
        target ??= UpdateTarget.Current;
        return Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{target.Repository}\n{target.Id}\nv{version}\n{length}\n{sha256}\n"));
    }

    internal static string ReadPackage(string zipPath, string version, string currentVersion,
        CancellationToken token, string publicKey, string? stagingDirectory = null, UpdateTarget? target = null) =>
        ReadVerifiedPackage(target ?? UpdateTarget.Current, zipPath, version, currentVersion,
            token, publicKey, stagingDirectory).Sha256;

    internal static VerifiedUpdate ReadVerifiedPackage(UpdateTarget target, string zipPath,
        string version, string currentVersion, CancellationToken token, string publicKey, string? stagingDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        if (!ReleaseClient.IsNewerStable(version, currentVersion))
            throw new InvalidDataException("A newer stable version is required.");
        using var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > target.SizeLimit) throw new InvalidDataException("Invalid package size.");
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count != 2 || zip.GetEntry(target.Payload) is not { } payload ||
            zip.GetEntry(SignatureFile) is not { Length: SignatureSize } signature ||
            payload.Length <= 0 || payload.Length > target.SizeLimit ||
            !IsRegularEntry(payload) || !IsRegularEntry(signature))
            throw new InvalidDataException("Unexpected update contents.");

        var proof = new byte[SignatureSize];
        using (var input = signature.Open())
        {
            input.ReadExactly(proof);
            if (input.ReadByte() != -1) throw new InvalidDataException("Invalid signature length.");
        }

        string? staged = stagingDirectory is null ? null : Path.Combine(stagingDirectory, target.StagedFile);
        bool created = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var input = payload.Open();
            using var output = staged is null ? null : new FileStream(staged, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, FileOptions.SequentialScan);
            created = output is not null;
            var buffer = new byte[128 * 1024];
            long count = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer);
                if (read == 0) break;
                count += read;
                if (count > payload.Length) throw new InvalidDataException("Payload too large.");
                hash.AppendData(buffer, 0, read);
                output?.Write(buffer, 0, read);
            }
            if (count != payload.Length) throw new InvalidDataException("Truncated payload.");
            string digest = Convert.ToHexString(hash.GetHashAndReset());
            var data = SignedData(version, count, digest, target);
            VerifySignature(data, proof, publicKey);
            token.ThrowIfCancellationRequested();
            output?.Flush(flushToDisk: true);
            if (target == UpdateTarget.Launcher && output is not null)
            {
                // Windows version APIs cannot read the image while its writer is open.
                // Pin the small staged file again and check the actual bytes before inspecting it.
                output.Dispose();
                created = false;
                using var image = OpenImage(staged!, target);
                if (Convert.ToHexString(SHA256.HashData(image)) != digest)
                    throw new IOException("Staged launcher changed.");
                created = true;
                CheckLauncher(image, version);
            }
            byte[] receipt = [.. data, .. proof];
            return new VerifiedUpdate(digest, receipt);
        }
        catch
        {
            if (created) File.Delete(staged!);
            throw;
        }
    }

    private static bool IsRegularEntry(ZipArchiveEntry entry)
    {
        // ZIP can carry Windows attributes and a Unix file type. Zero means unspecified.
        const int redirected = (int)(FileAttributes.Directory | FileAttributes.ReparsePoint);
        return (entry.ExternalAttributes & redirected) == 0 && (entry.ExternalAttributes >>> 28) is 0 or 8;
    }

    // Authenticity only. This never grants permission to install an older version.
    public static string VerifyFile(UpdateTarget target, string path, string version, ReadOnlySpan<byte> proof) =>
        VerifyFile(target, path, version, proof, Key.Value);

    internal static string VerifyFile(UpdateTarget target, string path, string version,
        ReadOnlySpan<byte> proof, string publicKey)
    {
        if (ReleaseClient.Stable(version) is null || proof.Length <= SignatureSize || proof.Length > 512)
            throw new InvalidDataException("Invalid update proof or version.");
        using var file = OpenImage(path, target);
        var digest = Convert.ToHexString(SHA256.HashData(file));
        var data = SignedData(version, file.Length, digest, target);
        if (!proof[..^SignatureSize].SequenceEqual(data)) throw new InvalidDataException("File does not match its proof.");
        VerifySignature(data, proof[^SignatureSize..], publicKey);
        if (target == UpdateTarget.Launcher) CheckLauncher(file, version);
        return digest;
    }

    private static FileStream OpenImage(string path, UpdateTarget target)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Redirected program file.");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 0 && file.Length <= target.SizeLimit) return file;
        file.Dispose();
        throw new InvalidDataException("Invalid file size.");
    }

    private static void VerifySignature(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, string publicKey)
    {
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicKey);
        if (!verifier.VerifyData(data, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid release signature.");
    }

    // Resource checks identify a supported build, not a publisher.
    public static FileVersionInfo ReadVersionInfo(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length >= 248 && !full.StartsWith(@"\\", StringComparison.Ordinal) &&
            Path.GetPathRoot(full)?.Length == 3)
            full = @"\\?\" + full;
        return FileVersionInfo.GetVersionInfo(full);
    }

    public static bool IsLauncherIdentity(FileVersionInfo info)
    {
        if (info.ProductVersion is not { } text || text.Contains('+') ||
            ReleaseClient.Installed(text, out _) is not { } version) return false;

        return info.ProductName == "L4D2ModManager" && info.FileDescription == "Safehouse Launcher" &&
            info.OriginalFilename == LauncherFile && info.Comments == LauncherProtocol &&
            info.FileVersion == version + ".0" && info.FilePrivatePart == 0 &&
            info.FileMajorPart == version.Major && info.FileMinorPart == version.Minor && info.FileBuildPart == version.Build;
    }

    public static string VerifyLauncherImage(string path, string? expectedVersion = null)
    {
        using var file = OpenImage(path, UpdateTarget.Launcher);
        return CheckLauncher(file, expectedVersion);
    }

    private static string CheckLauncher(FileStream file, string? version)
    {
        file.Position = 0;
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var info = ReadVersionInfo(file.Name);
        if (headers.CoffHeader.Machine != Machine.Amd64 || headers.IsDll || headers.CorHeader is not null ||
            headers.PEHeader is not { Magic: PEMagic.PE32Plus, Subsystem: Subsystem.WindowsGui, AddressOfEntryPoint: not 0 } ||
            !IsLauncherIdentity(info) || info.InternalName != "SafehouseLauncher" ||
            (version is not null && info.ProductVersion != version) ||
            info.ProductMajorPart != info.FileMajorPart || info.ProductMinorPart != info.FileMinorPart ||
            info.ProductBuildPart != info.FileBuildPart || info.ProductPrivatePart != 0)
            throw new InvalidDataException("Unsupported launcher identity or protocol.");
        return info.ProductVersion!;
    }
}
