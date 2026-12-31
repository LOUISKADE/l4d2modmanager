using System.Text;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class SubscriptionAndPrefetchTests : IDisposable
{
    private readonly string _root;

    public SubscriptionAndPrefetchTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-sub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Reads_550_subscriptions_vdf_and_extracts_all_workshop_ids()
    {
        var vdfPath = Path.Combine(_root, "550_subscriptions.vdf");
        const string content = """
            "subscriptions"
            {
            	"0"
            	{
            		"publishedfileid"		"3837103115"
            		"time_subscribed"		"1795587509"
            		"disabled_locally"		"0"
            	}
            	"1"
            	{
            		"publishedfileid"		"3737344944"
            		"time_subscribed"		"1795587522"
            		"disabled_locally"		"1"
            	}
            }
            """;
        File.WriteAllText(vdfPath, content, new UTF8Encoding(false));

        var snapshot = new SteamSubscriptionReader().ReadFromFile(vdfPath);

        Assert.True(snapshot.Found);
        Assert.Equal(2, snapshot.Items.Count);
        Assert.Equal("3837103115", snapshot.Items[0].WorkshopId);
        Assert.False(snapshot.Items[0].DisabledLocally);
        Assert.Equal("3737344944", snapshot.Items[1].WorkshopId);
        Assert.True(snapshot.Items[1].DisabledLocally);
    }

    [Fact]
    public void Prefetcher_only_allows_official_steam_cdn_hosts()
    {
        Assert.True(WorkshopPrefetcher.IsOfficialSteamCdnUrl("https://cdn.steamusercontent.com/ugc/123/ABC/"));
        Assert.True(WorkshopPrefetcher.IsOfficialSteamCdnUrl("https://images.steamusercontent.com/ugc/123/ABC/"));
        Assert.False(WorkshopPrefetcher.IsOfficialSteamCdnUrl("http://cdn.steamusercontent.com/ugc/123/ABC/"));
        Assert.False(WorkshopPrefetcher.IsOfficialSteamCdnUrl("https://evil.example.com/payload.vpk"));
        Assert.False(WorkshopPrefetcher.IsOfficialSteamCdnUrl("https://other.akamaihd.net/payload.vpk"));
        Assert.True(WorkshopPrefetcher.IsOfficialSteamCdnUrl("https://steamuserimages-a.akamaihd.net/ugc/123/image.jpg"));
        Assert.False(WorkshopPrefetcher.IsOfficialSteamCdnUrl("file:///C:/Windows/win.ini"));
    }
}
