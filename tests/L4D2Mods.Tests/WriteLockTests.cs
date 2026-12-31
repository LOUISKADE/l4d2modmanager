using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Indexing;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 单写入者策略（外部审查第二轮第 ③ 条「必须现在明确谁能写」）。
/// </summary>
public sealed class WriteLockTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;

    public WriteLockTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "catalog.db");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 极端情况下锁文件仍被占用；测试不因此失败
        }
    }

    private GameInstallation MakeInstallation() => new()
    {
        SteamLibraryRoot = _root,
        InstallRoot = _root,
        GameDataRoot = Path.Combine(_root, "left4dead2"),
        InstallDirectoryName = "Left 4 Dead 2",
        ManifestValid = true,
        IsUsable = true,
    };

    private static ModEntry MakeMod(string key, string name) => new()
    {
        StableKey = key,
        Source = ModSource.Workshop,
        WorkshopId = key.Split(':')[^1],
        DisplayName = name,
        Shape = ModPackageShape.SingleFile,
        Enabled = true,
        Members = Array.Empty<ModMember>(),
        Vpk = new VpkSummary { EntryCount = 1, DirectoryDigest = "D" },
    };

    [Fact]
    public void First_store_holds_lock_second_degrades_to_read_only()
    {
        var installation = MakeInstallation();

        var first = new IndexStore(_dbPath);
        try
        {
            first.Initialize();
            Assert.False(first.IsReadOnly);
            var id = first.EnsureInstallation(installation);
            first.Upsert(id, MakeMod("workshop:1", "写进去的"), "fp-1", first.AllocateEpoch());

            using (var second = new IndexStore(_dbPath))
            {
                Assert.True(second.IsReadOnly);
                second.Initialize();

                // 读照常
                var mods = second.Query(id);
                Assert.Equal("写进去的", Assert.Single(mods).DisplayName);

                // 写必须明确失败，而不是静默
                Assert.Throws<InvalidOperationException>(() => second.EnsureInstallation(installation));
                Assert.Throws<InvalidOperationException>(() => second.Upsert(id, MakeMod("workshop:2", "x"), "fp-2", 1));
                Assert.Throws<InvalidOperationException>(() => second.AllocateEpoch());
                Assert.Throws<InvalidOperationException>(() => second.Remove(id, new[] { "workshop:1" }, 1));
            }
        }
        finally
        {
            first.Dispose();
        }

        // 锁释放后，新进程可以接手写
        using var third = new IndexStore(_dbPath);
        third.Initialize();
        Assert.False(third.IsReadOnly);
    }

    [Fact]
    public void Require_write_access_throws_instead_of_degrading()
    {
        using var holder = new IndexStore(_dbPath);
        holder.Initialize();

        var ex = Assert.Throws<InvalidOperationException>(() => new IndexStore(_dbPath, requireWriteAccess: true));
        Assert.Contains("另一个进程正在写", ex.Message);
    }

    [Fact]
    public void Lock_exposes_holder_info_for_diagnostics()
    {
        using var holder = new IndexStore(_dbPath);
        holder.Initialize();

        Assert.False(holder.IsReadOnly);
        Assert.Contains("pid=", holder.WriteLockOwner);

        using var second = new IndexStore(_dbPath);
        Assert.True(second.IsReadOnly);
        Assert.Contains("pid=", second.WriteLockOwner);
    }

    [Fact]
    public void Read_only_store_can_query_without_migrating()
    {
        var installation = MakeInstallation();

        using (var writer = new IndexStore(_dbPath))
        {
            writer.Initialize();
            var id = writer.EnsureInstallation(installation);
            writer.Upsert(id, MakeMod("workshop:9", "只读可见"), "fp", writer.AllocateEpoch());
        }

        // 写者已退出，库已是当前 schema
        using var reader = new IndexStore(_dbPath);
        reader.Initialize();
        Assert.False(reader.IsReadOnly);
        Assert.Contains(reader.Query(reader.EnsureInstallation(installation)), m => m.DisplayName == "只读可见");
    }

    [Fact]
    public void Unavailable_parent_reports_lock_failure_without_throwing()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var unavailable = WriteLock.TryAcquire(Path.Combine(file, "test.db"), "blocked");
            Assert.False(unavailable.IsHeld);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Disposing_an_old_lock_twice_does_not_clear_its_successor()
    {
        var old = WriteLock.TryAcquire(_dbPath, "first");
        Assert.True(old.IsHeld);
        old.Dispose();
        using var next = WriteLock.TryAcquire(_dbPath, "second");
        Assert.True(next.IsHeld);
        old.Dispose();
        Assert.False(old.IsHeld);
        Assert.True(WriteLock.TryInspectHolder(_dbPath, out var owner));
        Assert.Equal(next.OwnerInfo, owner);
    }
}
