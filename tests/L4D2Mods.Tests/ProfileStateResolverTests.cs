using L4D2Mods.Infrastructure.Profiles;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ProfileStateResolverTests
{
    private static readonly Dictionary<string, bool> ProfileStates = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"workshop\111.vpk"] = true,
        [@"workshop\222.vpk"] = false,
    };

    [Fact]
    public void New_mod_not_in_profile_defaults_to_disabled()
    {
        var normalized = ProfileStateResolver.NormalizeStates(ProfileStates);

        Assert.True(ProfileStateResolver.ResolveDesired(normalized, @"workshop\111.vpk"));
        Assert.False(ProfileStateResolver.ResolveDesired(normalized, @"workshop\222.vpk"));
        Assert.False(ProfileStateResolver.ResolveDesired(normalized, @"local\new-after-profile.vpk"));
    }

    [Fact]
    public void CountDifferences_includes_enabled_mod_missing_from_profile()
    {
        var mods = new (string? AddonListKey, bool DiskEnabled)[]
        {
            (@"workshop\111.vpk", true),
            (@"workshop\222.vpk", false),
            (@"workshop\999.vpk", true),
        };

        var diff = ProfileStateResolver.CountDifferences(mods, ProfileStates);

        Assert.Equal(1, diff);
    }

    [Fact]
    public void Apply_plan_disables_unmentioned_mods_and_normalizes_paths()
    {
        var normalized = ProfileStateResolver.NormalizeStates(new Dictionary<string, bool>
        {
            [@"WORKSHOP\111.VPK"] = true,
        });

        Assert.True(ProfileStateResolver.ResolveDesired(normalized, "workshop/111.vpk"));
        Assert.False(ProfileStateResolver.ResolveDesired(normalized, "workshop/333.vpk"));
    }

    [Fact]
    public void Missing_count_respects_proxy_and_only_enabled_unique_keys()
    {
        Assert.Equal(1, ProfileStateResolver.CountMissingEnabled(["_lm_111.vpk"], new Dictionary<string, bool>
        {
            ["workshop/111.vpk"] = true, ["workshop/222.vpk"] = true, ["_lm_222.vpk"] = true, ["off.vpk"] = false,
        }));
    }

    [Theory]
    [InlineData("[{\"Id\":\"1\",\"Name\":\"A\",\"States\":null}]")]
    [InlineData("[{\"Id\":\"1\",\"Name\":\"A\"},{\"Id\":\"1\",\"Name\":\"B\"}]")]
    public void Unusable_profile_uses_valid_backup(string bad)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-profile-");
        try
        {
            var path = Path.Combine(root.FullName, "profiles.json");
            File.WriteAllText(path, bad);
            File.WriteAllText(path + ".bak", "[{\"id\":\"kept\",\"name\":\"Good\"}]");
            var result = new ProfileStore(path).LoadAllWithStatus();
            Assert.True(result.IsRecovered);
            Assert.Equal("kept", Assert.Single(result.Value!).Id);
        }
        finally { root.Delete(true); }
    }
}
