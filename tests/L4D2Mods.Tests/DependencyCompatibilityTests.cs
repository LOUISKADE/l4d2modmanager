using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Microsoft.Data.Sqlite;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DependencyCompatibilityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-deps-");
    private readonly GameInstallation _game;
    private string Catalog => Path.Combine(_root.FullName, "catalog.db");
    private string Original => Path.Combine(_game.WorkshopAddonsRoot, "451.vpk");
    private LibraryScanRequest Request => new() { Installation = _game, DatabasePath = Catalog };

    public DependencyCompatibilityTests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\451.vpk\" \"1\"\n}\n");
        VpkPatchWriter.WriteVpk1(Original, new Dictionary<string, byte[]> { ["materials/simple.vmt"] = "ok"u8.ToArray() });
    }

    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("dll", "native-missing")]
    [InlineData("wrapped", "native-missing")]
    [InlineData("arch", "native-incompatible")]
    [InlineData("export", "native-incompatible")]
    [InlineData("init", "initialization")]
    [InlineData("denied", "storage")]
    public async Task Missing_cache_scans_current_disk_without_a_database_or_write_permission(string fault, string code)
    {
        Exception error = fault switch
        {
            "dll" => new DllNotFoundException(_root.FullName),
            "wrapped" => new TypeInitializationException("connection", new DllNotFoundException(_root.FullName)),
            "arch" => new BadImageFormatException(_root.FullName),
            "export" => new EntryPointNotFoundException(),
            "init" => new InvalidOperationException(),
            _ => new UnauthorizedAccessException(_root.FullName),
        };
        var scanner = new LibraryScanCoordinator { OpenIndex = _ => throw error };
        var list = File.ReadAllBytes(_game.AddonListPath);
        var scan = await scanner.ScanAsync(Request, TestContext.Current.CancellationToken);
        Assert.Equal(code, scan.IndexUnavailableReason);
        Assert.True(scan.IsIndexReadOnly);
        Assert.True(scan.HasTrustedSnapshot);
        Assert.Null(scan.WriteLockOwner);
        Assert.Null(scan.MatchedInstallationId);
        Assert.Null(scan.IndexResult);
        Assert.NotNull(scan.ConflictReport);
        Assert.NotNull(scan.ScopeReport);
        Assert.Equal(1, scan.AnalyzedMods);
        var mod = Assert.Single(scan.Mods);
        Assert.True(mod.Enabled);
        Assert.Equal(Original, mod.PrimaryPath);
        Assert.Single(mod.Members);
        Assert.Equal("workshop:451", mod.StableKey);
        var notice = Assert.Single(scan.DiscoveryDiagnostics, s => s.Contains(code, StringComparison.Ordinal));
        Assert.DoesNotContain(_root.FullName, notice, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Catalog));
        Assert.Equal(list, File.ReadAllBytes(_game.AddonListPath));
    }

    [Fact]
    public async Task Invalid_index_bytes_survive_scan_and_do_not_stick_a_writer_lock()
    {
        File.WriteAllText(Catalog, "foreign database, never delete");
        var before = File.ReadAllBytes(Catalog);
        var scan = await new LibraryScanCoordinator().ScanAsync(Request, TestContext.Current.CancellationToken);
        Assert.Equal("storage", scan.IndexUnavailableReason);
        Assert.True(scan.IsIndexReadOnly);
        Assert.True(Assert.Single(scan.Mods).Enabled);
        Assert.Equal(before, File.ReadAllBytes(Catalog));
        using var writer = WriteLock.TryAcquire(Catalog, "verify");
        Assert.True(writer.IsHeld);
    }

    [Fact]
    public async Task Corrupt_cache_query_never_displays_another_installation_or_stale_rows()
    {
        var scanner = new LibraryScanCoordinator();
        var ct = TestContext.Current.CancellationToken;
        var first = await scanner.ScanAsync(Request, ct);
        Assert.False(first.IsIndexReadOnly);
        // Leave a valid schema marker but rename a table. The catalog opens and
        // initializes successfully, then the first real query fails.
        using (var connection = new SqliteConnection($"Data Source={Catalog};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE installations RENAME TO old_installations";
            command.ExecuteNonQuery();
        }
        var other = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = Path.Combine(_root.FullName, "other"),
            InstallDirectoryName = "other", GameDataRoot = Path.Combine(_root.FullName, "other", "left4dead2"),
            IsUsable = true,
        };
        Directory.CreateDirectory(other.WorkshopAddonsRoot);
        File.Copy(Original, Path.Combine(other.WorkshopAddonsRoot, "452.vpk"));
        var second = await scanner.ScanAsync(Request with { Installation = other }, ct);
        Assert.True(second.IsIndexReadOnly);
        Assert.Equal("storage", second.IndexUnavailableReason);
        Assert.Equal("workshop:452", Assert.Single(second.Mods).StableKey);
        Assert.Null(second.MatchedInstallationId);
        Assert.Null(second.IndexResult);
    }

    [Fact]
    public async Task Future_schema_is_not_downgraded_or_switched_to_wal()
    {
        using (var connection = new SqliteConnection($"Data Source={Catalog};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version={IndexStore.SchemaVersion + 1}";
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(Catalog);
        var scan = await new LibraryScanCoordinator().ScanAsync(Request, TestContext.Current.CancellationToken);
        Assert.Equal("initialization", scan.IndexUnavailableReason);
        Assert.True(scan.IsIndexReadOnly);
        Assert.Equal(before, File.ReadAllBytes(Catalog));
    }

    [Fact]
    public async Task Canceled_cache_open_does_not_start_a_fallback_scan()
    {
        var scanner = new LibraryScanCoordinator { OpenIndex = _ => throw new OperationCanceledException() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scanner.ScanAsync(Request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Missing_rows_and_broken_packages_are_not_shown_as_disabled_or_healthy()
    {
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n}\n");
        File.WriteAllText(Path.Combine(_game.AddonsRoot, "broken.vpk"), "bad");
        var scanner = new LibraryScanCoordinator { OpenIndex = _ => throw new DllNotFoundException() };
        var scan = await scanner.ScanAsync(Request, TestContext.Current.CancellationToken);
        Assert.Equal(2, scan.Mods.Count);
        Assert.All(scan.Mods, m => Assert.Null(m.Enabled));
        Assert.Single(scan.Mods, m => m.IsBroken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unavailable_hardlinks_use_copies_and_keep_foreign_replacements(bool replace)
    {
        var service = new LocalStagingService(_root.FullName) { TryLink = (_, _) => throw new EntryPointNotFoundException() };
        var initial = File.ReadAllBytes(_game.AddonListPath);
        var bytes = File.ReadAllBytes(Original);
        var result = service.EnableAndSync(_game, requireGameStopped: false);
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.CopyCount);
        Assert.Equal(0, result.HardLinkCount);
        var proxy = Path.Combine(_game.AddonsRoot, "_lm_451.vpk");
        Assert.Equal(bytes, File.ReadAllBytes(proxy));
        var staged = File.ReadAllBytes(_game.AddonListPath);
        if (replace)
        {
            File.Move(proxy, proxy + ".previous");
            File.WriteAllText(proxy, "not ours");
        }
        var undo = service.DisableAndRestore(_game, requireGameStopped: false);
        Assert.Equal(!replace, undo.Success);
        Assert.Equal(bytes, File.ReadAllBytes(Original));
        Assert.Equal(replace ? staged : initial, File.ReadAllBytes(_game.AddonListPath));
        if (replace) Assert.Equal("not ours", File.ReadAllText(proxy));
        else Assert.False(File.Exists(proxy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_steamworks_never_causes_cleanup_or_breaks_local_scanning(bool afterCloud)
    {
        var client = new BrokenSteam(afterCloud);
        var service = new SteamWorkshopUnsubscriber(client, workRoot: _root.FullName);
        var before = File.ReadAllBytes(_game.AddonListPath);
        var package = File.ReadAllBytes(Original);
        var ct = TestContext.Current.CancellationToken;
        var unsub = await service.UnsubscribeAndCleanAsync(_game, "451", requireGameStopped: false, ct: ct);
        Assert.False(unsub.Success);
        Assert.Equal(afterCloud, unsub.CloudConfirmed);
        Assert.Equal(afterCloud, unsub.DeferredLocalCleanup);
        Assert.Contains("Steamworks", unsub.Error);
        Assert.False(unsub.LocalFilesDeleted);
        Assert.Equal(before, File.ReadAllBytes(_game.AddonListPath));
        Assert.Equal(package, File.ReadAllBytes(Original));
        if (!afterCloud)
        {
            var sub = await service.SubscribeBatchAsync(["451"], requireGameStopped: false, ct: ct);
            Assert.False(sub.Success);
            Assert.Contains("Steamworks", sub.Error);
            Assert.Empty(sub.ConfirmedIds);
        }
        var scan = await new LibraryScanCoordinator().ScanAsync(Request, ct);
        Assert.False(scan.IsIndexReadOnly);
        Assert.True(Assert.Single(scan.Mods).Enabled);
    }

    private sealed class BrokenSteam(bool afterCloud) : ISteamUgcClient
    {
        public bool TryInit(uint appId, out string? error)
        {
            error = null;
            if (!afterCloud) throw new TypeInitializationException("SteamAPI", new BadImageFormatException());
            return true;
        }
        public ulong? GetCurrentUserSteamId64() => 76561197960265800UL;
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        public void PumpCallbacks() => throw new EntryPointNotFoundException();
        public uint GetItemState(ulong workshopId) => throw new InvalidOperationException();
        public void Shutdown() { }
    }

    [Fact]
    public async Task Entry_cache_write_uses_the_same_index_factory_as_discovery()
    {
        var redirected = Path.Combine(_root.FullName, "redirected.db");
        var scanner = new LibraryScanCoordinator { OpenIndex = _ => new IndexStore(redirected) };
        var scan = await scanner.ScanAsync(Request, TestContext.Current.CancellationToken);
        Assert.Equal(redirected, scan.DatabasePath);
        Assert.False(File.Exists(Catalog));
        using var store = new IndexStore(redirected);
        store.Initialize();
        Assert.NotNull(scan.MatchedInstallationId);
        Assert.Contains("workshop:451", store.LoadVpkEntryCache(scan.MatchedInstallationId.Value).Keys);
    }
}
