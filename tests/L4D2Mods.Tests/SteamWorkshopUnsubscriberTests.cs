using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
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
        public ulong? LiveSteamId64 { get; set; } = (ulong)(SteamId64Base + 123456L);
        public bool ThrowOnState { get; init; }
        public int CloudCalls { get; private set; }
        public int ShutdownCalls { get; private set; }
        public List<ulong> Sent { get; } = [];
        public Action? OnSubscribed { get; set; }
        public Task<UnsubscribeCallOutcome> SubscribeAndAwaitAsync(ulong id, TimeSpan timeout, CancellationToken ct)
        {
            Sent.Add(id);
            OnSubscribed?.Invoke();
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        }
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
            CloudCalls++;
            if (UnsubOk)
            {
                OnUnsubSuccess?.Invoke();
                return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
            }

            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = false, Error = "EResult=Fail" });
        }

        public uint GetItemState(ulong workshopId) => ThrowOnState ? throw new IOException("state unavailable") : StateAfterUnsub;
        public void PumpCallbacks() { }
        public void Shutdown() => ShutdownCalls++;
    }

    private Task<WorkshopUnsubscribeResult> UnsubscribeAsync(FakeUgcClient fake) =>
        new SteamWorkshopUnsubscriber(fake, workRoot: _root, postVdfDelay: TimeSpan.Zero)
            .UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount,
                requireGameStopped: false, ct: TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("555001_001.vpk", false, true)]
    [InlineData("555001_001.vpk", true, false)]
    [InlineData("555002.vpk", true, true)]
    public async Task Only_the_scanned_workshop_target_is_cleaned_even_on_retry(
        string siblingName, bool primaryEnabled, bool siblingEnabled)
    {
        var sibling = Path.Combine(_installation.WorkshopAddonsRoot, siblingName);
        VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["a.txt"] = "target"u8.ToArray() });
        VpkPatchWriter.WriteVpk1(sibling, new Dictionary<string, byte[]> { ["b.txt"] = "other"u8.ToArray() });
        var expected = File.ReadAllBytes(sibling);
        File.WriteAllText(_installation.AddonListPath,
            $"\"AddonList\"\n{{\n\"workshop\\555001.vpk\" \"{(primaryEnabled ? 1 : 0)}\"\n" +
            $"\"workshop\\{siblingName}\" \"{(siblingEnabled ? 1 : 0)}\"\n}}\n");
        var scanner = new ModScanner();
        var ct = TestContext.Current.CancellationToken;
        var mods = scanner.Scan(_installation, ct).Mods;
        var other = Assert.Single(mods, m => m.WorkshopId != "555001");
        Assert.Equal(ModPackageShape.SingleFile, other.Shape);
        if (siblingName.Contains('_'))
        {
            Assert.Null(other.WorkshopId);
            Assert.StartsWith("local:", other.StableKey);
        }

        var fake = new FakeUgcClient { OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"subscriptions\" { }") };
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var result = await UnsubscribeAsync(fake);
            Assert.True(result.Success, result.Error);
            Assert.Equal(attempt, fake.CloudCalls);
            Assert.Equal(attempt == 1, result.LocalFilesDeleted);
            Assert.False(File.Exists(_vpkPath));
            Assert.False(File.Exists(_jpgPath));
            Assert.Equal(expected, File.ReadAllBytes(sibling));
            var remaining = Assert.Single(scanner.Scan(_installation, ct).Mods);
            Assert.Equal(other.StableKey, remaining.StableKey);
            Assert.Equal(siblingEnabled, remaining.Enabled);
            Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\555001.vpk")!.Enabled);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("valid")]
    [InlineData("gone-after-cloud")]
    public async Task Only_confirmed_split_members_can_be_removed(string indexState)
    {
        var root = _installation.WorkshopAddonsRoot;
        var index = Path.Combine(root, "555001_dir.vpk");
        var zero = Path.Combine(root, "555001_000.vpk");
        var one = Path.Combine(root, "555001_001.vpk");
        var extra = Path.Combine(root, "555001_002.vpk");
        SplitVpkFixture.Write(index);
        if (indexState == "missing") File.Delete(index);
        if (indexState == "invalid") File.WriteAllText(index, "invalid index");
        VpkPatchWriter.WriteVpk1(one, new Dictionary<string, byte[]> { ["b.txt"] = "independent"u8.ToArray() });
        var independent = File.ReadAllBytes(one);
        File.WriteAllText(extra, "unreferenced");
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () =>
            {
                File.WriteAllText(_vdfPath, "\"subscriptions\" { }");
                if (indexState == "gone-after-cloud") File.Delete(index);
            },
        };

        var result = await UnsubscribeAsync(fake);
        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(_vpkPath));
        Assert.Equal(indexState != "valid", File.Exists(zero));
        Assert.Equal(independent, File.ReadAllBytes(one));
        Assert.Equal("unreferenced", File.ReadAllText(extra));
        Assert.Contains("保留", result.LocalCleanupStatus);
    }

    [Fact]
    public async Task Changed_volume_defers_cleanup_then_retry_preserves_the_new_standalone_package()
    {
        var root = _installation.WorkshopAddonsRoot;
        var index = Path.Combine(root, "555001_dir.vpk");
        var volume = Path.Combine(root, "555001_001.vpk");
        SplitVpkFixture.Write(index);
        var before = File.ReadAllBytes(_installation.AddonListPath);
        var replace = true;
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () =>
            {
                File.WriteAllText(_vdfPath, "\"subscriptions\" { }");
                if (replace)
                    VpkPatchWriter.WriteVpk1(volume, new Dictionary<string, byte[]> { ["c.txt"] = "new"u8.ToArray() });
                replace = false;
            },
        };

        var failed = await UnsubscribeAsync(fake);
        Assert.True(failed.CloudConfirmed);
        Assert.True(failed.DeferredLocalCleanup);
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(index));
        var replacement = File.ReadAllBytes(volume);
        var retry = await UnsubscribeAsync(fake);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(2, fake.CloudCalls);
        Assert.False(File.Exists(_vpkPath));
        Assert.False(File.Exists(index));
        Assert.Equal(replacement, File.ReadAllBytes(volume));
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
        Assert.False(res.CloudConfirmed);
        Assert.Equal(0, fake.CloudCalls);
        Assert.False(res.AddonListDisabled);
        Assert.False(res.LocalFilesDeleted);
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("stale")]
    [InlineData("staged")]
    public async Task Unsubscribe_requires_a_current_readable_list_without_an_active_proxy(string mode)
    {
        var game = _installation;
        var fake = new FakeUgcClient();
        if (mode == "staged")
        {
            VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["materials/a.vmt"] = "test"u8.ToArray() });
            Assert.True(new LocalStagingService(_root).EnableAndSync(game, false).Success);
        }
        else if (mode == "stale") game = game.WithSessionCheck(() => false);
        else File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"invalid\" \"2\"\n}\n");

        var before = File.ReadAllBytes(game.AddonListPath);
        var result = await new SteamWorkshopUnsubscriber(fake, workRoot: _root)
            .UnsubscribeAndCleanAsync(game, "555001", game.SteamLibraryRoot, TestAccount,
                requireGameStopped: false, ct: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.False(result.CloudConfirmed);
        Assert.Equal(0, fake.CloudCalls);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        Assert.True(File.Exists(_vpkPath));
        if (mode == "staged")
        {
            Assert.Contains("接管", result.Error);
            Assert.True(File.Exists(Path.Combine(game.AddonsRoot, "_lm_555001.vpk")));
            Assert.True(new LocalStagingService(_root).DisableAndRestore(game, false).Success);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_proxy_protects_original_until_owner_restores_then_unsubscribe_can_retry(bool otherWorkspace)
    {
        var ct = TestContext.Current.CancellationToken;
        const string proxy = "_lm_555001.vpk";
        var proxyPath = Path.Combine(_installation.AddonsRoot, proxy);
        VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["materials/a.vmt"] = "test"u8.ToArray() });
        var original = File.ReadAllBytes(_vpkPath);
        var owner = new LocalStagingService(_root);
        Assert.True(owner.EnableAndSync(_installation, false).Success);
        var doc = new AddonListReader().Read(_installation.AddonListPath);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { [proxy] = false });
        Assert.True(new AddonListApplier(_root).Apply(_installation, edit, false, ct).Success);
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(proxy)!.Enabled);
        var before = File.ReadAllBytes(_installation.AddonListPath);

        var fake = new FakeUgcClient { OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"UGC\" { \"subscriptions\" { } }") };
        var unsub = new SteamWorkshopUnsubscriber(fake, workRoot: otherWorkspace ? Path.Combine(_root, "B") : _root,
            postVdfDelay: TimeSpan.Zero);
        Task<WorkshopUnsubscribeResult> Run() =>
            unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, false, ct);

        var refused = await Run();
        Assert.False(refused.Success);
        Assert.Contains("接管", refused.Error);
        Assert.Equal(0, fake.CloudCalls);
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Equal(original, File.ReadAllBytes(_vpkPath));
        Assert.True(File.Exists(proxyPath));

        var restored = owner.DisableAndRestore(_installation, false);
        Assert.True(restored.Success, restored.Error);
        Assert.False(File.Exists(proxyPath));
        var retry = await Run();
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(1, fake.CloudCalls);
        Assert.False(File.Exists(_vpkPath));
    }

    [Fact]
    public async Task Unsubscribe_protects_staging_across_workspaces_and_releases_on_failure()
    {
        VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["materials/a.vmt"] = "test"u8.ToArray() });
        var other = new LocalStagingService(Path.Combine(_root, "B"));
        LocalStagingOperationResult? concurrent = null;
        var fake = new FakeUgcClient
        {
            OnUnsubSuccess = () => concurrent = other.EnableAndSync(_installation, false),
            ThrowOnState = true
        };
        var result = await new SteamWorkshopUnsubscriber(fake, workRoot: _root)
            .UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount,
                false, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.True(result.CloudConfirmed);
        Assert.NotNull(concurrent);
        Assert.False(concurrent.Success);
        Assert.Contains("正在进行", concurrent.Error);
        Assert.True(other.EnableAndSync(_installation, false).Success);
        Assert.True(other.DisableAndRestore(_installation, false).Success);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_missing_or_different_live_session_before_unsubscribe(bool switched)
    {
        var fake = new FakeUgcClient { LiveSteamId64 = switched ? (ulong)SteamId64Base + 99999UL : null };
        var service = new SteamWorkshopUnsubscriber(fake, workRoot: _root, vdfSettleTimeout: TimeSpan.Zero);
        var result = await service.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot,
            TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.Equal(0, fake.CloudCalls);
        Assert.Equal(1, fake.ShutdownCalls);
        Assert.False(result.CloudConfirmed);
        Assert.True(File.Exists(_vpkPath));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("same-bytes")]
    [InlineData("new-volume")]
    [InlineData("config")]
    [InlineData("state-failure")]
    [InlineData("account")]
    [InlineData("other-account")]
    [InlineData("duplicate-field")]
    public async Task Cloud_success_retains_an_unconfirmed_or_changed_local_copy(string change)
    {
        var config = _installation.AddonListPath;
        var before = File.ReadAllText(config);
        var original = File.ReadAllBytes(_vpkPath);
        FakeUgcClient? fake = null;
        fake = new FakeUgcClient
        {
            ThrowOnState = change == "state-failure",
            OnUnsubSuccess = () =>
            {
                File.WriteAllText(_vdfPath, "\"subscriptions\" { }");
                switch (change)
                {
                    case "content": File.AppendAllText(_vpkPath, "user update"); break;
                    case "same-bytes":
                        File.Move(_vpkPath, _vpkPath + ".original");
                        File.WriteAllBytes(_vpkPath, original);
                        break;
                    case "new-volume": File.WriteAllText(Path.Combine(_installation.WorkshopAddonsRoot, "555001_001.vpk"), "volume"); break;
                    case "config": File.AppendAllText(config, "// user edit\n"); break;
                    case "account": fake!.LiveSteamId64 = (ulong)SteamId64Base + 44UL; break;
                    case "other-account":
                        var other = Directory.CreateDirectory(Path.Combine(_installation.SteamLibraryRoot, "userdata", "777", "ugc"));
                        File.WriteAllText(Path.Combine(other.FullName, "550_subscriptions.vdf"),
                            "\"subscriptions\" { \"0\" { \"publishedfileid\" \"555001\" } }");
                        break;
                    case "duplicate-field":
                        File.WriteAllText(_vdfPath, "\"subscriptions\" { \"0\" { \"publishedfileid\" \"666\" \"publishedfileid\" \"555001\" } }");
                        break;
                }
            },
        };
        var service = new SteamWorkshopUnsubscriber(fake, workRoot: _root, vdfSettleTimeout: TimeSpan.Zero, postVdfDelay: TimeSpan.Zero);
        var result = await service.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot,
            TestAccount, requireGameStopped: false, ct: TestContext.Current.CancellationToken);
        Assert.True(result.CloudConfirmed);
        Assert.True(result.DeferredLocalCleanup);
        Assert.False(result.AddonListDisabled);
        Assert.Equal(before + (change == "config" ? "// user edit\n" : ""), File.ReadAllText(config));
        Assert.True(File.Exists(_vpkPath));
        Assert.True(File.Exists(_jpgPath));
        Assert.Equal(1, fake.ShutdownCalls);
    }

    [Fact]
    public void Known_or_ambiguous_accounts_must_not_use_another_users_subscription_list()
    {
        var other = Directory.CreateDirectory(Path.Combine(_installation.SteamLibraryRoot, "userdata", "9999", "ugc"));
        File.Copy(_vdfPath, Path.Combine(other.FullName, "550_subscriptions.vdf"));
        var reader = new SteamSubscriptionReader();
        Assert.False(reader.Read(_installation.SteamLibraryRoot).Found);
        File.Delete(_vdfPath);
        Assert.False(reader.Read(_installation.SteamLibraryRoot, TestAccount).Found);
        Assert.Null(SteamSubscriptionReader.ResolveSubscriptionsVdfPath(_installation.SteamLibraryRoot, TestAccount));
    }

    [Fact]
    public void Preview_can_read_a_shared_file_but_cleanup_waits_for_the_writer_to_close()
    {
        var reader = new SteamSubscriptionReader();
        using (File.Open(_vdfPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal("555001", Assert.Single(reader.ReadFromFile(_vdfPath).Items).WorkshopId);
            Assert.False(reader.ReadForExactAccount(_installation.SteamLibraryRoot, TestAccount).Found);
        }
        Assert.True(reader.ReadForExactAccount(_installation.SteamLibraryRoot, TestAccount).Found);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_Steam_subscribedfiles_with_appid_numbered_entries_and_optional_local_disable(bool modern)
    {
        var body = "\"subscribedfiles\" { \"appid\" \"550\" \"time_last_updated\" \"1100\" " +
            "\"0\" { \"publishedfileid\" \"555001\" \"time_subscribed\" \"1000\" " +
            (modern ? "\"disabled_locally\" \"1\"" : "") + " } }";
        File.WriteAllText(_vdfPath, body);
        var snap = new SteamSubscriptionReader().ReadForExactAccount(_installation.SteamLibraryRoot, TestAccount);
        Assert.True(snap.Found, snap.Problem);
        var item = Assert.Single(snap.Items);
        Assert.Equal("555001", item.WorkshopId);
        Assert.Equal(1000, item.TimeSubscribedUnix);
        Assert.Equal(modern, item.DisabledLocally);
        Assert.False(new SteamSubscriptionReader().ReadForExactAccount(_installation.SteamLibraryRoot, TestAccount, 440).Found);
    }

    [Theory]
    [InlineData("\"appid\" \"440\"")]
    [InlineData("\"appid\" \"550\" \"appid\" \"440\"")]
    [InlineData("\"appid\" \"550\" \"subscriptions\" { }")]
    [InlineData("\"appid\" \"550\" \"0\" { \"invalid\" \"123\" }")]
    [InlineData("\"appid\" \"550\" \"0\" { \"publishedfileid\" \"9\" } \"0\" { \"publishedfileid\" \"10\" }")]
    [InlineData("\"appid\" \"550\" \"unexpected\" { \"publishedfileid\" \"123\" }")]
    [InlineData("\"time_last_updated\" \"1100\"")]
    public void Unsafe_subscribedfiles_data_is_not_a_cleanup_confirmation(string content)
    {
        File.WriteAllText(_vdfPath, "\"subscribedfiles\" { " + content + " }");
        var snapshot = new SteamSubscriptionReader().ReadForExactAccount(_installation.SteamLibraryRoot, TestAccount);
        Assert.False(snapshot.Found);
        Assert.NotNull(snapshot.Problem);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("cancel")]
    [InlineData("bad-input")]
    [InlineData("missing-session")]
    public async Task Batch_subscribe_never_continues_across_session_changes_and_preserves_confirmed_count(string mode)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fake = new FakeUgcClient();
        if (mode == "missing-session") fake.LiveSteamId64 = null;
        fake.OnSubscribed = () =>
        {
            if (mode == "cancel") cancel.Cancel();
            if (mode == "switch") fake.LiveSteamId64 = (ulong)SteamId64Base + 42UL;
        };
        var service = new SteamWorkshopUnsubscriber(fake, workRoot: _root);
        var result = await service.SubscribeBatchAsync(["555001", mode == "bad-input" ? "-555002" : "555002"],
            requireGameStopped: false, ct: cancel.Token, expectedAccount: TestAccount);
        Assert.False(result.Success);
        var count = mode is "switch" or "cancel" ? 1 : 0;
        Assert.Equal(count, fake.Sent.Count);
        Assert.Equal(count, result.SubscribedCount);
        Assert.Equal(count, result.ConfirmedIds.Count);
        Assert.Equal(mode == "bad-input" ? 0 : 1, fake.ShutdownCalls);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_proxy_blocks_unsubscribe_until_a_recovered_original_can_be_detached(bool otherWorkspace)
    {
        var fake = new FakeUgcClient { OnUnsubSuccess = () => File.WriteAllText(_vdfPath, "\"UGC\" { \"subscriptions\" { } }") };
        var owner = new LocalStagingService(_root);
        var service = new SteamWorkshopUnsubscriber(fake, workRoot: otherWorkspace ? Path.Combine(_root, "other") : _root,
            postVdfDelay: TimeSpan.Zero);
        Task<WorkshopUnsubscribeResult> Run() =>
            service.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount,
                false, TestContext.Current.CancellationToken);
        const string proxy = "_lm_555001.vpk";
        var proxyPath = Path.Combine(_installation.AddonsRoot, proxy);
        VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["materials/a.vmt"] = "original"u8.ToArray() });
        var original = File.ReadAllBytes(_vpkPath);
        Assert.True(owner.EnableAndSync(_installation, false).Success);
        File.Delete(_vpkPath);
        var review = owner.DisableAndRestore(_installation, false);
        Assert.NotNull(review.MissingOriginals);
        Assert.True(owner.DisableAndRestore(_installation, false, review.MissingOriginals).Success);
        var retained = owner.InspectStatus(_installation);
        Assert.False(retained.IsActive);
        Assert.Equal(1, retained.RetainedRecordCount);
        var saved = File.ReadAllBytes(owner.ResolveManifestPath(_installation));
        var stillMissing = owner.DisableAndRestore(_installation, false);
        Assert.False(stillMissing.Success);
        Assert.Null(stillMissing.MissingOriginals);
        Assert.Equal(saved, File.ReadAllBytes(owner.ResolveManifestPath(_installation)));
        Assert.False((await Run()).Success);
        Assert.Equal(original, File.ReadAllBytes(proxyPath));

        VpkPatchWriter.WriteVpk1(_vpkPath, new Dictionary<string, byte[]> { ["materials/a.vmt"] = "new version"u8.ToArray() });
        var updated = File.ReadAllBytes(_vpkPath);
        var blocked = await Run();
        Assert.False(blocked.Success);
        Assert.Equal(0, fake.CloudCalls);
        Assert.False(owner.InspectStatus(_installation).IsActive);
        Assert.Contains("保留", owner.InspectStatus(_installation).Summary);
        var restored = owner.DisableAndRestore(_installation, false);
        Assert.True(restored.Success, restored.Error);
        Assert.False(File.Exists(proxyPath));
        Assert.Equal(updated, File.ReadAllBytes(_vpkPath));
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find("workshop/555001.vpk")!.Enabled);
        var retry = await Run();
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(1, fake.CloudCalls);
        Assert.False(File.Exists(_vpkPath));
    }
}
