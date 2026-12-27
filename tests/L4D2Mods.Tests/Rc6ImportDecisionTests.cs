using System.IO.Compression;
using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6ImportDecisionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc6-import-");
    private readonly GameInstallation _game;
    private readonly ModPackImporter _planner = new();
    private readonly ModPackInstaller _installer;

    public Rc6ImportDecisionTests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"x.vpk\" \"0\" // player\n\"other.vpk\" \"0\"\n}\n");
        _installer = new ModPackInstaller(Path.Combine(_root.FullName, "data"));
    }

    private ModPackMember CreateLocal(string name)
    {
        var file = Path.Combine(_game.AddonsRoot, name);
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/" + name + ".wav"] = "sound"u8.ToArray() });
        var bytes = File.ReadAllBytes(file);
        return new() { Name = name, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), Bytes = bytes.Length };
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void R03_alias_order_never_changes_more_than_preview(bool first, bool second)
    {
        var x = CreateLocal("x.vpk");
        var y = CreateLocal("other.vpk");
        var pack = Path.Combine(_root.FullName, "review.l4d2mods.json");
        File.WriteAllText(pack, ModPackExporter.SerializeManifest(new ModPackManifest
        {
            Items = [
                new() { Key = "local:a", Enabled = first, Members = [x with { Name = "a.vpk" }] },
                new() { Key = "local:b", Enabled = second, Members = [x with { Name = "b.vpk" }] },
                new() { Key = "local:y", Enabled = true, Members = [y] },
            ],
        }));
        var plan = _planner.BuildPlan(pack, _game);
        var conflict = first != second;
        Assert.Equal(conflict ? 2 : 0, plan.BlockedCount);
        Assert.Equal(first && second ? 2 : 1, plan.PlannedConfigChanges);
        Assert.All(plan.Items.Take(2), i => Assert.Equal(conflict, i.HasSettingConflict));
        var result = _installer.Install(pack, _game, true, requireGameStopped: false,
            expectedPlan: plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(plan.PlannedConfigChanges, result.ConfigChanges);
        Assert.Equal(plan.BlockedCount, result.UnresolvedCount);
        Assert.Equal(conflict ? 1 : 3, result.AppliedAddonKeys.Count);
        var doc = new AddonListReader().Read(_game.AddonListPath);
        Assert.Equal(first && second, doc.Find("x.vpk")!.Enabled);
        Assert.True(doc.Find("other.vpk")?.Enabled);
        Assert.Contains("// player", doc.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void R03_proxy_mapping_replans_and_blocks_both_conflicting_payloads_without_writes()
    {
        var bytes = "sample"u8.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var member = new ModPackMember { Name = "123.vpk", Bytes = bytes.Length, Sha256 = sha, Payload = $"payload/{sha}.vpk" };
        var manifest = new ModPackManifest
        {
            Items = [
                new() { Key = "workshop:123", Source = "workshop", WorkshopId = "123", Members = [member] },
                new() { Key = "local:123", Enabled = false, Members = [member with { Name = "_SHARE_123.vpk" }] },
            ],
        };
        var pack = Path.Combine(_root.FullName, "proxy.l4d2pack");
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                writer.Write(ModPackExporter.SerializeManifest(manifest));
            using var target = zip.CreateEntry(member.Payload).Open();
            target.Write(bytes);
        }
        var before = File.ReadAllBytes(_game.AddonListPath);
        var normal = _planner.BuildPlan(pack, _game);
        Assert.Equal(2, normal.ImportCount);
        var proxy = _planner.BuildPlan(pack, _game, installWorkshopAsLocalProxy: true);
        Assert.Equal(2, proxy.BlockedCount);
        Assert.False(proxy.HasEffectiveChanges);
        InstallResult Commit(ImportPlan plan) => _installer.Install(pack, _game, true, requireGameStopped: false,
            installWorkshopAsLocalProxy: true, expectedPlan: plan, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(Commit(normal).Success);
        var actual = Commit(proxy);
        Assert.Equal(2, actual.UnresolvedCount);
        Assert.Empty(actual.AppliedAddonKeys);
        Assert.Equal(0, actual.FilesCopied);
        Assert.Equal(before, File.ReadAllBytes(_game.AddonListPath));
        Assert.Empty(Directory.GetFiles(_game.AddonsRoot, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("reverse")]
    [InlineData("occupied")]
    [InlineData("late")]
    [InlineData("split")]
    [InlineData("valid")]
    public void R03_each_payload_uses_the_final_proxy_location_and_detects_collisions(string mode)
    {
        var pack = Path.Combine(_root.FullName, "proxy-map.l4d2pack");
        var targetPath = Path.Combine(_game.AddonsRoot, "_share_123.vpk");
        var original = File.ReadAllBytes(_game.AddonListPath);
        var alpha = "alpha"u8.ToArray();
        var omega = "omega"u8.ToArray();
        if (mode == "occupied") File.WriteAllBytes(targetPath, omega);
        if (mode == "split") File.WriteAllBytes(Path.Combine(_game.WorkshopAddonsRoot, "123_dir.vpk"), alpha);
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            ModPackMember Member(string name, byte[] bytes, bool include = true)
            {
                var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                string? path = include ? $"payload/{sha}.vpk" : null;
                if (path is not null)
                {
                    using var stream = zip.CreateEntry(path).Open();
                    stream.Write(bytes);
                }
                return new() { Name = name, Bytes = bytes.Length, Sha256 = sha, Payload = path };
            }
            var item = new ModPackItem
            {
                Key = "workshop:123", Source = "workshop", WorkshopId = "123",
                Members = mode == "split"
                    ? [Member("123_dir.vpk", alpha, false) with { Role = "directory" }, Member("123_000.vpk", omega)]
                    : [Member("123.vpk", alpha)],
            };
            var entries = new List<ModPackItem> { item };
            if (mode is "first" or "reverse")
            {
                entries.Add(new() { Key = "local:same", Members = [Member("_share_123.vpk", omega)] });
                if (mode == "reverse") entries.Reverse();
            }
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write(ModPackExporter.SerializeManifest(new ModPackManifest { Items = entries }));
        }
        var plan = _planner.BuildPlan(pack, _game, installWorkshopAsLocalProxy: true);
        Assert.NotNull(plan.Manifest);
        if (mode == "late") File.WriteAllBytes(targetPath, omega);
        var result = _installer.Install(pack, _game, true, requireGameStopped: false, expectedPlan: plan,
            installWorkshopAsLocalProxy: true, cancellationToken: TestContext.Current.CancellationToken);
        if (mode == "valid")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, result.ConfigChanges);
            Assert.Equal(alpha, File.ReadAllBytes(targetPath));
            Assert.True(new AddonListReader().Read(_game.AddonListPath).Find("_share_123.vpk")!.Enabled);
            return;
        }
        if (mode is "first" or "reverse") Assert.Equal(2, plan.BlockedCount);
        if (mode == "occupied") Assert.Equal(1, plan.VersionDiffersCount);
        if (mode == "late") Assert.False(result.Success);
        else Assert.False(plan.HasEffectiveChanges);
        if (mode == "split") Assert.Equal(1, plan.NeedDownloadCount);
        Assert.Equal(original, File.ReadAllBytes(_game.AddonListPath));
        Assert.Equal(0, result.FilesCopied);
        Assert.Empty(result.AppliedAddonKeys);
        if (mode is "occupied" or "late") Assert.Equal(omega, File.ReadAllBytes(targetPath));
        else Assert.False(File.Exists(targetPath));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
