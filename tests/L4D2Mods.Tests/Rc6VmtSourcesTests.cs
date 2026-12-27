using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6VmtSourcesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc6-vmt-");
    private readonly GameInstallation _game;
    private string Source => Path.Combine(_game.AddonsRoot, "a.vpk");
    private string Patch => Path.Combine(_game.AddonsRoot, SafehousePluginService.VmtFixPatchFileName);

    public Rc6VmtSourcesTests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(_game.AddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"a.vpk\" \"1\"\n}\n");
        WriteMaterial("original");
    }

    private void WriteMaterial(string texture) => VpkPatchWriter.WriteVpk1(Source,
        new Dictionary<string, byte[]> { ["materials/models/a.vmt"] =
            System.Text.Encoding.UTF8.GetBytes("LightmappedGeneric\n{ $basetexture " + texture + " }\n") });

    [Theory]
    [InlineData("disabled")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    public void R10_sources_must_be_enabled_readable_and_current(string kind)
    {
        if (kind == "disabled") File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"a.vpk\" \"0\"\n}\n");
        if (kind == "missing") File.Delete(Source);
        if (kind == "corrupt")
        {
            var bytes = File.ReadAllBytes(Source);
            bytes[^2] ^= 1;
            File.WriteAllBytes(Source, bytes);
        }
        var cfg = File.ReadAllBytes(_game.AddonListPath);
        var plugin = new SafehousePluginService(_root.FullName);
        var result = plugin.InstallVmtFixMod(_game, [Source], false);
        Assert.False(result.Success);
        Assert.False(File.Exists(Patch));
        Assert.False(File.Exists(plugin.ResolveVmtManifestPath(_game)));
        Assert.Equal(cfg, File.ReadAllBytes(_game.AddonListPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R10_source_change_during_rebuild_cannot_leave_a_stale_patch(bool editInPlace)
    {
        var initial = new SafehousePluginService(_root.FullName);
        Assert.True(initial.InstallVmtFixMod(_game, [Source], false).Success);
        var manifest = initial.ResolveVmtManifestPath(_game);
        var before = new[] { Patch, manifest, _game.AddonListPath }.ToDictionary(f => f, File.ReadAllBytes);
        WriteMaterial("revision");
        var revision = File.ReadAllBytes(Source);
        var attempted = false;
        var service = new SafehousePluginService(_root.FullName)
        {
            VmtCheckpoint = step =>
            {
                if (step != LibraryStep.FilesPlaced) return;
                attempted = true;
                if (editInPlace) File.WriteAllText(Source, "changed");
                else File.Move(Source, Source + ".moved");
            },
        };
        var result = service.InstallVmtFixMod(_game, [Source], false);
        Assert.True(attempted);
        Assert.False(result.Success);
        Assert.Equal(revision, File.ReadAllBytes(Source));
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(initial.InstallVmtFixMod(_game, [Source], false).Success);
        Assert.NotEqual(before[Patch], File.ReadAllBytes(Patch));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
