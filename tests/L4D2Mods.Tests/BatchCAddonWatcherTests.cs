using System.Collections.Concurrent;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Watching;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// C4 增量文件监听与单实例生命周期测试：
/// 覆盖零 JSONL 写盘、分卷乱序整组稳态合并、临时文件改名、短时百次突发归并、
/// 管理器自写补丁识别、批次回调期间新事件不丢失、瞬时缺源防误删、溢出受控重扫与切目录释放句柄。
/// </summary>
public sealed class BatchCAddonWatcherTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installA;
    private readonly GameInstallation _installB;

    public BatchCAddonWatcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-c4-{Guid.NewGuid():N}");
        _installA = CreateInstall("InstA");
        _installB = CreateInstall("InstB");
    }

    private GameInstallation CreateInstall(string name)
    {
        var root = Path.Combine(_root, name);
        var gameData = Path.Combine(root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        var install = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = root,
            GameDataRoot = gameData,
            InstallDirectoryName = name,
            ManifestValid = true,
            IsUsable = true,
        };
        File.WriteAllText(install.AddonListPath, "\"AddonList\"\n{\n}\n", new UTF8Encoding(false));
        return install;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private static async Task<T> WaitUntilAsync<T>(Func<T?> probe, TimeSpan timeout, CancellationToken ct) where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var found = probe();
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(40, ct);
        }

        throw new TimeoutException($"等待条件超时（{timeout.TotalSeconds:F1}s）");
    }

    [Fact]
    public async Task Batch_mode_coalesces_split_volumes_temp_rename_burst_writes_and_identifies_self_patch()
    {
        var ct = TestContext.Current.CancellationToken;
        var batches = new ConcurrentQueue<AddonWatchBatch>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(
            _installA,
            outputPath: null,
            reconcileInterval: TimeSpan.FromMilliseconds(400),
            pollInterval: TimeSpan.FromMilliseconds(60),
            stableRoundsRequired: 2)
        {
            OnBatchReady = (batch, _) =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
        };

        var runTask = watcher.RunAsync(cts.Token);
        await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 1. 管理器内部暂存文件必须被忽略；自写覆盖补丁应标记 OnlySelfManagedPatch == true
        var internalTmp = Path.Combine(_installA.AddonsRoot, $"{ConflictOverrideService.StagedPatchPrefix}op1.staged.tmp");
        await File.WriteAllBytesAsync(internalTmp, new byte[64], ct);
        var selfPatch = Path.Combine(_installA.AddonsRoot, ConflictOverrideService.PatchFileName);
        await File.WriteAllBytesAsync(selfPatch, new byte[128], ct);

        var selfBatch = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals(ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(selfBatch.OnlySelfManagedPatch);
        Assert.DoesNotContain(selfBatch.ChangedPaths, p => p.Contains("staged.tmp", StringComparison.OrdinalIgnoreCase));

        // 2. 分卷乱序到达 + 临时文件改名 + 短时 100 次突发写入合并
        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "bigcamp_001.vpk"), new byte[100], ct);
        // 模拟各分卷落在不同轮询周期，不能仅靠同一轮事件碰巧同时到达。
        await Task.Delay(220, ct);
        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "bigcamp_000.vpk"), new byte[100], ct);
        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "bigcamp_dir.vpk"), new byte[100], ct);

        var tempDownload = Path.Combine(_installA.WorkshopAddonsRoot, "55555.vpk.part");
        var finalWorkshop = Path.Combine(_installA.WorkshopAddonsRoot, "55555.vpk");
        await File.WriteAllBytesAsync(tempDownload, new byte[200], ct);
        File.Move(tempDownload, finalWorkshop);

        var burstFile = Path.Combine(_installA.AddonsRoot, "burst.vpk");
        using (var fs = new FileStream(burstFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            var chunk = new byte[32];
            for (var i = 0; i < 100; i++)
            {
                await fs.WriteAsync(chunk, ct);
                await fs.FlushAsync(ct);
            }
        }

        // 等待所有三组稳态批次到达
        var gotCamp = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.StableGroupKeys.Contains("bigcamp", StringComparer.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(6),
            ct);
        Assert.False(gotCamp.OnlySelfManagedPatch);
        Assert.False(gotCamp.OnlySelfManagedVpkChanges);
        Assert.Contains("bigcamp_dir.vpk", gotCamp.ChangedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("bigcamp_000.vpk", gotCamp.ChangedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("bigcamp_001.vpk", gotCamp.ChangedPaths, StringComparer.OrdinalIgnoreCase);

        var gotRenamed = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals("workshop/55555.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(6),
            ct);
        Assert.DoesNotContain(gotRenamed.DeletedPaths, p => p.EndsWith(".part", StringComparison.OrdinalIgnoreCase));

        var gotBurst = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals("burst.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(6),
            ct);
        Assert.True(gotBurst.HasVpkChanges);

        cts.Cancel();
        var summary = await runTask;
        Assert.Equal(string.Empty, summary.OutputPath);
        Assert.Empty(Directory.GetFiles(_root, "*.jsonl", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Events_arriving_during_inflight_batch_callback_are_delivered_in_next_batch_and_overflow_triggers_rescan()
    {
        var ct = TestContext.Current.CancellationToken;
        var batches = new ConcurrentQueue<AddonWatchBatch>();
        var firstCallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchNum = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(
            _installA,
            outputPath: null,
            reconcileInterval: TimeSpan.FromMilliseconds(400),
            pollInterval: TimeSpan.FromMilliseconds(50),
            stableRoundsRequired: 2)
        {
            OnBatchReady = async (batch, token) =>
            {
                batches.Enqueue(batch);
                if (Interlocked.Increment(ref batchNum) == 1)
                {
                    firstCallbackEntered.TrySetResult();
                    await releaseFirstCallback.Task.WaitAsync(token);
                }
            },
        };

        var runTask = watcher.RunAsync(cts.Token);
        await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "first.vpk"), new byte[64], ct);
        await firstCallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 第一批回调阻塞期间写入第二个文件 + 触发一次缓冲区溢出
        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "second_during_inflight.vpk"), new byte[64], ct);
        watcher.NotifyWatcherErrorForTest("simulated overflow");

        releaseFirstCallback.TrySetResult();

        var secondBatch = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals("second_during_inflight.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(6),
            ct);
        Assert.True(secondBatch.Sequence >= 2);
        Assert.Contains(batches, b => b.HasOverflowRescan);

        cts.Cancel();
        await runTask;
    }

    [Fact]
    public async Task Transiently_missing_workshop_directory_does_not_misclassify_existing_mods_as_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var existingWorkshop = Path.Combine(_installA.WorkshopAddonsRoot, "777001.vpk");
        await File.WriteAllBytesAsync(existingWorkshop, new byte[256], ct);

        var batches = new ConcurrentQueue<AddonWatchBatch>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(
            _installA,
            outputPath: null,
            reconcileInterval: TimeSpan.FromMilliseconds(150),
            pollInterval: TimeSpan.FromMilliseconds(50),
            stableRoundsRequired: 2)
        {
            OnBatchReady = (batch, _) =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
        };

        var runTask = watcher.RunAsync(cts.Token);
        await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 模拟工坊目录瞬时不可达/卸载
        var tempMoved = Path.Combine(_root, "workshop-aside");
        MoveWorkshop(_installA.WorkshopAddonsRoot, tempMoved);

        var warningBatch = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.HasSourceWarning),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.DoesNotContain("workshop/777001.vpk", warningBatch.DeletedPaths, StringComparer.OrdinalIgnoreCase);

        // 恢复工坊目录后，真正删除单个文件时能够准确检测
        MoveWorkshop(tempMoved, _installA.WorkshopAddonsRoot);
        await Task.Delay(200, ct);
        File.Delete(existingWorkshop);

        var deleteBatch = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.DeletedPaths.Any(p => p.Equals("workshop/777001.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Contains("workshop/777001.vpk", deleteBatch.DeletedPaths, StringComparer.OrdinalIgnoreCase);
        Directory.Delete(_installA.WorkshopAddonsRoot);
        await Task.Delay(450, ct);
        Assert.Single(batches, b => b.HasSourceWarning);

        cts.Cancel();
        await runTask;
    }

    // A recently closed child may still be held by another Windows file observer.
    // Retry just the fixture move, not the watcher's assertions or any product operation.
    private static void MoveWorkshop(string source, string destination)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { Directory.Move(source, destination); return; }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 5 or 32 && deadline.Elapsed < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(20);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workshop_disconnect_during_a_change_does_not_confirm_deletion(bool pendingNewFile)
    {
        var ct = TestContext.Current.CancellationToken;
        var workshop = _installA.WorkshopAddonsRoot;
        var file = Path.Combine(workshop, "777002.vpk");
        const string relative = "workshop/777002.vpk";
        var offline = Path.Combine(_root, "离线");
        if (!pendingNewFile) File.WriteAllText(file, "before");
        var batches = new ConcurrentQueue<AddonWatchBatch>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(_installA,
            reconcileInterval: TimeSpan.FromMilliseconds(250), pollInterval: TimeSpan.FromMilliseconds(50))
        {
            Live = line =>
            {
                // The baseline callback runs after attaching the OS watcher, before draining its queue.
                // The creation callback runs after tracking the new path, before verifying stability.
                if (!pendingNewFile && line.StartsWith("[watch] 基线 ", StringComparison.Ordinal))
                {
                    File.AppendAllText(file, "changed");
                    MoveWorkshop(workshop, offline);
                }
                else if (pendingNewFile && line == $"[watch] 出现 {relative}")
                    MoveWorkshop(workshop, offline);
            },
            OnBatchReady = (batch, _) => { batches.Enqueue(batch); return Task.CompletedTask; },
        };

        var running = watcher.RunAsync(stop.Token);
        try
        {
            await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (pendingNewFile) File.WriteAllText(file, "new");
            await WaitUntilAsync(() => batches.FirstOrDefault(b => b.HasSourceWarning), TimeSpan.FromSeconds(5), ct);
            Assert.DoesNotContain(batches, b => b.DeletedPaths.Contains(relative));

            MoveWorkshop(offline, workshop);
            File.Delete(file);
            await WaitUntilAsync(() => batches.FirstOrDefault(b => b.DeletedPaths.Contains(relative)), TimeSpan.FromSeconds(5), ct);
            Assert.Single(batches, b => b.DeletedPaths.Contains(relative));
        }
        finally { await stop.CancelAsync(); await running; }
    }

    [Fact]
    public async Task AddonWatchController_keeps_single_instance_and_releases_handles_on_installation_switch_and_stop()
    {
        var ct = TestContext.Current.CancellationToken;
        var received = new ConcurrentQueue<AddonWatchBatch>();

        await using var controller = new AddonWatchController(
            reconcileInterval: TimeSpan.FromMilliseconds(300),
            pollInterval: TimeSpan.FromMilliseconds(50),
            stableRoundsRequired: 2);
        controller.BatchReady += b => received.Enqueue(b);

        await controller.SwitchInstallationAsync(_installA, ct);
        Assert.True(controller.IsWatching);
        var rootA = controller.ActiveNormalizedInstallRoot;
        Assert.Equal(GameInstallation.NormalizeInstallRoot(_installA.InstallRoot), rootA);

        // 对同一安装重复调用（例如托盘恢复/普通刷新）保持单实例不重建
        await controller.SwitchInstallationAsync(_installA, ct);
        Assert.Equal(rootA, controller.ActiveNormalizedInstallRoot);

        // 切换到安装 B：旧安装 A 的所有 FileSystemWatcher 句柄必须已释放，立即可删除 A 目录
        await controller.SwitchInstallationAsync(_installB, ct);
        Assert.Equal(GameInstallation.NormalizeInstallRoot(_installB.InstallRoot), controller.ActiveNormalizedInstallRoot);
        Directory.Delete(_installA.InstallRoot, recursive: true);
        Assert.False(Directory.Exists(_installA.InstallRoot));

        // B 上的外部变化正常收到通知且带 B 的规范化根
        await File.WriteAllBytesAsync(Path.Combine(_installB.AddonsRoot, "new_in_b.vpk"), new byte[128], ct);
        var batchB = await WaitUntilAsync(
            () => received.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals("new_in_b.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Equal(GameInstallation.NormalizeInstallRoot(_installB.InstallRoot), batchB.NormalizedInstallRoot);

        // 停止后释放 B 句柄且不再监听
        await controller.StopAsync();
        Assert.False(controller.IsWatching);
        Assert.Null(controller.ActiveNormalizedInstallRoot);
        Directory.Delete(_installB.InstallRoot, recursive: true);
        Assert.False(Directory.Exists(_installB.InstallRoot));
    }

    [Fact]
    public async Task AcknowledgeLoadedAddonListSha256_suppresses_self_write_false_positive_and_detects_external_revert()
    {
        var ct = TestContext.Current.CancellationToken;
        var reader = new AddonListReader();
        var sha1 = reader.Read(_installA.AddonListPath).Sha256;
        var received = new ConcurrentQueue<AddonWatchBatch>();

        await using var controller = new AddonWatchController(
            reconcileInterval: TimeSpan.FromMilliseconds(250),
            pollInterval: TimeSpan.FromMilliseconds(50),
            stableRoundsRequired: 2);
        controller.BatchReady += b => received.Enqueue(b);

        await controller.SwitchInstallationAsync(_installA, ct);

        // 模拟管理器写入新的 addonlist.txt (SHA2) + 自写覆盖补丁，随后在监听轮询触发前完成刷新并同步基线 SHA2
        var contentSha2 = "\"AddonList\"\n{\n\t\"_00_l4d2mods_override.vpk\"\t\t\"1\"\n}\n";
        await File.WriteAllTextAsync(_installA.AddonListPath, contentSha2, new UTF8Encoding(false), ct);
        var sha2 = reader.Read(_installA.AddonListPath).Sha256;
        Assert.NotEqual(sha1, sha2);

        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, ConflictOverrideService.PatchFileName), new byte[128], ct);
        controller.AcknowledgeLoadedAddonListSha256(_installA.InstallRoot, sha2);

        // 等待多轮轮询与核对：自写补丁批次应仅标记 OnlySelfManagedPatch/OnlySelfManagedVpkChanges，绝不应发出 HasAddonListChange=true 的假阳性
        var patchBatch = await WaitUntilAsync(
            () => received.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals(ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(5),
            ct);
        await Task.Delay(350, ct);

        Assert.True(patchBatch.OnlySelfManagedVpkChanges);
        Assert.True(patchBatch.OnlySelfManagedPatch);
        Assert.DoesNotContain(received, b => b.HasAddonListChange);

        // 随后外部工具把 addonlist.txt 改回旧内容 SHA1：由于 watcher 基线已推进到 SHA2，必须准确捕获外部回退！
        await File.WriteAllTextAsync(_installA.AddonListPath, "\"AddonList\"\n{\n}\n", new UTF8Encoding(false), ct);
        var revertBatch = await WaitUntilAsync(
            () => received.FirstOrDefault(b => b.HasAddonListChange),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(revertBatch.HasAddonListChange);
        Assert.Equal(sha1, revertBatch.AddonListSha256);

        // 若未调用 Acknowledge 且同时修改自写补丁与 addonlist.txt：OnlySelfManagedVpkChanges 仍为 true，OnlySelfManagedPatch 为 false，且携带新 SHA
        var contentSha3 = "\"AddonList\"\n{\n\t\"local_ext.vpk\"\t\t\"1\"\n}\n";
        await File.WriteAllTextAsync(_installA.AddonListPath, contentSha3, new UTF8Encoding(false), ct);
        var sha3 = reader.Read(_installA.AddonListPath).Sha256;
        var extBatch = await WaitUntilAsync(
            () => received.FirstOrDefault(b => b.HasAddonListChange && string.Equals(b.AddonListSha256, sha3, StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Equal(sha3, extBatch.AddonListSha256);
    }

    [Fact]
    public async Task Watch352_delayed_acknowledgement_after_first_observation_still_reports_a_real_revert()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = new ConcurrentQueue<AddonWatchBatch>();
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var watcher = new AddonWatcher(_installA, pollInterval: TimeSpan.FromMilliseconds(80),
            stableRoundsRequired: 3, reconcileInterval: TimeSpan.FromMilliseconds(250))
        {
            Live = line => { if (line.StartsWith("[watch] addonlist ", StringComparison.Ordinal)) firstRead.TrySetResult(); },
            OnBatchReady = (batch, _) => { if (batch.HasAddonListChange) received.Enqueue(batch); return Task.CompletedTask; },
        };
        var running = watcher.RunAsync(stop.Token);
        try
        {
            await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var reader = new AddonListReader();
            var before = reader.Read(_installA.AddonListPath);
            File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"toggle.vpk\" \"1\"\n}\n");
            var own = reader.Read(_installA.AddonListPath);
            await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            // Allow the first poll to flush. The UI acknowledgement is deliberately late.
            await Task.Delay(35, ct);
            watcher.AcknowledgeLoadedAddonListSha256(own.Sha256);
            File.WriteAllBytes(_installA.AddonListPath, before.RawBytes);
            var batch = await WaitUntilAsync(() => received.FirstOrDefault(b => b.AddonListSha256 == before.Sha256),
                TimeSpan.FromSeconds(5), ct);
            Assert.Equal(before.Sha256, batch.AddonListSha256);
            Assert.DoesNotContain(received, b => b.AddonListSha256 == own.Sha256);
        }
        finally { await stop.CancelAsync(); await running; }
    }

    [Fact]
    public async Task Watch352_transient_list_versions_are_not_announced_and_deletion_still_is()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = new ConcurrentQueue<AddonWatchBatch>();
        var initial = File.ReadAllBytes(_installA.AddonListPath);
        var observed = 0;
        await using var watcher = new AddonWatcher(_installA, pollInterval: TimeSpan.FromMilliseconds(50),
            stableRoundsRequired: 2, reconcileInterval: TimeSpan.FromMilliseconds(200))
        {
            Live = line =>
            {
                if (!line.StartsWith("[watch] addonlist ", StringComparison.Ordinal)) return;
                if (++observed == 1) File.WriteAllBytes(_installA.AddonListPath, initial);
                else if (observed == 2) File.Delete(_installA.AddonListPath);
            },
            OnBatchReady = (batch, _) => { if (batch.HasAddonListChange) received.Enqueue(batch); return Task.CompletedTask; },
        };
        var running = watcher.RunAsync(stop.Token);
        try
        {
            await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"partial.vpk\" \"0\"\n}\n");
            await WaitUntilAsync(() => received.FirstOrDefault(b => b.AddonListSha256 is null), TimeSpan.FromSeconds(5), ct);
            Assert.Null(Assert.Single(received).AddonListSha256);
        }
        finally { await stop.CancelAsync(); await running; }
    }

    [Fact]
    public async Task Desktop_cancellation_does_not_process_unobserved_changes_on_shutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(_installA, pollInterval: TimeSpan.FromMinutes(1))
        {
            OnBatchReady = (_, _) => throw new InvalidOperationException("Unexpected batch"),
        };
        var running = watcher.RunAsync(stop.Token);
        await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        File.WriteAllText(Path.Combine(_installA.AddonsRoot, "after.vpk"), "after");
        File.Delete(_installA.AddonListPath);
        await stop.CancelAsync();
        var summary = await running.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, summary.AddonListChangeCount);
        Assert.Empty(summary.CreatedPaths);
    }

    [Fact]
    public async Task Late_addons_root_and_watcher_error_both_reattach_and_observe_directory_replaced_by_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        Directory.Delete(_installA.AddonsRoot, recursive: true);
        var batches = new ConcurrentQueue<AddonWatchBatch>();
        var attached = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(_installA, pollInterval: TimeSpan.FromMilliseconds(40),
            reconcileInterval: TimeSpan.FromMinutes(1), stableRoundsRequired: 1)
        {
            Live = line =>
            {
                if (line.StartsWith($"[watch] 监听 {_installA.AddonsRoot}", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref attached);
            },
            OnBatchReady = (batch, _) => { batches.Enqueue(batch); return Task.CompletedTask; },
        };
        var run = watcher.RunAsync(stop.Token);
        try
        {
            await watcher.ReadyTask.WaitAsync(timeout, ct);
            var path = Path.Combine(_installA.AddonsRoot, "same.vpk");
            Directory.CreateDirectory(path);
            await WaitUntilAsync(() => Volatile.Read(ref attached) != 0 ? "attached" : null, timeout, ct);
            var beforeError = Volatile.Read(ref attached);
            watcher.NotifyWatcherErrorForTest();
            await WaitUntilAsync(() => batches.FirstOrDefault(b => b.HasOverflowRescan), timeout, ct);
            Assert.True(Volatile.Read(ref attached) > beforeError);

            Directory.Delete(path);
            File.WriteAllText(path, "mod");
            await WaitUntilAsync(() => batches.FirstOrDefault(b => b.ChangedPaths.Contains("same.vpk")), timeout, ct);
            var beforeMove = Volatile.Read(ref attached);
            MoveWorkshop(_installA.AddonsRoot, Path.Combine(_root, "moved"));
            Directory.CreateDirectory(_installA.AddonsRoot);
            await WaitUntilAsync(() => Volatile.Read(ref attached) > beforeMove ? "recreated" : null, timeout, ct);
            File.WriteAllText(Path.Combine(_installA.AddonsRoot, "again.vpk"), "mod");
            await WaitUntilAsync(() => batches.FirstOrDefault(b => b.ChangedPaths.Contains("again.vpk")), timeout, ct);
        }
        finally { await stop.CancelAsync(); await run; }
    }

    [Fact]
    public async Task Persistent_invalid_addonlist_warns_once_without_acknowledging_then_valid_change_is_delivered()
    {
        var ct = TestContext.Current.CancellationToken;
        var batches = new ConcurrentQueue<AddonWatchBatch>();
        var reader = new AddonListReader();
        var baseline = reader.Read(_installA.AddonListPath).Sha256;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(_installA, pollInterval: TimeSpan.FromMilliseconds(40),
            reconcileInterval: TimeSpan.FromMilliseconds(100))
        {
            OnBatchReady = (batch, _) => { batches.Enqueue(batch); return Task.CompletedTask; },
        };
        var run = watcher.RunAsync(stop.Token);
        try
        {
            await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"bad.vpk\" \"2\"\n}\n");
            var warning = await WaitUntilAsync(() => batches.FirstOrDefault(b => b.HasSourceWarning), TimeSpan.FromSeconds(5), ct);
            Assert.Contains("addonlist.txt", warning.WarningMessage);
            Assert.False(warning.HasAddonListChange);
            Assert.Equal(baseline, warning.AddonListSha256);
            await Task.Delay(300, ct);
            Assert.Single(batches);
            File.WriteAllText(_installA.AddonListPath, "\"AddonList\"\n{\n\"ok.vpk\" \"1\"\n}\n");
            // Keep a cooperating writer open. Observation must still notice the
            // completed edit, while a transaction would need a stable read.
            using var editor = new FileStream(_installA.AddonListPath, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            var valid = await WaitUntilAsync(() => batches.FirstOrDefault(b => b.HasAddonListChange), TimeSpan.FromSeconds(5), ct);
            editor.Dispose();
            Assert.Equal(reader.Read(_installA.AddonListPath).Sha256, valid.AddonListSha256);
        }
        finally { await stop.CancelAsync(); await run; }
    }

    [Fact]
    public async Task AddonWatcher_handles_concurrent_directory_churn_without_collection_race()
    {
        var ct = TestContext.Current.CancellationToken;
        var batches = new ConcurrentQueue<AddonWatchBatch>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var watcher = new AddonWatcher(
            _installA,
            outputPath: null,
            reconcileInterval: TimeSpan.FromMilliseconds(60),
            pollInterval: TimeSpan.FromMilliseconds(25),
            stableRoundsRequired: 1)
        {
            OnBatchReady = (batch, _) =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
        };

        var runTask = watcher.RunAsync(cts.Token);
        await watcher.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 并发高频创建/删除子目录与 VPK 文件，确保 FileSystemWatcher 回调线程与 RunAsync 循环对 _directories 无并发冲突
        var churnTasks = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var sub = Path.Combine(_installA.AddonsRoot, $"sub_{worker}_{i}");
                Directory.CreateDirectory(sub);
                await Task.Delay(5, ct);
                if (Directory.Exists(sub))
                {
                    Directory.Delete(sub, recursive: true);
                }
            }
        }, ct)).ToArray();

        await Task.WhenAll(churnTasks);
        await File.WriteAllBytesAsync(Path.Combine(_installA.AddonsRoot, "after_churn.vpk"), new byte[64], ct);

        var finalBatch = await WaitUntilAsync(
            () => batches.FirstOrDefault(b => b.ChangedPaths.Any(p => p.Equals("after_churn.vpk", StringComparison.OrdinalIgnoreCase))),
            TimeSpan.FromSeconds(6),
            ct);
        Assert.True(finalBatch.HasVpkChanges);

        cts.Cancel();
        var summary = await runTask;
        Assert.NotNull(summary);
    }

    [Fact]
    public async Task AddonWatchController_DisposeAsync_is_idempotent_and_safe_under_concurrent_lifecycle_calls()
    {
        var ct = TestContext.Current.CancellationToken;
        var controller = new AddonWatchController(
            reconcileInterval: TimeSpan.FromMilliseconds(200),
            pollInterval: TimeSpan.FromMilliseconds(40),
            stableRoundsRequired: 1);

        await controller.SwitchInstallationAsync(_installA, ct);
        Assert.True(controller.IsWatching);

        // 并发触发多次 DisposeAsync + SwitchInstallationAsync + StopAsync + Acknowledge，绝不抛 ObjectDisposedException
        var concurrentCalls = new List<Task>
        {
            controller.DisposeAsync().AsTask(),
            controller.DisposeAsync().AsTask(),
            controller.StopAsync(),
            controller.SwitchInstallationAsync(_installB, ct),
            Task.Run(() => controller.AcknowledgeLoadedAddonListSha256(_installA.InstallRoot, "DEADBEEF"), ct),
        };
        await Task.WhenAll(concurrentCalls);

        // 释放后再次调用全部生命周期方法仍严格幂等、不抛异常
        await controller.DisposeAsync();
        await controller.StopAsync();
        await controller.SwitchInstallationAsync(_installA, ct);
        controller.AcknowledgeLoadedAddonListSha256(_installA.InstallRoot, "CAFEBABE");

        Assert.False(controller.IsWatching);
        Assert.Null(controller.ActiveNormalizedInstallRoot);

        // 所有 OS 监听句柄均已释放，目录可立即删除
        Directory.Delete(_installA.InstallRoot, recursive: true);
        Assert.False(Directory.Exists(_installA.InstallRoot));
    }

    [Fact]
    public async Task A_failed_output_open_faults_readiness_instead_of_leaving_callers_waiting()
    {
        var blocker = Path.Combine(_root, "occupied");
        File.WriteAllText(blocker, "occupied");
        await using var watcher = new AddonWatcher(_installA, Path.Combine(blocker, "out.jsonl"));
        await Assert.ThrowsAnyAsync<IOException>(() => watcher.RunAsync(TestContext.Current.CancellationToken));
        Assert.True(watcher.ReadyTask.IsFaulted);
        await Assert.ThrowsAnyAsync<IOException>(() => watcher.ReadyTask);
    }

    [Fact]
    public void Manager_temporary_names_are_filtered_but_ordinary_tmp_files_are_preserved()
    {
        const string id = "2ee6cebbbf15494a8353cffa54c60f81";
        Assert.True(AddonWatcher.IsManagerTempPath($"workshop/.123.{id}.dl.tmp"));
        Assert.True(AddonWatcher.IsManagerTempPath($"test.vpk.{id}.tmp"));
        Assert.True(AddonWatcher.IsManagerTempPath($"test.vpk.restore-{id}.tmp"));
        Assert.False(AddonWatcher.IsManagerTempPath("a.vpk.download.tmp"));
        Assert.False(AddonWatcher.IsManagerTempPath($"readme.{id}.tmp"));
    }
}
