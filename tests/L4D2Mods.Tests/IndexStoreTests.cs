using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Indexing;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class IndexStoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public IndexStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-idx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "catalog.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static GameInstallation MakeInstallation(string root) => new()
    {
        SteamLibraryRoot = root,
        InstallRoot = root,
        GameDataRoot = Path.Combine(root, "left4dead2"),
        InstallDirectoryName = "Left 4 Dead 2",
        ManifestValid = true,
        IsUsable = true,
    };

    private static ModEntry MakeMod(string key, string name, bool? enabled, long bytes = 1024, string? problem = null)
    {
        var isLocal = key.StartsWith("local:", StringComparison.Ordinal);
        return new ModEntry
        {
            StableKey = key,
            Source = isLocal ? ModSource.Local : ModSource.Workshop,
            WorkshopId = isLocal ? null : key["workshop:".Length..],
            DisplayName = name,
            AddonListKey = $"workshop\\{key.Split(':')[^1]}.vpk",
            Shape = ModPackageShape.SingleFile,
            Enabled = enabled,
            Problem = problem,
            Members = new[]
            {
                new ModMember
                {
                    AbsolutePath = Path.Combine("C:", "x", name + ".vpk"),
                    RelativeName = name + ".vpk",
                    Role = "vpk",
                    Bytes = bytes,
                    LastWriteUtc = DateTimeOffset.UnixEpoch,
                },
            },
            Vpk = new VpkSummary { EntryCount = 7, HasMissions = true },
        };
    }

    [Fact]
    public void Initialize_sets_schema_version_and_is_idempotent()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        store.Initialize();

        Assert.True(File.Exists(_dbPath));
        var installations = store.ListInstallations();
        Assert.Empty(installations);
    }

    [Fact]
    public void EnsureInstallation_is_stable_across_calls()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installation = MakeInstallation(_root);

        var first = store.EnsureInstallation(installation);
        var second = store.EnsureInstallation(installation);

        Assert.Equal(first, second);
        Assert.Single(store.ListInstallations());
    }

    [Fact]
    public void Upsert_then_query_roundtrips_all_fields()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));

        store.Upsert(installId, MakeMod("workshop:111", "示例包", true, 4096), "fp-1");

        var mods = store.Query(installId);
        var mod = Assert.Single(mods);

        Assert.Equal("workshop:111", mod.StableKey);
        Assert.Equal("示例包", mod.DisplayName);
        Assert.Equal(ModSource.Workshop, mod.Source);
        Assert.True(mod.Enabled);
        Assert.Equal(7, mod.EntryCount);
        Assert.True(mod.HasMissions);
        Assert.Equal(4096, mod.TotalBytes);
        Assert.Equal("fp-1", mod.StatFingerprint);
        Assert.Single(mod.Members);
    }

    [Fact]
    public void Upsert_twice_replaces_members_instead_of_duplicating()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));

        // 同一行的两次更新必须用递增代数；同代重写会被严格 > 拒绝（见 IndexingRegressionTests）
        store.Upsert(installId, MakeMod("workshop:222", "包", true), "fp-1", store.AllocateEpoch());
        store.Upsert(installId, MakeMod("workshop:222", "包改名", false), "fp-2", store.AllocateEpoch());

        var mod = Assert.Single(store.Query(installId));
        Assert.Equal("包改名", mod.DisplayName);
        Assert.False(mod.Enabled);
        Assert.Single(mod.Members);
        Assert.Equal("fp-2", mod.StatFingerprint);
    }

    [Fact]
    public void UpdateEnabled_touches_only_the_flag()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));
        store.Upsert(installId, MakeMod("workshop:333", "包", true), "fp-1");

        store.UpdateEnabled(installId, "workshop:333", false);

        var mod = Assert.Single(store.Query(installId));
        Assert.False(mod.Enabled);
        Assert.Equal("fp-1", mod.StatFingerprint);
        Assert.Equal("包", mod.DisplayName);
    }

    [Fact]
    public void Remove_deletes_mod_and_its_members()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));
        store.Upsert(installId, MakeMod("workshop:444", "留", true), "fp-1");
        store.Upsert(installId, MakeMod("workshop:555", "删", true), "fp-2");

        var removed = store.Remove(installId, new[] { "workshop:555" });

        Assert.Equal(1, removed);
        var mod = Assert.Single(store.Query(installId));
        Assert.Equal("workshop:444", mod.StableKey);
    }

    [Fact]
    public void Summarize_counts_by_source_and_state()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));

        store.Upsert(installId, MakeMod("workshop:1", "a", true, 100), "f1");
        store.Upsert(installId, MakeMod("workshop:2", "b", false, 200), "f2");
        store.Upsert(installId, MakeMod("workshop:3", "c", null, 300), "f3");

        store.Upsert(installId, MakeMod("workshop:4", "d", true, 400, problem: "坏了"), "f4");

        var summary = store.Summarize(installId);

        Assert.Equal(4, summary.Total);
        Assert.Equal(4, summary.Workshop);
        Assert.Equal(0, summary.Local);
        Assert.Equal(2, summary.Enabled);
        Assert.Equal(1, summary.Unlisted);
        Assert.Equal(1, summary.Broken);
        Assert.Equal(1000, summary.TotalBytes);
        Assert.NotNull(summary.LastIndexedUtc);
    }

    [Fact]
    public void Query_filters_by_text_source_and_enabled()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));

        store.Upsert(installId, MakeMod("workshop:11", "Urban Flight", true), "f1");
        store.Upsert(installId, MakeMod("workshop:12", "Sakura bullets", false), "f2");
        store.Upsert(installId, MakeMod("local:13", "Urban Local", true), "f3");

        Assert.Single(store.Query(installId, filter: "Sakura"));
        Assert.Equal(2, store.Query(installId, filter: "Urban").Count);
        Assert.Equal(2, store.Query(installId, source: ModSource.Workshop).Count);
        Assert.Single(store.Query(installId, source: ModSource.Local));
        Assert.Equal(2, store.Query(installId, enabled: true).Count);
        Assert.Single(store.Query(installId, enabled: false));
    }

    [Fact]
    public void Query_sorts_enabled_first_then_name()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));

        store.Upsert(installId, MakeMod("workshop:21", "Zeta", false), "f1");
        store.Upsert(installId, MakeMod("workshop:22", "Alpha", true), "f2");
        store.Upsert(installId, MakeMod("workshop:23", "Beta", true), "f3");

        var ordered = store.Query(installId).Select(m => m.DisplayName).ToArray();

        Assert.Equal(new[] { "Alpha", "Beta", "Zeta" }, ordered);
    }

    [Fact]
    public void LoadFingerprints_returns_fingerprint_and_enabled_only()
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var installId = store.EnsureInstallation(MakeInstallation(_root));
        store.Upsert(installId, MakeMod("workshop:31", "a", true), "fp-a");
        store.Upsert(installId, MakeMod("workshop:32", "b", null), "fp-b");

        var known = store.LoadFingerprints(installId);

        Assert.Equal(2, known.Count);
        Assert.Equal("fp-a", known["workshop:31"].Fingerprint);
        Assert.True(known["workshop:31"].Enabled);
        Assert.Null(known["workshop:32"].Enabled);
    }

    [Fact]
    public void ReadOnly_store_on_uninitialized_or_missing_db_does_not_throw_or_create_db()
    {
        var uninitDb = Path.Combine(_root, "uninit.db");
        using (var holder = new IndexStore(uninitDb))
        {
            // holder has NOT called Initialize() yet -> user_version == 0
            using var reader = new IndexStore(uninitDb);
            Assert.True(reader.IsReadOnly);
            reader.Initialize();
            Assert.False(reader.HasSchema);
            Assert.Null(reader.TryFindInstallationId(_root));
            Assert.Empty(reader.ListInstallations());
            Assert.Empty(reader.Query(1));
            Assert.Throws<InvalidOperationException>(() => reader.EnsureInstallation(MakeInstallation(_root)));
        }

        var missingDb = Path.Combine(_root, "missing.db");
        using (var lockOnly = WriteLock.TryAcquire(missingDb, "other-writer"))
        {
            Assert.True(lockOnly.IsHeld);
            using var reader = new IndexStore(missingDb);
            Assert.True(reader.IsReadOnly);
            Assert.False(File.Exists(missingDb));
            reader.Initialize();
            Assert.False(reader.HasSchema);
            Assert.Null(reader.TryFindInstallationId(_root));
            Assert.Empty(reader.ListInstallations());
            Assert.Empty(reader.Query(1));
            Assert.False(File.Exists(missingDb));
            Assert.Throws<InvalidOperationException>(() => reader.EnsureInstallation(MakeInstallation(_root)));
        }
    }

    [Fact]
    public void TryFindInstallationId_in_readonly_mode_resolves_exact_B_not_first_A_with_zero_writes()
    {
        var rootA = Path.Combine(_root, "SteamA", "Left 4 Dead 2");
        var rootB = Path.Combine(_root, "SteamB", "Left 4 Dead 2");
        var rootC = Path.Combine(_root, "SteamC", "Left 4 Dead 2");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(rootC);

        var installA = MakeInstallation(rootA);
        var installB = MakeInstallation(rootB);

        using var writer = new IndexStore(_dbPath);
        writer.Initialize();

        // 先写 B、后写 A，确保 ListInstallations() 排序中 A 在首位（复现旧版 existing[0].Id 串读 A 的缺陷）
        var idB = writer.EnsureInstallation(installB);
        writer.Upsert(idB, MakeMod("workshop:b201", "InstallB-Weapon", true), "fp-b1", writer.AllocateEpoch());
        writer.Upsert(idB, MakeMod("local:b_only", "InstallB-Local", false), "fp-b2", writer.AllocateEpoch());

        Thread.Sleep(20);

        var idA = writer.EnsureInstallation(installA);
        writer.Upsert(idA, MakeMod("workshop:a101", "InstallA-Campaign", true), "fp-a1", writer.AllocateEpoch());

        Assert.NotEqual(idA, idB);
        var beforeInstallations = writer.ListInstallations();
        Assert.Equal(2, beforeInstallations.Count);
        Assert.Equal(idA, beforeInstallations[0].Id);

        // 写实例保持持锁；第二个只读实例打开查询 B
        using var reader = new IndexStore(_dbPath);
        Assert.True(reader.IsReadOnly);
        reader.Initialize();
        Assert.True(reader.HasSchema);

        var foundB = reader.TryFindInstallationId(rootB);
        Assert.Equal(idB, foundB);
        Assert.Equal(idB, reader.TryFindInstallationId(installB));

        var modsB = reader.Query(foundB!.Value);
        Assert.Equal(2, modsB.Count);
        Assert.All(modsB, m => Assert.StartsWith("InstallB-", m.DisplayName, StringComparison.Ordinal));
        Assert.DoesNotContain(modsB, m => m.StableKey == "workshop:a101");

        // 查 A 同样精确命中 A
        var foundA = reader.TryFindInstallationId(rootA);
        Assert.Equal(idA, foundA);
        var modA = Assert.Single(reader.Query(foundA!.Value));
        Assert.Equal("workshop:a101", modA.StableKey);

        // 查未入库的 C 返回 null，且绝不新增安装记录
        Assert.Null(reader.TryFindInstallationId(rootC));
        Assert.Throws<InvalidOperationException>(() => reader.EnsureInstallation(MakeInstallation(rootC)));

        var afterInstallations = reader.ListInstallations();
        Assert.Equal(beforeInstallations, afterInstallations);
    }

    [Fact]
    public void TryFindInstallationId_normalizes_case_and_separators_and_rejects_prefix_match()
    {
        var baseDir = Path.Combine(_root, "Games");
        var rootB = Path.Combine(baseDir, "L4D2");
        Directory.CreateDirectory(rootB);

        using var writer = new IndexStore(_dbPath);
        writer.Initialize();
        var idB = writer.EnsureInstallation(MakeInstallation(rootB));

        using var reader = new IndexStore(_dbPath);
        Assert.True(reader.IsReadOnly);
        reader.Initialize();

        // 大小写、斜杠、尾部分隔符、相对段归一化均命中
        Assert.Equal(idB, reader.TryFindInstallationId(rootB.ToLowerInvariant()));
        Assert.Equal(idB, reader.TryFindInstallationId(rootB.ToUpperInvariant() + Path.DirectorySeparatorChar));
        Assert.Equal(idB, reader.TryFindInstallationId(rootB.Replace('\\', '/') + "/"));
        Assert.Equal(idB, reader.TryFindInstallationId(Path.Combine(baseDir, "sub", "..", "L4D2") + "\\"));

        // 严格禁止前缀/子路径/父路径误匹配
        Assert.Null(reader.TryFindInstallationId(rootB + "_Alt"));
        Assert.Null(reader.TryFindInstallationId(Path.Combine(rootB, "left4dead2")));
        Assert.Null(reader.TryFindInstallationId(baseDir));
        Assert.Null(reader.TryFindInstallationId((string?)null));
        Assert.Null(reader.TryFindInstallationId("   "));

        Assert.Single(reader.ListInstallations());
    }

    [Fact]
    public void TryFindInstallationId_on_initialized_empty_database_returns_null_without_writing()
    {
        var rootA = Path.Combine(_root, "EmptyCheck");
        using var writer = new IndexStore(_dbPath);
        writer.Initialize();

        Assert.Null(writer.TryFindInstallationId(rootA));
        Assert.Empty(writer.ListInstallations());

        using var reader = new IndexStore(_dbPath);
        Assert.True(reader.IsReadOnly);
        reader.Initialize();
        Assert.True(reader.HasSchema);
        Assert.Null(reader.TryFindInstallationId(rootA));
        Assert.Empty(reader.ListInstallations());
    }

    [Theory]
    [InlineData("%", "local:101")]
    [InlineData("_", "local:102")]
    [InlineData(@"A\B", "local:103")]
    [InlineData(@"a\_%", "local:104")]
    public void Audit5_index_query_treats_user_input_as_literal_text(string search, string expected)
    {
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var id = store.EnsureInstallation(MakeInstallation(_root));
        store.Upsert(id, MakeMod("local:101", "50% grey", true), "x");
        store.Upsert(id, MakeMod("local:102", "Normal_Map", true), "y");
        store.Upsert(id, MakeMod("local:103", @"A\B", true), "z");
        store.Upsert(id, MakeMod("local:105", "NormalXMap", true), "v");
        if (search.Length > 3) store.Upsert(id, MakeMod("local:104", @"A\_%", true), "m");
        Assert.Equal(expected, Assert.Single(store.Query(id, filter: search)).StableKey);
    }
}
