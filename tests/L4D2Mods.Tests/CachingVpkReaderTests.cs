using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class CachingVpkReaderTests
{
    private sealed class CountingReader : IVpkReader
    {
        public int DetailCalls;
        public int ListCalls;
        public int ReadCalls;
        public int FailuresRemaining;

        public VpkSummary Read(string vpkPath, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return new VpkSummary { EntryCount = 1 };
        }

        public IReadOnlyList<string> ListEntries(string vpkPath, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return new[] { "materials/a.vtf" };
        }

        public IReadOnlyList<VpkEntryRef> ListEntryDetails(string vpkPath, CancellationToken cancellationToken = default)
        {
            DetailCalls++;
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("transient read failure");
            }

            return new[]
            {
                new VpkEntryRef { Path = "materials/a.vtf", Crc32 = 1, Length = 2 },
            };
        }
    }

    [Fact]
    public void Details_are_read_once_and_list_entries_reuses_the_same_cache()
    {
        var inner = new CountingReader();
        var reader = new CachingVpkReader(inner);

        var a = reader.ListEntryDetails("C:\\mods\\a.vpk", cancellationToken: TestContext.Current.CancellationToken);
        var b = reader.ListEntryDetails("c:\\MODS\\A.VPK", cancellationToken: TestContext.Current.CancellationToken);
        var names = reader.ListEntries("C:\\mods\\a.vpk", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(a, b);
        Assert.Equal(1, inner.DetailCalls);
        Assert.Equal(0, inner.ListCalls);
        Assert.Equal(new[] { "materials/a.vtf" }, names);
        reader.ListEntryDetails("C:\\mods\\b.vpk", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, inner.DetailCalls);
    }

    [Fact]
    public void Failed_reads_are_not_cached()
    {
        var inner = new CountingReader { FailuresRemaining = 1 };
        var reader = new CachingVpkReader(inner);

        Assert.Throws<IOException>(() => reader.ListEntryDetails("C:\\mods\\bad.vpk", cancellationToken: TestContext.Current.CancellationToken));
        var loaded = reader.ListEntryDetails("C:\\mods\\bad.vpk", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(loaded);
        Assert.Equal(2, inner.DetailCalls);
    }

    [Fact]
    public void Cache_hits_honor_cancellation()
    {
        var inner = new CountingReader();
        var reader = new CachingVpkReader(inner);
        reader.ListEntryDetails("cached.vpk", TestContext.Current.CancellationToken);
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => reader.ListEntryDetails("cached.vpk", source.Token));
        Assert.Equal(1, inner.DetailCalls);
    }
}
