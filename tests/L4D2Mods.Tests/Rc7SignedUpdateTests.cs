using System.IO.Compression;
using System.Security.Cryptography;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc7SignedUpdateTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc7-signature-");
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _exe = "fixture application payload"u8.ToArray();
    private string Zip => Path.Combine(_root.FullName, "update.zip");
    private string Staged => Path.Combine(_root.FullName, "candidate.exe");
    private string Hash => Convert.ToHexString(SHA256.HashData(_exe));

    private void Package(string kind = "valid", UpdateTarget? target = null)
    {
        using var archive = ZipFile.Open(Zip, ZipArchiveMode.Create);
        void Add(string name, byte[] contents)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(contents);
        }
        var signed = SignedUpdate.SignedData(kind == "wrong-version" ? "3.5.2" : "3.5.1", _exe.Length, Hash, target);
        var proof = _key.SignData(signed, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Add(kind == "wrong-name" ? "Uninstall.exe" : SignedUpdate.ApplicationFile,
            kind == "tampered" ? "altered application payload"u8.ToArray() : _exe);
        if (kind != "missing") Add(SignedUpdate.SignatureFile, kind == "short" ? proof[..32] : proof);
        if (kind == "duplicate") Add(SignedUpdate.ApplicationFile, _exe);
        if (kind == "extra") Add("portable_data/user.json", [1, 2]);
    }

    private string Read(CancellationToken token, string current = "3.5.1-rc.7") =>
        SignedUpdate.ReadPackage(Zip, "3.5.1", current, token, _key.ExportSubjectPublicKeyInfoPem(), _root.FullName);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Renaming_a_valid_archive_does_not_change_its_signed_target(bool compatibility)
    {
        var target = compatibility ? UpdateTarget.Compatibility : UpdateTarget.Standard;
        var other = compatibility ? UpdateTarget.Standard : UpdateTarget.Compatibility;
        Package(target: target);
        var key = _key.ExportSubjectPublicKeyInfoPem();
        string Stage(UpdateTarget build) => SignedUpdate.ReadPackage(Zip, "3.5.1", "3.5.0",
            TestContext.Current.CancellationToken, key, _root.FullName, build);
        Assert.Throws<CryptographicException>(() => Stage(other));
        Assert.False(File.Exists(Staged));
        Assert.Equal(Hash, Stage(target));
    }

    [Fact]
    public void Only_the_expected_desktop_file_can_be_staged()
    {
        Package();
        Assert.Equal(Hash, Read(TestContext.Current.CancellationToken));
        Assert.Equal(_exe, File.ReadAllBytes(Staged));
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Theory]
    [InlineData("wrong-version")]
    [InlineData("wrong-name")]
    [InlineData("extra")]
    [InlineData("tampered")]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    public void Invalid_packages_do_not_leave_installable_files(string kind)
    {
        Package(kind);
        var error = Record.Exception(() => Read(TestContext.Current.CancellationToken));
        Assert.True(error is InvalidDataException or CryptographicException);
        Assert.False(File.Exists(Staged));
        Assert.Single(_root.EnumerateFiles("*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Production_pinned_identity_does_not_trust_the_test_signer()
    {
        Package();
        Assert.Throws<CryptographicException>(() => SignedUpdate.Verify(Zip, "3.5.1", "3.5.0", TestContext.Current.CancellationToken, _root.FullName));
        Assert.False(File.Exists(Staged));
    }

    [Theory]
    [InlineData("3.5.1")]
    [InlineData("3.6.0")]
    [InlineData("unknown")]
    public void Equal_older_or_unknown_versions_cannot_install(string current)
    {
        Package();
        Assert.Throws<InvalidDataException>(() => Read(TestContext.Current.CancellationToken, current));
        Assert.False(File.Exists(Staged));
    }

    [Fact]
    public void Cancellation_and_name_collisions_preserve_other_files()
    {
        Package();
        Assert.Throws<OperationCanceledException>(() => Read(new CancellationToken(true)));
        File.WriteAllText(Staged, "not ours");
        Assert.Throws<IOException>(() => Read(TestContext.Current.CancellationToken));
        Assert.Equal("not ours", File.ReadAllText(Staged));
    }

    public void Dispose()
    {
        _key.Dispose();
        _root.Delete(recursive: true);
    }
}
