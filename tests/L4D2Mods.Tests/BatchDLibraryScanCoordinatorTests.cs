using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// Batch D2 纯 Infrastructure 模组库扫描协调器（ILibraryScanCoordinator / LibraryScanCoordinator）端到端测试：
/// 覆盖单轮作用域缓存 1.00x 物理打开、坏包短路、脱敏遥测、A1 只读精确查找零回退、
/// 自定义可延迟 IConflictAnalyzer 注入与取消传播。
/// </summary>
public sealed class BatchDLibraryScanCoordinatorTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installA;
    private readonly GameInstallation _installB;
    private readonly string _dbPath;

    public BatchDLibraryScanCoordinatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batchd-d2-{Guid.NewGuid():N}");
        _installA = CreateInstall("InstallA");
        _installB = CreateInstall("InstallB");
        _dbPath = Path.Combine(_root, "data", "catalog.db");
    }

    private GameInstallation CreateInstall(string name)
    {
        var installRoot = Path.Combine(_root, name);
        var gameData = Path.Combine(installRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        var install = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = installRoot,
            GameDataRoot = gameData,
            InstallDirectoryName = name,
            ManifestValid = true,
            IsUsable = true,
        };
        File.WriteAllText(install.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));
        return install;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed class CountingSnapshotReader : IVpkSnapshotReader
    {
        private readonly ValvePakVpkReader _inner = new();
        public int OpenCalls;

        public VpkSummary Read(string filePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenCalls);
            return _inner.Read(filePath, cancellationToken);
        }

        public IReadOnlyList<string> ListEntries(string filePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenCalls);
            return _inner.ListEntries(filePath, cancellationToken);
        }

        public IReadOnlyList<VpkEntryRef> ListEntryDetails(string filePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenCalls);
            return _inner.ListEntryDetails(filePath, cancellationToken);
        }

        public VpkDirectorySnapshot ReadWithEntries(string filePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenCalls);
            return _inner.ReadWithEntries(filePath, cancellationToken);
        }
    }

    private sealed class GateConflictAnalyzer : IConflictAnalyzer
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ConflictReport> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConflictReport Analyze(
            GameInstallation installation,
            IReadOnlyDictionary<string, bool>? enabledOverrides = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            CancellationToken cancellationToken = default) =>
            AnalyzeAsync(installation, enabledOverrides, titleByKey, cancellationToken).GetAwaiter().GetResult();

        public async Task<ConflictReport> AnalyzeAsync(
            GameInstallation installation,
            IReadOnlyDictionary<string, bool>? enabledOverrides = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return await Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task ScanAsync_runs_single_session_pipeline_with_exact_1x_opens_and_sanitized_telemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, "weapon_a.vpk"), new Dictionary<string, byte[]>
        {
            ["models/weapons/v_rifle.mdl"] = Encoding.UTF8.GetBytes("MODEL-A"),
            ["materials/models/weapons/v_rifle.vmt"] = Encoding.UTF8.GetBytes("MAT-A"),
        });
        VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, "weapon_b.vpk"), new Dictionary<string, byte[]>
        {
            ["models/weapons/v_rifle.mdl"] = Encoding.UTF8.GetBytes("MODEL-B-CONFLICT"),
        });
        VpkPatchWriter.WriteVpk1(Path.Combine(_installA.WorkshopAddonsRoot, "990001.vpk"), new Dictionary<string, byte[]>
        {
            ["missions/custom_camp.txt"] = Encoding.UTF8.GetBytes("\"mission\" { \"Name\" \"Test\" }"),
        });
        File.WriteAllBytes(Path.Combine(_installA.AddonsRoot, "corrupt_mod.vpk"), Encoding.UTF8.GetBytes("NOT-A-VPK"));

        File.WriteAllText(
            _installA.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"weapon_a.vpk\"\t\t\"1\"\r\n\t\"weapon_b.vpk\"\t\t\"1\"\r\n\t\"workshop\\990001.vpk\"\t\t\"1\"\r\n\t\"corrupt_mod.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var countingReader = new CountingSnapshotReader();
        var coordinator = new LibraryScanCoordinator();
        var outcome = await coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _installA,
            DatabasePath = _dbPath,
            BaseVpkReaderFactory = () => countingReader,
            CachedWorkshopMetadata = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal)
            {
                ["990001"] = new WorkshopItemMetadata { WorkshopId = "990001", Title = "Friendly Workshop Campaign" },
            },
            VerifyDigests = true,
            MaxDegreeOfParallelism = 1,
        }, ct);

        Assert.True(outcome.HasTrustedSnapshot);
        Assert.False(outcome.IsIndexReadOnly);
        Assert.NotNull(outcome.IndexResult);
        Assert.Equal(4, outcome.Mods.Count);
        Assert.Equal(3, outcome.EffectsByKey.Count);
        Assert.Equal(3, outcome.AnalyzedMods);
        Assert.Equal(1, outcome.SkippedMods);

        // 单轮扫描内：3 完好包 + 1 坏包各仅物理打开 1 次（总计严格 4 次），坏包短路命中 >= 1
        Assert.Equal(4, countingReader.OpenCalls);
        Assert.Equal(4, outcome.VpkMetrics.PhysicalOpens);
        Assert.True(outcome.VpkMetrics.FailureShortCircuits >= 1);

        Assert.NotNull(outcome.ScopeReport);
        Assert.NotNull(outcome.ConflictReport);
        Assert.Single(outcome.ConflictReport!.Conflicts);
        Assert.Equal(2, outcome.ConflictsByMod.Count);
        Assert.Equal("Friendly Workshop Campaign", outcome.TitleByKey["workshop:990001"]);

        var telemetry = outcome.BuildTelemetry(probeMs: 5, conflictGroupMs: 2, uiCommitMs: 3, totalMs: 50, conflictGroupCount: 1);
        var sanitized = telemetry.FormatSanitizedSummary();
        Assert.StartsWith("[perf] ", sanitized, StringComparison.Ordinal);
        Assert.Contains("opens=4", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("weapon_a", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Friendly Workshop", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_in_readonly_mode_enforces_A1_exact_install_lookup_without_fallback_or_writes()
    {
        var ct = TestContext.Current.CancellationToken;
        VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, "only_in_a.vpk"), new Dictionary<string, byte[]>
        {
            ["materials/a.vmt"] = Encoding.UTF8.GetBytes("A"),
        });
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"only_in_a.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        VpkPatchWriter.WriteVpk1(Path.Combine(_installB.AddonsRoot, "only_in_b.vpk"), new Dictionary<string, byte[]>
        {
            ["materials/b.vmt"] = Encoding.UTF8.GetBytes("B"),
        });
        File.WriteAllText(_installB.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"only_in_b.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        // 1) 仅先对 InstallA 建库，并由另一个 IndexStore 持有写锁模拟多实例只读模式
        var coordinator = new LibraryScanCoordinator();
        var initialA = await coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _installA,
            DatabasePath = _dbPath,
        }, ct);
        Assert.True(initialA.HasTrustedSnapshot);
        Assert.Single(initialA.Mods);

        using (var lockHolder = new IndexStore(_dbPath))
        {
            lockHolder.Initialize();
            Assert.False(lockHolder.IsReadOnly);

            // 2) 未入库的 InstallB：只读模式必须返回 HasTrustedSnapshot=false、零回退到 A、零写入、零物理打开
            var countingB = new CountingSnapshotReader();
            var readOnlyB = await coordinator.ScanAsync(new LibraryScanRequest
            {
                Installation = _installB,
                DatabasePath = _dbPath,
                BaseVpkReaderFactory = () => countingB,
            }, ct);

            Assert.True(readOnlyB.IsIndexReadOnly);
            Assert.False(readOnlyB.HasTrustedSnapshot);
            Assert.Null(readOnlyB.MatchedInstallationId);
            Assert.Empty(readOnlyB.Mods);
            Assert.Null(readOnlyB.ScopeReport);
            Assert.Null(readOnlyB.ConflictReport);
            Assert.Equal(0, countingB.OpenCalls);
            Assert.Single(lockHolder.ListInstallations()); // 确认未写入 B 记录

            // 3) 已入库的 InstallA：只读模式精确命中 A，返回 A 的快照且零写入
            var readOnlyA = await coordinator.ScanAsync(new LibraryScanRequest
            {
                Installation = _installA,
                DatabasePath = _dbPath,
            }, ct);

            Assert.True(readOnlyA.IsIndexReadOnly);
            Assert.True(readOnlyA.HasTrustedSnapshot);
            Assert.NotNull(readOnlyA.MatchedInstallationId);
            var modA = Assert.Single(readOnlyA.Mods);
            Assert.Contains("only_in_a.vpk", modA.PrimaryPath, StringComparison.OrdinalIgnoreCase);
            Assert.Single(lockHolder.ListInstallations());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_scan_compares_live_files_and_leaves_the_persistent_snapshot_untouched(bool verify)
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_installA.AddonsRoot, "replace.vpk");
        var other = Path.Combine(_installA.AddonsRoot, "other.vpk");
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"replace.vpk\" \"1\"\n\"other.vpk\" \"1\"\n}\n");
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/old.wav"] = "old"u8.ToArray() });
        VpkPatchWriter.WriteVpk1(other, new Dictionary<string, byte[]> { ["sound/new.wav"] = "x"u8.ToArray() });
        var request = new LibraryScanRequest { Installation = _installA, DatabasePath = _dbPath, VerifyDigests = false };
        var scan = new LibraryScanCoordinator();
        var before = await scan.ScanAsync(request, ct);
        using var owner = new IndexStore(_dbPath);
        owner.Initialize();
        var warm = await scan.ScanAsync(request, ct);
        Assert.True(warm.IsIndexReadOnly);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
        var timestamp = File.GetLastWriteTimeUtc(file);
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/new.wav"] = Encoding.UTF8.GetBytes(verify ? "new" : "replacement") });
        if (verify) File.SetLastWriteTimeUtc(file, timestamp);
        var after = await scan.ScanAsync(request with { VerifyDigests = verify }, ct);
        Assert.True(after.IsIndexReadOnly);
        Assert.Equal(verify ? 2 : 1, after.VpkMetrics.PhysicalOpens);
        Assert.Equal("sound/new.wav", Assert.Single(after.ConflictReport!.Conflicts).EntryPath);
        Assert.NotEqual(before.Mods.Single(m => m.PrimaryPath == file).DirectoryDigest,
            after.Mods.Single(m => m.PrimaryPath == file).DirectoryDigest);
        var cached = owner.LoadVpkEntryCache(before.MatchedInstallationId!.Value);
        Assert.Contains(cached.Values, v => v.Entries.Any(e => e.Path == "sound/old.wav"));
    }

    [Fact]
    public async Task ScanAsync_supports_custom_conflict_analyzer_and_propagates_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, "cancel_test.vpk"), new Dictionary<string, byte[]>
        {
            ["materials/c.vmt"] = Encoding.UTF8.GetBytes("C"),
        });
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"cancel_test.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        var coordinator = new LibraryScanCoordinator();

        // 1) 自定义 IConflictAnalyzer 延迟返回
        var customAnalyzer = new GateConflictAnalyzer();
        var scanTask = coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _installA,
            DatabasePath = _dbPath,
            ConflictAnalyzerOverride = customAnalyzer,
        }, ct);

        await customAnalyzer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var injectedReport = new ConflictReport
        {
            TotalMods = 1,
            EnabledMods = 1,
            AnalyzedMods = 1,
            TotalEntries = 1,
            Elapsed = TimeSpan.FromMilliseconds(1),
            Conflicts = Array.Empty<ResourceConflict>(),
            Diagnostics = new[] { "injected-custom-report" },
        };
        customAnalyzer.Gate.TrySetResult(injectedReport);

        var outcome = await scanTask;
        Assert.Same(injectedReport, outcome.ConflictReport);

        // 2) 在途取消必须快速抛出 OperationCanceledException
        var cancelAnalyzer = new GateConflictAnalyzer();
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelledTask = coordinator.ScanAsync(new LibraryScanRequest
        {
            Installation = _installA,
            DatabasePath = _dbPath,
            ConflictAnalyzerOverride = cancelAnalyzer,
        }, cancelCts.Token);

        await cancelAnalyzer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        cancelCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);
    }

    [Fact]
    public async Task Verified_same_size_and_timestamp_changes_refresh_the_next_warm_entry_cache()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_installA.AddonsRoot, "replace.vpk");
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"replace.vpk\" \"1\"\n}\n");
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/old.wav"] = "old"u8.ToArray() });
        var timestamp = File.GetLastWriteTimeUtc(file);
        var size = new FileInfo(file).Length;
        var request = new LibraryScanRequest { Installation = _installA, DatabasePath = _dbPath, VerifyDigests = false };
        var scan = new LibraryScanCoordinator();
        await scan.ScanAsync(request, ct);
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/new.wav"] = "new"u8.ToArray() });
        File.SetLastWriteTimeUtc(file, timestamp);
        Assert.Equal(size, new FileInfo(file).Length);
        var verified = await scan.ScanAsync(request with { VerifyDigests = true }, ct);
        Assert.Equal(1, verified.IndexResult!.DigestMismatched);
        var warm = await scan.ScanAsync(request, ct);
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var cached = Assert.Single(store.LoadVpkEntryCache(warm.MatchedInstallationId!.Value)).Value;
        Assert.Equal("sound/new.wav", Assert.Single(cached.Entries).Path);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
    }

    [Fact]
    public async Task Bundle_estimate_reuses_snapshot_and_preserves_priority_conflict_exclusions()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var (name, paths) in new (string Key, string[] Paths)[]
        {
            ("a", ["materials/shared.vtf"]), ("b", ["materials/shared.vtf","scripts/b.txt"]),
            ("c", ["sound/c.wav"]), ("d", ["sound/d.wav"]), ("_lm_55", ["sound/m.wav"])
        })
            VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, name + ".vpk"),
                paths.ToDictionary(x => x, _ => "sample"u8.ToArray()));
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"a.vpk\" \"1\"\n\"b.vpk\" \"1\"\n\"c.vpk\" \"1\"\n\"d.vpk\" \"1\"\n\"_lm_55.vpk\" \"1\"\n}\n");
        var service = new L4D2Mods.Infrastructure.Optimization.VpkBundleService(_root);
        var expected = service.InspectStatus(_installA);
        Assert.Equal(2, expected.EligibleCandidateCount);
        var request = new LibraryScanRequest { Installation = _installA, DatabasePath = _dbPath, BundleWorkDirectory = _root, VerifyDigests = false };
        var scan = new LibraryScanCoordinator();
        var first = await scan.ScanAsync(request, ct);
        Assert.Equal(expected, first.BundleStatus);
        var warm = await scan.ScanAsync(request, ct);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
        Assert.Equal(expected, warm.BundleStatus);
        using var store = new IndexStore(_dbPath);
        store.Initialize();
        var id = warm.MatchedInstallationId!.Value;
        var sample = store.LoadVpkEntryCache(id).First().Value;
        store.SaveVpkEntryCache(id, [sample with { CapturedEpoch = -1, Entries = [] }]);
        Assert.NotEmpty(store.LoadVpkEntryCache(id)[sample.StableKey].Entries);
    }

    [Fact]
    public void Bundle_inputs_cannot_be_replaced_after_the_eligibility_check()
    {
        var first = Path.Combine(_installA.AddonsRoot, "first.vpk");
        var second = Path.Combine(_installA.AddonsRoot, "second.vpk");
        VpkPatchWriter.WriteVpk1(first, new Dictionary<string, byte[]> { ["sound/first.wav"] = "f"u8.ToArray() });
        VpkPatchWriter.WriteVpk1(second, new Dictionary<string, byte[]> { ["sound/second.wav"] = "s"u8.ToArray() });
        File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"first.vpk\" \"1\"\n\"second.vpk\" \"1\"\n}\n");
        var checkedFiles = false;
        var service = new L4D2Mods.Infrastructure.Optimization.VpkBundleService(_root)
        {
            AfterEligibilityCheck = () =>
            {
                Assert.Throws<IOException>(() => File.Move(first, first + ".other"));
                Assert.Throws<IOException>(() => File.AppendAllText(second, "changed"));
                checkedFiles = true;
            },
        };
        var result = service.BuildBundles(_installA, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.True(checkedFiles);
        File.Move(first, first + ".released");
    }

    [Theory]
    [InlineData("materials/n\0ame.vtf")]
    [InlineData("sound\0dir/test.wav")]
    [InlineData("foo.vm\0t")]
    public void Embedded_nul_is_rejected_before_any_vpk_output_or_payload_read(string entry)
    {
        var path = Path.Combine(_installA.AddonsRoot, "owned.vpk");
        File.WriteAllText(path, "existing");
        Assert.Throws<InvalidDataException>(() => VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]> { [entry] = "test"u8.ToArray() }));
        Assert.Throws<InvalidDataException>(() => VpkPatchWriter.WriteVpk1Streaming(path,
            [new VpkStreamingSource { EntryPath = entry, Length = 1, OpenRead = () => throw new InvalidOperationException() }],
            TestContext.Current.CancellationToken));
        Assert.Equal("existing", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_installA.AddonsRoot, "*.tmp"));
    }

    [Fact]
    public async Task Full_fifo_does_not_reopen_sqlite_hits_for_each_analysis_pass()
    {
        var ct = TestContext.Current.CancellationToken;
        var reader = new CountingSnapshotReader();
        var request = new LibraryScanRequest
        {
            Installation = _installA, DatabasePath = _dbPath,
            BaseVpkReaderFactory = () => reader, VerifyDigests = false,
            MaxCachedEntriesBudget = 6, // Four pairs of entries, room for three.
        };
        var rows = new StringBuilder("\"AddonList\"\n{\n");
        for (var n = 0; n < 4; n++)
        {
            VpkPatchWriter.WriteVpk1(Path.Combine(_installA.AddonsRoot, $"{n}.vpk"), new Dictionary<string, byte[]>
            {
                ["materials/shared.vmt"] = [(byte)n],
                [$"sound/{n}.wav"] = [1],
            });
            rows.AppendLine($"\"{n}.vpk\" \"1\"");
        }
        File.WriteAllText(_installA.AddonListPath, rows.AppendLine("}").ToString());
        var scan = new LibraryScanCoordinator();
        var cold = await scan.ScanAsync(request, ct);
        Assert.Equal(4, cold.IndexResult!.Added);
        var calls = reader.OpenCalls;
        var warm = await scan.ScanAsync(request, ct);
        Assert.Equal(4, warm.IndexResult!.Reused);
        Assert.Equal(0, reader.OpenCalls - calls);
        Assert.Equal(0, warm.VpkMetrics.PhysicalOpens);
        Assert.True(warm.VpkMetrics.Evictions > 0);
        Assert.True(warm.VpkMetrics.PeakCachedEntries <= request.MaxCachedEntriesBudget);
        Assert.Equal(1, warm.ConflictReport!.DifferingCount);
        Assert.Equal(8, warm.ConflictReport.TotalEntries);

        var changed = Path.Combine(_installA.AddonsRoot, "0.vpk");
        VpkPatchWriter.WriteVpk1(changed, new Dictionary<string, byte[]> { ["sound/new.wav"] = [1, 2] });
        var delta = await scan.ScanAsync(request, ct);
        Assert.Equal(1, delta.IndexResult!.Updated);
        Assert.Equal(7, delta.ConflictReport!.TotalEntries);
        var after = await scan.ScanAsync(request, ct);
        Assert.Equal(0, after.VpkMetrics.PhysicalOpens);
        Assert.Equal(7, after.ConflictReport!.TotalEntries);
        var verify = await scan.ScanAsync(request with { VerifyDigests = true }, ct);
        Assert.Equal(4, verify.IndexResult!.DigestVerified);
        Assert.Equal(7, verify.ConflictReport!.TotalEntries);
    }

    [Fact]
    public async Task Analysis_reuse_checks_cancellation_and_drops_a_changed_primary_before_reusing_details()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_installA.AddonsRoot, "one.vpk");
        VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]> { ["sound/before.wav"] = [1] });
        var original = await new LibraryScanCoordinator().ScanAsync(new LibraryScanRequest
        {
            Installation = _installA, DatabasePath = _dbPath,
        }, ct);
        var mod = Assert.Single(original.Mods);
        var entries = new ValvePakVpkReader().ListEntryDetails(path, ct);
        var counter = new CountingSnapshotReader();
        var reader = new LibraryScanCoordinator.AnalysisReader(counter, original.Mods,
            new Dictionary<string, IReadOnlyList<VpkEntryRef>> { [mod.StableKey] = entries });

        Assert.Same(entries, reader.ListEntryDetails(path, ct));
        Assert.Throws<OperationCanceledException>(() =>
            reader.ListEntryDetails(path, new CancellationToken(canceled: true)));
        Assert.Equal(0, counter.OpenCalls);

        VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]> { ["sound/after.wav"] = [2, 3, 4, 5] });
        Assert.Equal("sound/after.wav", Assert.Single(reader.ListEntryDetails(path, ct)).Path);
        Assert.Equal(1, counter.OpenCalls);
    }
}
