using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class SteamWorkshopUnsubscriberTests : IDisposable
{
    private const long SteamId64Base = 76561197960265728L;
    private static readonly AccountScope TestAccount = new() { SteamId64 = (SteamId64Base + 123456L).ToString(), Confidence = AccountConfidence.High, Evidence = "test" };

    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _vdfPath;
    private readonly string _vpkPath;
    private readonly string _jpgPath;

    public SteamWorkshopUnsubscriberTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-unsub-{Guid.NewGuid():N}");
        var steamRoot = Path.Combine(_root, "Steam");
        var gameData = Path.Combine(steamRoot, "steamapps", "common", "Left 4 Dead 2", "left4dead2");
        var ugcDir = Path.Combine(steamRoot, "userdata", "123456", "ugc");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        Directory.CreateDirectory(ugcDir);

        _vdfPath = Path.Combine(ugcDir, "550_subscriptions.vdf");
        _installation = new GameInstallation
        {
            SteamLibraryRoot = steamRoot,
            InstallRoot = Path.Combine(steamRoot, "steamapps", "common", "Left 4 Dead 2"),
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        _vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "555001.vpk");
        _jpgPath = Path.Combine(_installation.WorkshopAddonsRoot, "555001.jpg");
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\555001.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));
        File.WriteAllBytes(_vpkPath, Encoding.UTF8.GetBytes("FAKE-VPK"));
        File.WriteAllBytes(_jpgPath, Encoding.UTF8.GetBytes("FAKE-JPG"));
        File.WriteAllText(_vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t\t\"0\"\n\t\t{\n\t\t\t\"publishedfileid\"\t\"555001\"\n\t\t}\n\t}\n}\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed class FakeUgcClient : ISteamUgcClient
    {
        public bool InitOk { get; init; } = true;
        public bool UnsubOk { get; init; } = true;
        public ulong? LiveSteamId64 { get; init; }
        public Action? OnUnsubSuccess { get; init; }
        public uint StateAfterUnsub { get; init; } = 0;

        public bool TryInit(uint appId, out string? error)
        {
            error = InitOk ? null : "Steam 未运行";
            return InitOk;
        }

        public ulong? GetCurrentUserSteamId64() => LiveSteamId64;

        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct)
        {
            if (UnsubOk)
            {
                OnUnsubSuccess?.Invoke();
                return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
            }

            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = false, Error = "EResult=Fail" });
        }

        public uint GetItemState(ulong workshopId) => StateAfterUnsub;
        public void PumpCallbacks() { }
        public void Shutdown() { }
    }

    [Fact]
    public async Task Three_phase_confirmed_unsubscribe_deletes_local_files_and_disables_addonlist()
    {
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t}\n}\n"),
        };

        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(300),
            vdfSettleTimeout: TimeSpan.FromSeconds(2),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.True(res.Success, res.Error);
        Assert.True(res.CloudConfirmed);
        Assert.True(res.ItemStateCleared);
        Assert.True(res.VdfConfirmedClean);
        Assert.True(res.AddonListDisabled);
        Assert.True(res.LocalFilesDeleted);
        Assert.False(res.DeferredLocalCleanup);
        Assert.False(File.Exists(_vpkPath));
        Assert.False(File.Exists(_jpgPath));
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\555001.vpk")!.Enabled);
    }

    [Fact]
    public async Task Still_subscribed_memory_state_and_missing_vdf_never_deletes_local_vpk()
    {
        // 独立审查复现场景：云端返回 OK，但内存状态仍为 Subscribed(1)，且本地 VDF 缺失
        File.Delete(_vdfPath);
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var fake = new FakeUgcClient { StateAfterUnsub = 1 };

        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromMilliseconds(200),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.True(res.CloudConfirmed);
        Assert.False(res.ItemStateCleared);
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
        Assert.False(res.VdfConfirmedClean);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(res.DeferredLocalCleanup);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
    }

    [Fact]
    public async Task Other_account_vdf_is_rejected_and_preserves_local_files()
    {
        // 当前账号 123456 没有 VDF，但另一个账号 999999 有一个不含 555001 的 VDF —— 绝不能误读其他账号的 VDF！
        File.Delete(_vdfPath);
        var otherUgc = Path.Combine(_installation.SteamLibraryRoot, "userdata", "999999", "ugc");
        Directory.CreateDirectory(otherUgc);
        File.WriteAllText(Path.Combine(otherUgc, "550_subscriptions.vdf"), "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t}\n}\n");

        var fake = new FakeUgcClient();
        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromMilliseconds(250),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.True(res.CloudConfirmed);
        Assert.False(res.VdfConfirmedClean);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
    }

    [Fact]
    public async Task Corrupt_vdf_blocks_local_deletion()
    {
        File.WriteAllText(_vdfPath, "{{{{ NOT VALID VDF");
        var fake = new FakeUgcClient();
        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromMilliseconds(250),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.True(res.CloudConfirmed);
        Assert.False(res.VdfConfirmedClean);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
    }

    [Fact]
    public async Task Locked_addonlist_blocks_local_deletion_and_reports_reason()
    {
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t}\n}\n"),
        };

        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromSeconds(1),
            postVdfDelay: TimeSpan.Zero);

        using var lockStream = new FileStream(_installation.AddonListPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.True(res.CloudConfirmed);
        Assert.False(res.AddonListDisabled);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
    }

    [Fact]
    public async Task Delayed_vdf_flush_preserves_local_vpk_to_prevent_steam_redownload_race()
    {
        var fake = new FakeUgcClient { OnUnsubSuccess = null };

        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromMilliseconds(250),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.True(res.CloudConfirmed);
        Assert.False(res.VdfConfirmedClean);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(res.DeferredLocalCleanup);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
        // 与退订确认框的承诺一致，两项确认均完成前不得停用本地配置。
        Assert.False(res.AddonListDisabled);
        Assert.True(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\555001.vpk")!.Enabled);
    }

    [Fact]
    public async Task Cloud_failure_aborts_and_leaves_local_files_and_addonlist_untouched()
    {
        var fake = new FakeUgcClient { UnsubOk = false };
        var unsub = new SteamWorkshopUnsubscriber(ugcClient: fake, workRoot: _root, postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.False(res.CloudConfirmed);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
        Assert.True(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\555001.vpk")!.Enabled);
    }

    [Fact]
    public async Task Non_canonical_id_is_normalized_for_vdf_and_addonlist_gates()
    {
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t}\n}\n"),
        };
        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: fake,
            workRoot: _root,
            itemStateTimeout: TimeSpan.FromMilliseconds(200),
            vdfSettleTimeout: TimeSpan.FromMilliseconds(500),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "0555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);

        Assert.True(res.Success, res.Error);
        Assert.True(res.LocalFilesDeleted);
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\555001.vpk")!.Enabled);
    }

    [Fact]
    public async Task Cancel_after_steam_ack_preserves_config_and_reports_cloud_result()
    {
        using var cts = new CancellationTokenSource();
        var before = File.ReadAllBytes(_installation.AddonListPath);
        var fake = new FakeUgcClient { OnUnsubSuccess = cts.Cancel };
        var service = new SteamWorkshopUnsubscriber(ugcClient: fake, workRoot: _root);
        var result = await service.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot,
            TestAccount, requireGameStopped: false, ct: cts.Token);
        Assert.False(result.Success);
        Assert.True(result.CloudConfirmed);
        Assert.False(result.AddonListDisabled);
        Assert.True(result.DeferredLocalCleanup);
        Assert.True(File.Exists(_vpkPath));
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Theory]
    [InlineData("\"other\" { }")]
    [InlineData("\"UGC\" { \"subscriptions\" \"invalid\" }")]
    [InlineData("\"subscriptions\" { \"0\" { \"unexpected\" \"555001\" } }")]
    public async Task Ambiguous_subscription_document_never_counts_as_confirmed_removal(string text)
    {
        var before = File.ReadAllBytes(_installation.AddonListPath);
        var fake = new FakeUgcClient { OnUnsubSuccess = () => File.WriteAllText(_vdfPath, text) };
        var service = new SteamWorkshopUnsubscriber(ugcClient: fake, workRoot: _root,
            vdfSettleTimeout: TimeSpan.Zero, postVdfDelay: TimeSpan.Zero);
        var result = await service.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot,
            TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.True(result.CloudConfirmed);
        Assert.False(result.VdfConfirmedClean);
        Assert.True(File.Exists(_vpkPath));
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
    }
}
