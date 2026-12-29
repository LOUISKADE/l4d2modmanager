using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Infrastructure.Updates;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class LauncherUpdateCompatibilityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Existing_single_exe_feed_stays_bound_to_the_installed_host(bool compatibility, bool hasLauncher)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-update-contract-");
        try
        {
            var launcher = Path.Combine(root.FullName, "SafehouseLauncher.exe");
            if (hasLauncher) File.WriteAllText(launcher, "preserve this launcher");
            var target = compatibility ? UpdateTarget.Compatibility : UpdateTarget.Standard;
            var other = compatibility ? UpdateTarget.Standard : UpdateTarget.Compatibility;
            var id = compatibility ? "win-x64-compat" : "win-x64";
            Assert.Equal($"L4D2ModManager-Update-v3.6.0-{id}.zip", target.FileName("3.6.0"));
            var zip = Path.Combine(root.FullName, target.FileName("3.6.0"));
            var desktop = "offline desktop fixture"u8.ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(desktop));
            // Construct the previously released format without using the production serializer.
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var signed = Encoding.ASCII.GetBytes(FormattableString.Invariant(
                $"LOUISKADE/l4d2modmanager\n{id}\nv3.6.0\n{desktop.Length}\n{digest}\n"));
            var proof = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var app = archive.CreateEntry("L4D2Mods.Desktop.exe").Open()) app.Write(desktop);
                using (var sig = archive.CreateEntry("update.sig").Open()) sig.Write(proof);
            }
            string Stage(UpdateTarget build) => SignedUpdate.ReadPackage(zip, "3.6.0", "3.5.2-rc.3",
                TestContext.Current.CancellationToken, key.ExportSubjectPublicKeyInfoPem(), root.FullName, build);
            Assert.Throws<CryptographicException>(() => Stage(other));
            Assert.Equal(digest, Stage(target));
            var staged = Path.Combine(root.FullName, "candidate.exe");
            Assert.Equal(desktop, File.ReadAllBytes(staged));
            File.Delete(staged);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
                archive.CreateEntry("SafehouseLauncher.exe");
            Assert.Throws<InvalidDataException>(() => Stage(target));
            Assert.False(File.Exists(staged));
            if (hasLauncher) Assert.Equal("preserve this launcher", File.ReadAllText(launcher));
            else Assert.False(File.Exists(launcher));
        }
        finally { root.Delete(recursive: true); }
    }
}
