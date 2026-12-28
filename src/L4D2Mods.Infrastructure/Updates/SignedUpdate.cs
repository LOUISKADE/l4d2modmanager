using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace L4D2Mods.Infrastructure.Updates;

/// <summary>Only the desktop binary is updated. Never expand arbitrary paths from a release.</summary>
public static class SignedUpdate
{
    public const string ApplicationFile = "L4D2Mods.Desktop.exe";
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

    public static string Verify(string zipPath, string version, string currentVersion,
        CancellationToken token, string? stagingDirectory = null) =>
        ReadPackage(zipPath, version, currentVersion, token, Key.Value, stagingDirectory);

    internal static byte[] SignedData(string version, long length, string sha256, UpdateTarget? target = null) => Encoding.ASCII.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"LOUISKADE/l4d2modmanager\n{(target ?? UpdateTarget.Current).Id}\nv{version}\n{length}\n{sha256}\n"));

    internal static string ReadPackage(string zipPath, string version, string currentVersion,
        CancellationToken token, string publicKey, string? stagingDirectory = null, UpdateTarget? target = null)
    {
        token.ThrowIfCancellationRequested();
        if (!ReleaseClient.IsNewerStable(version, currentVersion) || version.StartsWith('v') || version.StartsWith('V'))
            throw new InvalidDataException("A newer stable version is required.");
        using var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaximumSize) throw new InvalidDataException("Invalid package size.");
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count != 2 || zip.GetEntry(ApplicationFile) is not { } payload ||
            zip.GetEntry(SignatureFile) is not { Length: SignatureSize } signature ||
            payload.Length is <= 0 or > MaximumSize)
            throw new InvalidDataException("Unexpected update contents.");
        var proof = new byte[SignatureSize];
        using (var input = signature.Open())
        {
            input.ReadExactly(proof);
            if (input.ReadByte() != -1) throw new InvalidDataException("Invalid signature length.");
        }

        string? staged = stagingDirectory is null ? null : Path.Combine(stagingDirectory, "candidate.exe");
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
            using var verifier = ECDsa.Create();
            verifier.ImportFromPem(publicKey);
            if (!verifier.VerifyData(SignedData(version, count, digest, target), proof, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new CryptographicException("Invalid release signature.");
            token.ThrowIfCancellationRequested();
            output?.Flush(flushToDisk: true);
            return digest;
        }
        catch
        {
            if (created) File.Delete(staged!);
            throw;
        }
    }
}
