using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ModPackAccountGuardTests
{
    [Theory]
    [InlineData("extract")]
    [InlineData("placed")]
    [InlineData("reuse")]
    public void Account_change_cannot_commit_an_import_from_the_previous_session(string phase)
    {
        var root = Directory.CreateTempSubdirectory("account-import-");
        try
        {
            var work = Path.Combine(root.FullName, "work");
            var game = new GameInstallation
            {
                SteamLibraryRoot = root.FullName, InstallRoot = root.FullName, InstallDirectoryName = "test",
                GameDataRoot = Path.Combine(root.FullName, "left4dead2"), IsUsable = true, ManifestValid = true,
            };
            Directory.CreateDirectory(game.AddonsRoot);
            var file = Path.Combine(game.AddonsRoot, "one.vpk");
            VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/one.wav"] = [1, 2, 3] });
            File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"one.vpk\" \"1\"\n}\n");
            var pack = Path.Combine(root.FullName, "one.l4d2pack");
            var export = new ModPackExporter().Export(game, pack, "test", withFiles: true);
            Assert.True(export.Success, export.Error);
            if (phase != "reuse") File.Delete(file);
            File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"one.vpk\" \"0\"\n}\n");
            var before = File.ReadAllBytes(game.AddonListPath);
            var extracted = false;
            var switched = false;
            var reviewed = game.WithSessionCheck(() =>
            {
                switched |= phase == "extract" ? extracted : File.Exists(file);
                return !switched;
            });
            var installer = new ModPackInstaller(work) { AfterPayloadWrite = _ => extracted = true };
            var result = installer.Install(pack, reviewed, true, requireGameStopped: false,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.True(switched, result.Error);
            Assert.Equal(phase != "reuse", extracted);
            if (phase == "placed") Assert.True(result.RolledBack);
            Assert.Equal(phase == "reuse", File.Exists(file));
            Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
            Assert.Empty(Directory.EnumerateFiles(root.FullName, "*.tmp", SearchOption.AllDirectories));
            Assert.Empty(new OperationRecoveryService(work).InspectReadOnly(game).ActionableItems);
        }
        finally { root.Delete(recursive: true); }
    }
}
