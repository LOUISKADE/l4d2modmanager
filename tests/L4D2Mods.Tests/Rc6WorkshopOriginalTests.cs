using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6WorkshopOriginalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc6-proxy-");
    private readonly GameInstallation _game;
    private string Original => Path.Combine(_game.WorkshopAddonsRoot, "913.vpk");
    private string Proxy => Path.Combine(_game.AddonsRoot, "_lm_913.vpk");

    public Rc6WorkshopOriginalTests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\912.vpk\" \"1\"\n\"workshop\\913.vpk\" \"1\"\n}\n");
        WritePackage(Original, "original");
        WritePackage(Path.Combine(_game.WorkshopAddonsRoot, "912.vpk"), "other");
    }

    private static void WritePackage(string path, string text) => VpkPatchWriter.WriteVpk1(path,
        new Dictionary<string, byte[]> { ["sound/a.wav"] = System.Text.Encoding.UTF8.GetBytes(text) });

    [Fact]
    public void Copy_sync_detects_same_size_and_timestamp_and_retries_after_corrupt_download()
    {
        var service = new LocalStagingService(_root.FullName) { TryLink = (_, _) => false };
        Assert.True(service.EnableAndSync(_game, false).Success);
        Assert.Equal(0, service.InspectStatus(_game).OutOfSyncCount);
        var old = File.ReadAllBytes(Proxy);
        var stamp = File.GetLastWriteTimeUtc(Proxy);
        File.Delete(Original);
        WritePackage(Original, "revision");
        var update = File.ReadAllBytes(Original);
        Assert.Equal(old.Length, update.Length);
        Assert.NotEqual(old, update);

        var damaged = update.ToArray();
        damaged[^1] ^= 1;
        File.WriteAllBytes(Original, damaged);
        File.SetLastWriteTimeUtc(Original, stamp);
        Assert.Equal("913", Assert.Single(service.InspectStatus(_game).OutOfSyncWorkshopIds));
        Assert.False(service.EnableAndSync(_game, false).Success);
        Assert.Equal(old, File.ReadAllBytes(Proxy));

        File.WriteAllBytes(Original, update);
        File.SetLastWriteTimeUtc(Original, stamp);
        Assert.Equal(1, service.InspectStatus(_game).OutOfSyncCount);
        var retry = service.EnableAndSync(_game, false);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(1, retry.UpdatedCount);
        Assert.Equal(update, File.ReadAllBytes(Proxy));
        Assert.Equal(0, service.InspectStatus(_game).OutOfSyncCount);
        Assert.Equal(0, service.EnableAndSync(_game, false).UpdatedCount);

        File.WriteAllBytes(Proxy, old);
        File.SetLastWriteTimeUtc(Proxy, stamp);
        Assert.Equal(1, service.InspectStatus(_game).OutOfSyncCount);
        Assert.False(service.EnableAndSync(_game, false).Success);
        Assert.Equal(old, File.ReadAllBytes(Proxy));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("html")]
    [InlineData("bad-tree")]
    [InlineData("bad-data")]
    [InlineData("no-payload")]
    [InlineData("locked")]
    [InlineData("copy")]
    public void R01_restore_requires_every_original_and_preserves_the_last_good_copy(string failure)
    {
        var service = failure == "copy"
            ? new LocalStagingService(_root.FullName) { TryLink = (_, _) => false }
            : new LocalStagingService(_root.FullName);
        var valid = File.ReadAllBytes(Original);
        Assert.True(service.EnableAndSync(_game, false).Success);
        var config = File.ReadAllBytes(_game.AddonListPath);
        var manifestPath = service.ResolveManifestPath(_game);
        var manifest = File.ReadAllBytes(manifestPath);
        File.Delete(Original); // unlink before writing the placeholder to avoid truncating the proxy
        if (failure != "missing")
        {
            var corrupt = valid.ToArray();
            corrupt[^1] ^= 1;
            File.WriteAllBytes(Original, failure switch
            {
                "empty" or "copy" => [], "html" => "<html>waiting</html>"u8.ToArray(),
                "bad-tree" => valid[..12], "bad-data" => corrupt, _ => valid,
            });
            if (failure == "no-payload") WritePackage(Original, "");
        }
        using (var hold = failure == "locked" ? File.Open(Original, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var result = service.DisableAndRestore(_game, false);
            Assert.False(result.Success);
            Assert.Equal(0, result.RestoredCount);
            Assert.Contains("913.vpk", result.Error, StringComparison.Ordinal);
            if (failure == "bad-data") Assert.False(service.EnableAndSync(_game, false).Success);
        }
        Assert.Equal(valid, File.ReadAllBytes(Proxy));
        Assert.True(File.Exists(Path.Combine(_game.AddonsRoot, "_lm_912.vpk")));
        Assert.Equal(config, File.ReadAllBytes(_game.AddonListPath));
        Assert.Equal(manifest, File.ReadAllBytes(manifestPath));
        File.Delete(Original);
        WritePackage(Original, "new valid revision");
        var retry = service.DisableAndRestore(_game, false);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(2, retry.RestoredCount);
        Assert.False(File.Exists(Proxy));
        Assert.True(new AddonListReader().Read(_game.AddonListPath).Find(@"workshop\913.vpk")?.Enabled);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("list-changed")]
    [InlineData("original-restored")]
    [InlineData("proxy-replaced")]
    public void Missing_original_requires_review_then_restores_other_items_without_deleting_the_local_copy(string mode)
    {
        var service = new LocalStagingService(_root.FullName);
        Assert.True(service.EnableAndSync(_game, false).Success);
        var bytes = File.ReadAllBytes(Proxy);
        File.Delete(Original);
        var preview = service.DisableAndRestore(_game, false);
        Assert.False(preview.Success);
        Assert.NotNull(preview.MissingOriginals);
        Assert.Equal("913", preview.MissingOriginals.WorkshopIds);
        switch (mode)
        {
            case "list-changed": File.AppendAllText(_game.AddonListPath, "// external edit"); break;
            case "original-restored": WritePackage(Original, "new version"); break;
            case "proxy-replaced": File.Delete(Proxy); File.WriteAllText(Proxy, "untracked"); break;
        }
        var before = File.ReadAllBytes(_game.AddonListPath);
        var approved = service.DisableAndRestore(_game, false, preview.MissingOriginals);
        var other = Path.Combine(_game.AddonsRoot, "_lm_912.vpk");
        if (mode != "confirm")
        {
            Assert.False(approved.Success);
            Assert.Equal(before, File.ReadAllBytes(_game.AddonListPath));
            Assert.True(File.Exists(other));
            Assert.True(File.Exists(Proxy));
            return;
        }
        Assert.True(approved.Success, approved.Error);
        Assert.Equal(1, approved.RestoredCount);
        Assert.NotEmpty(approved.Warnings);
        Assert.Equal(bytes, File.ReadAllBytes(Proxy));
        Assert.False(File.Exists(other));
        var list = new AddonListReader().Read(_game.AddonListPath);
        Assert.False(list.Find("_lm_913.vpk")!.Enabled);
        Assert.True(list.Find(@"workshop\912.vpk")!.Enabled);
        Assert.False(list.Find(@"workshop\913.vpk")!.Enabled);
        Assert.False(service.InspectStatus(_game).IsActive);
        Assert.False(new OperationRecoveryService(_root.FullName).InspectReadOnly(_game).HasActionableItems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R01_initial_sync_rejects_unrestorable_sources(bool emptyEntry)
    {
        var config = File.ReadAllBytes(_game.AddonListPath);
        if (emptyEntry) WritePackage(Original, "");
        else
        {
            var corrupt = File.ReadAllBytes(Original);
            corrupt[^1] ^= 1;
            File.WriteAllBytes(Original, corrupt);
        }
        var service = new LocalStagingService(_root.FullName);
        Assert.False(service.EnableAndSync(_game, false).Success);
        Assert.False(File.Exists(Proxy));
        Assert.False(File.Exists(Path.Combine(_game.AddonsRoot, "_lm_912.vpk")));
        Assert.False(File.Exists(service.ResolveManifestPath(_game)));
        Assert.Equal(config, File.ReadAllBytes(_game.AddonListPath));
    }

    [Fact]
    public void R01_the_verified_replacement_cannot_be_swapped_during_commit()
    {
        bool attempted = false;
        var service = new LocalStagingService(_root.FullName)
        {
            RestoreCheckpoint = stage =>
            {
                if (stage != LibraryStep.FilesPlaced) return;
                attempted = true;
                Assert.Throws<IOException>(() => File.Delete(Original));
            },
        };
        Assert.True(service.EnableAndSync(_game, false).Success);
        File.Delete(Original);
        WritePackage(Original, "replacement");
        var valid = File.ReadAllBytes(Original);
        var result = service.DisableAndRestore(_game, false);
        Assert.True(result.Success, result.Error);
        Assert.True(attempted);
        Assert.Equal(valid, File.ReadAllBytes(Original));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
