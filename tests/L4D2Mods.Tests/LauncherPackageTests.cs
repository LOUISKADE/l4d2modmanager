using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class LauncherPackageTests : IDisposable
{
    private const string Repo = "LOUISKADE/l4d2modmanager-launcher";
    private const string Role = "launcher-win-x64";
    private const string Version = "1.0.1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("launcher-contract-");
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _bytes = "synthetic payload for signature checks only"u8.ToArray();
    private string Zip => Path.Combine(_root.FullName, "renamed.zip");
    private string Key => _key.ExportSubjectPublicKeyInfoPem();
    private static UpdateTarget Launcher => UpdateTarget.Launcher;

    // Build the wire format independently. These bytes are never executed.
    private byte[] Package(string name = "SafehouseLauncher.exe", string repo = Repo, string role = Role,
        string version = Version, bool corrupt = false)
    {
        var text = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{repo}\n{role}\nv{version}\n{_bytes.Length}\n{Convert.ToHexString(SHA256.HashData(_bytes))}\n"));
        var signature = _key.SignData(text, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var zip = ZipFile.Open(Zip, ZipArchiveMode.Create);
        using (var file = zip.CreateEntry(name).Open()) file.Write(corrupt ? "changed"u8 : _bytes);
        using (var file = zip.CreateEntry("update.sig").Open()) file.Write(signature);
        return [.. text, .. signature];
    }

    private VerifiedUpdate Read(string current = "1.0.0", string? stage = null) =>
        SignedUpdate.ReadVerifiedPackage(Launcher, Zip, Version, current,
            TestContext.Current.CancellationToken, Key, stage);

    [Fact]
    public void Launcher_has_its_own_version_domain_and_canonical_proof()
    {
        var proof = Package();
        var result = Read("1.0.1-rc.1");
        Assert.Equal("SafehouseLauncher-Update-v1.0.1-win-x64.zip", Launcher.FileName(Version));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_bytes)), result.Sha256);
        Assert.Equal(proof, result.Proof.ToArray());
        Assert.Throws<CryptographicException>(() => SignedUpdate.VerifyPackage(Launcher, Zip, Version, "1.0.0",
            TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => SignedUpdate.Verify(Zip, Version, "1.0.0",
            TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => Read(Version));
        Assert.Throws<InvalidDataException>(() => Read("1.1.0"));
        Assert.Throws<InvalidDataException>(() => Read("unknown"));
    }

    [Theory]
    [InlineData("LOUISKADE/l4d2modmanager", Role, Version, false)]
    [InlineData(Repo, "win-x64", Version, false)]
    [InlineData(Repo, "win-x64-compat", Version, false)]
    [InlineData(Repo, Role, "1.0.2", false)]
    [InlineData(Repo, Role, Version, true)]
    public void Repackaging_cannot_change_the_signed_identity(string repo, string role, string version, bool corrupt)
    {
        Package(repo: repo, role: role, version: version, corrupt: corrupt);
        Assert.Throws<CryptographicException>(() => Read(stage: _root.FullName));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public void A_launcher_signature_cannot_authorize_desktop_bytes_under_the_desktop_name()
    {
        Package(name: SignedUpdate.ApplicationFile);
        foreach (var desktop in new[] { UpdateTarget.Standard, UpdateTarget.Compatibility })
            Assert.Throws<CryptographicException>(() => SignedUpdate.ReadPackage(Zip, Version, "1.0.0",
                TestContext.Current.CancellationToken, Key, _root.FullName, desktop));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData("SafehouseLauncher.exe")]
    [InlineData("update.sig")]
    [InlineData("L4D2Mods.Desktop.exe")]
    [InlineData("../other")]
    public void Extra_or_duplicate_entries_are_rejected(string name)
    {
        Package();
        using (var zip = ZipFile.Open(Zip, ZipArchiveMode.Update)) zip.CreateEntry(name);
        Assert.Throws<InvalidDataException>(() => Read(stage: _root.FullName));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData("0.9.0", "1.0.1-rc.1")]
    [InlineData("1.0.0", "1.0.1+rev")]
    [InlineData("1.0.0", "01.0.1")]
    public void Launcher_update_requires_a_canonical_stable_release(string current, string version)
    {
        Package(version: version);
        Assert.Throws<InvalidDataException>(() => SignedUpdate.ReadPackage(Zip, version, current,
            TestContext.Current.CancellationToken, Key, _root.FullName, Launcher));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData("update.sig", (int)FileAttributes.ReparsePoint)]
    [InlineData("SafehouseLauncher.exe", (int)FileAttributes.Directory)]
    [InlineData("SafehouseLauncher.exe", unchecked((int)0xA1FF0000))]
    public void Redirected_or_directory_entries_never_become_candidates(string name, int attributes)
    {
        Package();
        using (var zip = ZipFile.Open(Zip, ZipArchiveMode.Update)) zip.GetEntry(name)!.ExternalAttributes = attributes;
        Assert.Throws<InvalidDataException>(() => Read(stage: _root.FullName));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public void Both_compressed_and_expanded_launcher_sizes_are_bounded()
    {
        Assert.Equal(8L * 1024 * 1024, Launcher.SizeLimit);
        using (var file = File.Create(Zip)) file.SetLength(Launcher.SizeLimit + 1);
        Assert.Throws<InvalidDataException>(() => Read());
        File.Delete(Zip);
        using (var zip = ZipFile.Open(Zip, ZipArchiveMode.Create))
        {
            using (var sig = zip.CreateEntry("update.sig").Open()) sig.Write(new byte[64]);
            using var payload = zip.CreateEntry("SafehouseLauncher.exe").Open();
            var block = new byte[64 * 1024];
            for (int i = 0; i < 128; i++) payload.Write(block);
            payload.WriteByte(1);
        }
        Assert.True(new FileInfo(Zip).Length < Launcher.SizeLimit);
        Assert.Throws<InvalidDataException>(() => Read(stage: _root.FullName));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public void A_signed_non_PE_cannot_be_staged_and_existing_files_are_preserved()
    {
        var proof = Package();
        var desktop = Path.Combine(_root.FullName, "candidate.exe");
        var occupied = Path.Combine(_root.FullName, "launcher-candidate.exe");
        File.WriteAllText(desktop, "desktop");
        Assert.Throws<BadImageFormatException>(() => Read(stage: _root.FullName));
        Assert.False(File.Exists(occupied));
        File.WriteAllBytes(occupied, _bytes);
        Assert.Throws<BadImageFormatException>(() => SignedUpdate.VerifyFile(Launcher, occupied, Version, proof, Key));
        File.WriteAllText(occupied, "existing");
        Assert.ThrowsAny<IOException>(() => Read(stage: _root.FullName));
        Assert.Equal("existing", File.ReadAllText(occupied));
        Assert.Equal("desktop", File.ReadAllText(desktop));
    }

    [Fact]
    public void File_proof_checks_original_bytes_without_relaxing_the_upgrade_gate()
    {
        var proof = Package(SignedUpdate.ApplicationFile, "LOUISKADE/l4d2modmanager", "win-x64");
        var path = Path.Combine(_root.FullName, "previous.exe");
        File.WriteAllBytes(path, _bytes);
        string Verify() => SignedUpdate.VerifyFile(UpdateTarget.Standard, path, Version, proof, Key);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_bytes)), Verify());
        Assert.Throws<InvalidDataException>(() => SignedUpdate.VerifyFile(Launcher, path, Version, proof, Key));
        Assert.Throws<InvalidDataException>(() => SignedUpdate.VerifyFile(UpdateTarget.Compatibility, path, Version, proof, Key));
        Assert.Throws<InvalidDataException>(() => SignedUpdate.VerifyFile(UpdateTarget.Standard, path, "1.0.0", proof, Key));
        Assert.Throws<InvalidDataException>(() => SignedUpdate.ReadPackage(Zip, Version, Version,
            TestContext.Current.CancellationToken, Key, target: UpdateTarget.Standard));
        proof[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => Verify());
        proof[^1] ^= 1;
        File.AppendAllText(path, "changed");
        Assert.Throws<InvalidDataException>(() => Verify());
    }

    public void Dispose()
    {
        _key.Dispose();
        _root.Delete(recursive: true);
    }
}
