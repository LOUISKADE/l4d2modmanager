using System.IO.Compression;
using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class PackBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pack-boundary-");
    private readonly GameInstallation _game;

    public PackBoundaryTests()
    {
        _game = new GameInstallation
        {
            InstallRoot = _root.FullName, SteamLibraryRoot = _root.FullName,
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"),
            InstallDirectoryName = "Left 4 Dead 2", ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n}\n");
    }

    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Load_order_limit_is_checked_before_replacing_an_existing_export(bool withFiles)
    {
        var sample = Path.Combine(_root.FullName, "sample.vpk");
        VpkPatchWriter.WriteVpk1(sample, new Dictionary<string, byte[]> { ["addoninfo.txt"] = [1] });
        var keys = new List<string>();
        for (var i = 0; i <= ShareCodeCodec.MaxLoadOrderCount; i++)
        {
            var id = 88000000 + i;
            File.Copy(sample, Path.Combine(_game.WorkshopAddonsRoot, $"{id}.vpk"));
            keys.Add($"workshop:{id}");
        }

        var path = Path.Combine(_root.FullName, withFiles ? "m.l4d2pack" : "m.l4d2mods.json");
        File.WriteAllText(path, "keep me");
        ExportResult Export(IEnumerable<string> selected, bool order = true) =>
            new ModPackExporter().Export(_game, path, "test", withFiles, selectedStableKeys: selected.ToHashSet(),
                loadOrder: order ? keys : null);

        var failed = Export(keys);
        Assert.False(failed.Success);
        Assert.Contains(ShareCodeCodec.MaxLoadOrderCount.ToString(), failed.Error);
        Assert.Equal("keep me", File.ReadAllText(path));

        // The cap applies after selection. An unordered pack can still contain all items.
        var inspector = new ModPackInspector();
        Assert.True(Export(keys.SkipLast(1)).Success);
        var ordered = inspector.Inspect(path);
        Assert.True(ordered.Ok);
        Assert.Equal(keys.SkipLast(1), ordered.Manifest!.LoadOrder);
        Assert.True(Export(keys, order: false).Success);
        var unordered = inspector.Inspect(path);
        Assert.True(unordered.Ok);
        Assert.Null(unordered.Manifest!.LoadOrder);
        Assert.Equal(keys.Count, unordered.Manifest.Items.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Split_preview_and_commit_count_only_missing_members_and_recheck_after_changes(bool proxy)
    {
        var file = Path.Combine(_root.FullName, "split.l4d2pack");
        var large = new byte[2 * 1024 * 1024];
        var small = new byte[1024];
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            ModPackMember Member(string name, string role, byte[] data)
            {
                var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var payload = $"payload/{sha}.vpk";
                using var stream = zip.CreateEntry(payload).Open();
                stream.Write(data);
                return new ModPackMember { Name = name, Role = role, Bytes = data.Length, Sha256 = sha, Payload = payload };
            }

            var manifest = new ModPackManifest
            {
                Items = [new ModPackItem
                {
                    Key = "workshop:88000001", Source = "workshop", WorkshopId = "88000001",
                    Members = [Member("88000001_dir.vpk", "directory", small), Member("88000001_000.vpk", "archive", large)],
                }],
            };
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write(ModPackExporter.SerializeManifest(manifest));
        }

        var target = proxy ? _game.AddonsRoot : _game.WorkshopAddonsRoot;
        var prefix = proxy ? WorkshopPrefetcher.SharedLocalPrefix : "";
        var archive = Path.Combine(target, prefix + "88000001_000.vpk");
        var index = Path.Combine(target, prefix + "88000001_dir.vpk");
        var work = Path.Combine(_root.FullName, "work");
        var probe = new TightSpace();
        var installer = new ModPackInstaller(work, probe);
        InstallResult Install(ImportPlan? confirmed = null) =>
            installer.Install(file, _game, commit: confirmed is not null, requireGameStopped: false,
                installWorkshopAsLocalProxy: proxy, expectedPlan: confirmed,
                cancellationToken: TestContext.Current.CancellationToken);

        ImportPlan Preview(bool enough)
        {
            var plan = new ModPackImporter().BuildPlan(file, _game, installWorkshopAsLocalProxy: proxy);
            Assert.Single(plan.Items);
            var ui = SharePackFeedbackCoordinator.EstimateImportPlanSpace(plan, _game, work, probe);
            var install = Install();
            Assert.True(install.Success, install.Error);
            Assert.Equal(plan.BytesToWrite, ui.TotalTargetBytes);
            Assert.Equal(install.DiskSpaceEstimate!.TotalRequiredBytes, ui.TotalRequiredBytes);
            Assert.Equal(enough, ui.HasSufficientSpace);
            return plan;
        }

        Preview(false);
        File.WriteAllBytes(archive, large);
        var ready = Preview(true);
        File.Delete(archive);
        Assert.False(Install(ready).Success);
        Assert.False(File.Exists(index));
        File.WriteAllBytes(archive, large);
        var retry = Install(Preview(true));
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(small.Length, retry.BytesCopied);
        Assert.Equal(small, File.ReadAllBytes(index));
        Assert.Equal(large, File.ReadAllBytes(archive));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Selecting_a_split_package_exports_only_referenced_volumes_not_numbered_siblings(bool withFiles)
    {
        var root = _game.WorkshopAddonsRoot;
        SplitVpkFixture.Write(Path.Combine(root, "55000001_dir.vpk"));
        var other = Path.Combine(root, "55000001_002.vpk");
        VpkPatchWriter.WriteVpk1(other, new Dictionary<string, byte[]> { ["other.txt"] = "independent"u8.ToArray() });
        File.WriteAllText(Path.Combine(root, "55000001_003.vpk"), "unreferenced");
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\t\"workshop\\55000001_002.vpk\" \"1\"\n}\n");

        var groups = new ModScanner().Discover(_game);
        var split = Assert.Single(groups, g => g.IndexFile is not null);
        var independent = Assert.Single(groups, g => g.SingleFile is not null);
        var selection = new HashSet<string> { split.Key };
        var exporter = new ModPackExporter();
        var output = Path.Combine(_root.FullName, withFiles ? "s.l4d2pack" : "s.l4d2mods.json");
        string[] expected = ["55000001_dir.vpk", "55000001_000.vpk", "55000001_001.vpk"];
        var preview = exporter.BuildManifest(_game, "split", selectedStableKeys: selection);
        Assert.Equal(expected, preview.Payloads.Select(p => p.Member.Name));
        var bytes = expected.Sum(name => new FileInfo(Path.Combine(root, name)).Length);
        if (withFiles)
            Assert.Equal(bytes, exporter.EstimateExportSpace(_game, output, true, selection).TotalTargetBytes);

        var result = exporter.Export(_game, output, "split", withFiles, selectedStableKeys: selection);
        Assert.True(result.Success, result.Error);
        Assert.Equal(bytes, result.TotalBytes);
        var inspected = new ModPackInspector().Inspect(output);
        Assert.True(inspected.Ok);
        Assert.Equal(expected, Assert.Single(inspected.Manifest!.Items).Members.Select(m => m.Name));
        if (withFiles)
        {
            var otherHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(other))).ToLowerInvariant();
            using var zip = ZipFile.OpenRead(output);
            Assert.Null(zip.GetEntry($"payload/{otherHash}.vpk"));
        }

        var next = exporter.BuildManifest(_game, "other", selectedStableKeys: new HashSet<string> { independent.Key });
        Assert.Equal(other, Assert.Single(next.Payloads).AbsolutePath);
    }

    private sealed class TightSpace : IDiskSpaceProbe
    {
        public DiskSpaceQueryResult QueryAvailableSpace(string path) => new()
        {
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            Available = true, AvailableFreeBytes = 17L * 1024 * 1024,
        };
    }
}
