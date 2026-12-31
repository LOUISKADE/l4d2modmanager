using System.Globalization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class SteamSessionAccountTests
{
    // Inject both Windows observations. No real Steam client, user folders or registry are consulted.
    private const string Root = @"D:\Fixtures\Steam";
    private const string Client = @"D:\Fixtures\Steam\steam.exe";
    private const int Pid = 4711;
    private static AccountScope Active(int rawUser) =>
        SteamSessionAccount.Read(Root, () => (Pid, rawUser), pid => pid == Pid ? Client : null);

    [Theory]
    [InlineData(42, 42U)]
    [InlineData(int.MinValue, 2147483648U)]
    [InlineData(-1, uint.MaxValue)]
    public void Active_user_is_an_unsigned_dword_and_a_local_observation(int raw, uint expected)
    {
        var scope = SteamSessionAccount.Read(@"D:/Fixtures/STEAM/", () => (Pid, raw),
            pid => pid == Pid ? Client : null);
        Assert.True(scope.IsKnown);
        Assert.True(scope.IsActiveSession);
        Assert.Equal(AccountConfidence.Medium, scope.Confidence);
        Assert.Equal((76561197960265728UL + expected).ToString(CultureInfo.InvariantCulture), scope.SteamId64);
        Assert.True(scope.TryGetAccountId32(out var id));
        Assert.Equal(expected, id);
        Assert.DoesNotContain(scope.SteamId64!, scope.ToString());
        Assert.DoesNotContain(scope.SteamId64!, scope.Evidence);
    }

    [Theory]
    [InlineData(null, Pid, 42, Client)]
    [InlineData("Steam", Pid, 42, Client)]
    [InlineData(Root, 0, 42, Client)]
    [InlineData(Root, -1, 42, Client)]
    [InlineData(Root, Pid, 0, Client)]
    [InlineData(Root, Pid, 42, null)]
    [InlineData(Root, Pid, 42, "steam.exe")]
    [InlineData(Root, Pid, 42, @"D:\Fixtures\SteamOld\steam.exe")]
    [InlineData(Root, Pid, 42, @"D:\Fixtures\Steam\bin\steam.exe")]
    [InlineData(Root, Pid, 42, @"D:\Fixtures\Steam\steamwebhelper.exe")]
    public void Signed_out_missing_or_wrong_client_cannot_identify_a_user(string? root, int pid, int raw, string? image)
    {
        var account = SteamSessionAccount.Read(root, () => (pid, raw), _ => image);
        Assert.False(account.IsKnown);
        Assert.False(account.IsActiveSession);
        Assert.Null(account.SteamId64);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("logout")]
    [InlineData("restart")]
    [InlineData("missing")]
    [InlineData("access-denied")]
    [InlineData("exited")]
    public void Inconsistent_or_failed_observations_never_keep_the_previous_user(string change)
    {
        var count = 0;
        (int, int)? ReadKey()
        {
            if (count++ == 0) return (Pid, 1234567);
            return change switch
            {
                "switch" => (Pid, 2345678),
                "logout" => (Pid, 0),
                "restart" => (Pid + 1, 1234567),
                "access-denied" => throw new UnauthorizedAccessException("account 1234567"),
                _ => null,
            };
        }
        var scope = SteamSessionAccount.Read(Root, ReadKey, _ =>
            change == "exited" ? throw new ArgumentException("gone") : Client);
        Assert.Null(scope.SteamId64);
        Assert.False(scope.IsActiveSession);
        Assert.DoesNotContain("1234567", scope.Evidence);
    }

    [Fact]
    public void Two_paths_to_the_same_installation_can_verify_the_client_but_a_different_directory_cannot()
    {
        var root = Directory.CreateTempSubdirectory("session-alias-");
        try
        {
            var other = root.CreateSubdirectory("other");
            var client = Path.Combine(root.FullName, "steam.exe");
            File.WriteAllText(client, "fixture");
            var alias = @"\\?\" + root.FullName;
            Assert.True(SteamSessionAccount.Read(alias, () => (Pid, 42), _ => client).IsActiveSession);
            Assert.False(SteamSessionAccount.Read(other.FullName, () => (Pid, 42), _ => client).IsActiveSession);
            Assert.False(SteamSessionAccount.Read(alias, () => (Pid, 42), _ => Path.Combine(root.FullName, "other.exe")).IsActiveSession);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Drive_root_does_not_gain_a_second_separator_and_unreadable_image_is_conservatively_live()
    {
        var image = System.Environment.ProcessPath!;
        var self = GameProcessDetector.InspectPid(System.Environment.ProcessId, expectedInstallRoot: Path.GetPathRoot(image));
        Assert.NotNull(self);
        Assert.True(self.MatchesInstallRoot);
        var inaccessible = self with
        {
            ExecutablePath = null, MatchesInstallRoot = false, Liveness = GameProcessLiveness.AccessDeniedFallbackAlive,
        };
        var snapshot = new GameProcessProbeResult { Processes = [inaccessible], SnapshotComplete = true };
        Assert.True(snapshot.MayBeRunningAtExpectedRoot);
        Assert.False(snapshot.IsConfirmedStopped);
        Assert.False(inaccessible.MatchesInstallRoot);
        Assert.False((snapshot with { Processes = [self with { MatchesInstallRoot = false }] }).MayBeRunningAtExpectedRoot);
    }

    [Fact]
    public void New_client_wins_over_last_owner_and_history_never_substitutes_for_a_session()
    {
        var previous = Active(31567);
        var current = Active(54321);
        var diagnostics = new List<string>();
        var detected = GameProbe.ResolveAccount(Root, previous.SteamId64, diagnostics, _ => current);
        Assert.Same(current, detected);
        Assert.DoesNotContain(previous.SteamId64!, Assert.Single(diagnostics));
        Assert.DoesNotContain(current.SteamId64!, Assert.Single(diagnostics));
        var history = previous with { IsActiveSession = false };
        Assert.True(history.IsKnown);
        Assert.False(history.IsActiveSession);
        Assert.Null(GameProbe.ResolveAccount(Root, previous.SteamId64, diagnostics, _ => history).SteamId64);
        Assert.Null(GameProbe.ResolveAccount(Root, previous.SteamId64, diagnostics, _ => AccountScope.Unknown("out")).SteamId64);
        Assert.True((history with { Confidence = AccountConfidence.High }).IsActiveSession);
    }

    [Theory]
    [InlineData("76561197960265728")]
    [InlineData("76561202255233024")]
    [InlineData("076561197960265729")]
    [InlineData("+76561197960265729")]
    [InlineData("7656119796026572a")]
    public void Invalid_individual_ids_cannot_select_userdata(string value)
    {
        var account = new AccountScope { SteamId64 = value, Confidence = AccountConfidence.High };
        Assert.False(account.IsKnown);
        Assert.False(account.IsActiveSession);
        Assert.False(account.TryGetAccountId32(out _));
    }

    [Fact]
    public void Newly_signed_in_user_never_borrows_a_previous_users_single_cache()
    {
        var root = Directory.CreateTempSubdirectory("steam-account-fixture-");
        try
        {
            void Cache(string user, string item)
            {
                var dir = root.CreateSubdirectory(Path.Combine("userdata", user, "ugc"));
                File.WriteAllText(Path.Combine(dir.FullName, "550_subscriptions.vdf"),
                    "\"subscriptions\" { \"0\" { \"publishedfileid\" \"" + item + "\" } }");
            }
            Cache("41", "111");
            var active = Active(int.MinValue);
            var reader = new SteamSubscriptionReader();
            Assert.True(reader.Read(root.FullName).Found);
            Assert.False(reader.Read(root.FullName, AccountScope.Unknown("out")).Found);
            Assert.False(reader.Read(root.FullName, active).Found);
            Assert.Null(SteamSubscriptionReader.ResolveSubscriptionsVdfPath(root.FullName, active));
            var missing = reader.ReadForExactAccount(root.FullName, active);
            Assert.False(missing.Found);
            Assert.DoesNotContain("2147483648", missing.Problem!);
            Cache("2147483648", "222");
            Assert.Equal("222", Assert.Single(reader.ReadForExactAccount(root.FullName, active).Items).WorkshopId);
            Assert.Equal("111", Assert.Single(reader.ReadForExactAccount(root.FullName, Active(41)).Items).WorkshopId);
            Assert.False(reader.Read(root.FullName).Found);
        }
        finally { root.Delete(recursive: true); }
    }
}
