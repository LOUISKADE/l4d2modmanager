using System.Diagnostics;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;

namespace L4D2Mods.Infrastructure.Indexing;

/// <summary>索引里已知的一条 MOD 的最小状态。</summary>
public readonly record struct KnownMod(
    string Fingerprint,
    bool? Enabled,
    string? DirectoryDigest,
    long Epoch,
    string? Problem = null,
    bool StaleTitle = false,
    ModSource Source = ModSource.Unknown,
    string? PreviewPath = null);

/// <summary>
/// F05 增量索引的编排：枚举磁盘 → 与库里的指纹比对 → 只解析变化的包 → 一次事务写回。
///
/// 三条不变量：
/// 1. 元数据指纹只依赖文件名、大小、修改时间，不读内容，所以「没变的包」零解析。
/// 2. 只在 addonlist 里的启停变化时，只 UPDATE 一列，不重解析 VPK。
/// 3. 每次运行带一个单调递增的 epoch；旧代数的写入会被 SQL 条件拒绝，
///    迟到的结果不可能覆盖更新的结果。
///
/// 元数据指纹有已知漏判条件（同长度 + 同 mtime 换版）。要覆盖它，
/// 用 <c>verifyDigests</c> 读 VPK 目录做二次确认 —— 它能发现条目增减与声明 CRC 变化，
/// 但「正文被改且 CRC 字段未同步」仍然只能靠重算正文发现。
/// </summary>
public sealed class IncrementalIndexer
{
    private static long _lastEpoch;

    private readonly ModScanner _scanner;
    private readonly IndexStore _store;
    private readonly AddonListReader _addonListReader = new();

    public IncrementalIndexer(IndexStore store, ModScanner? scanner = null)
    {
        _store = store;
        _scanner = scanner ?? new ModScanner();
    }

    /// <summary>生成一个单调递增的写入代数。</summary>
    public static long NextEpoch()
    {
        var candidate = DateTime.UtcNow.Ticks;
        while (true)
        {
            var last = Interlocked.Read(ref _lastEpoch);
            var next = Math.Max(candidate, last + 1);
            if (Interlocked.CompareExchange(ref _lastEpoch, next, last) == last)
            {
                return next;
            }
        }
    }

    /// <param name="verifyDigests">
    /// true 时对「元数据没变」的包也读一遍 VPK 目录并比目录摘要。
    /// 能抓到「同长度同 mtime 换版」，代价是每个包都要打开 VPK。
    /// </param>
    public IncrementalScanResult Index(
        GameInstallation installation,
        bool verifyDigests = false,
        CancellationToken cancellationToken = default) =>
        Index(
            installation,
            verifyDigests,
            preDiscovered: null,
            preReadAddonList: null,
            maxDegreeOfParallelism: 1,
            cancellationToken: cancellationToken);

    /// <summary>
    /// 增量索引扩展重载：支持复用调用方已完成的目录发现与配置读取结果（消除重复枚举），
    /// 并支持受控并行度（<paramref name="maxDegreeOfParallelism"/>，仅并行执行只读 VPK 解析，写库仍严格单线程单事务）。
    /// </summary>
    public IncrementalScanResult Index(
        GameInstallation installation,
        bool verifyDigests,
        ModDiscoveryResult? preDiscovered,
        AddonListDocument? preReadAddonList = null,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        var diagnostics = new List<string>();
        var installId = _store.EnsureInstallation(installation);

        var discovery = preDiscovered ?? _scanner.DiscoverDetailed(installation, diagnostics);
        var groups = discovery.Groups;
        var known = _store.LoadFingerprints(installId);

        var addonList = preReadAddonList ?? _addonListReader.Read(installation.AddonListPath);
        diagnostics.Add(addonList.Exists
            ? $"addonlist.txt {addonList.Entries.Count} 条, sha256={Trunc(addonList.Sha256)}"
            : "addonlist.txt 不存在");

        // addonlist.txt 读不全时（游戏正在写、文件被锁、解析异常、或突然变空但库里有历史），
        // 绝不能把整库的 enabled 冲成 null。宁可本轮标记「未知」，保留上次的完整快照。
        var enabledTrustworthy =
            addonList.Exists
            && addonList.Problem is null
            && (addonList.Entries.Count > 0 || known.Count == 0);

        if (!enabledTrustworthy)
        {
            var reason = !addonList.Exists
                ? "文件不存在"
                : addonList.Problem is not null
                    ? "解析异常：" + addonList.Problem
                    : "条目为空但库里有历史";
            diagnostics.Add($"addonlist.txt 本轮不可信（{reason}），保留库中已有的启停状态，不按本轮结果覆盖。");
        }

        var fingerprints = new string[groups.Count];
        var knownFlags = new bool[groups.Count];
        var statUnchangedFlags = new bool[groups.Count];
        var oldRecords = new KnownMod[groups.Count];
        var previewPaths = new string?[groups.Count];
        var inspectIndices = new List<int>();

        for (var i = 0; i < groups.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[i];
            var fp = group.StatFingerprint;
            fingerprints[i] = fp;
            if (known.TryGetValue(group.Key, out var old))
            {
                knownFlags[i] = true;
                oldRecords[i] = old;
                // Migrate the old undifferentiated text/error result once. An unchanged
                // file must not carry a stale diagnosis across a client upgrade.
                statUnchangedFlags[i] = old.Fingerprint == fp && !old.StaleTitle &&
                    old.Problem != Vpk.ArchiveHeaderSniffer.LegacyTextProblem;
            }

            if (!statUnchangedFlags[i] || verifyDigests)
            {
                inspectIndices.Add(i);
            }
            else
            {
                // 预览图可以独立增删。复用 VPK 时也要查找图片，避免在写库事务中访问文件系统。
                previewPaths[i] = ModScanner.FindPreview(group.Primary);
            }
        }

        // 只读解析阶段：严格隔离每个 VPK 的 ValvePak.Package，绝不并发碰 SQLite 连接
        var inspectedEntries = new ModEntry?[groups.Count];
        var perGroupDiagnostics = new List<string>?[groups.Count];
        var parallelism = Math.Clamp(maxDegreeOfParallelism, 1, 8);

        if (parallelism > 1 && inspectIndices.Count > 1)
        {
            Parallel.For(
                0,
                inspectIndices.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                idx =>
                {
                    InspectGroup(inspectIndices[idx]);
                });
        }
        else
        {
            foreach (var groupIdx in inspectIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InspectGroup(groupIdx);
            }
        }

        void InspectGroup(int index)
        {
            var diagnosticsForGroup = statUnchangedFlags[index] ? null : new List<string>();
            inspectedEntries[index] = _scanner.Inspect(
                groups[index], installation, addonList, diagnosticsForGroup, cancellationToken);
            perGroupDiagnostics[index] = diagnosticsForGroup;
        }

        var epoch = _store.AllocateEpoch();

        var inspected = 0;
        var parseSucceeded = 0;
        var parseFailed = 0;
        var reused = 0;
        var digestVerified = 0;
        var digestBaseline = 0;
        var digestMismatched = 0;
        var added = 0;
        var updated = 0;
        var enabledOnlyUpdates = 0;
        var rejected = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 写库阶段：严格单线程单事务按原始分组顺序提交
        using (var tx = _store.BeginTransaction())
        {
            for (var i = 0; i < groups.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var group = groups[i];
                seen.Add(group.Key);

                var fingerprint = fingerprints[i];
                var knownThis = knownFlags[i];
                var old = oldRecords[i];
                var statUnchanged = statUnchangedFlags[i];

                if (perGroupDiagnostics[i] is { Count: > 0 } localDiags)
                {
                    diagnostics.AddRange(localDiags);
                }

                if (statUnchanged)
                {
                    ModEntry? verified = null;

                    if (verifyDigests)
                    {
                        // 读目录做二次确认。这是「读所有目录」的成本，与解析正文无关。
                        digestVerified++;
                        verified = inspectedEntries[i];

                        var actual = verified?.Vpk?.DirectoryDigest;
                        if (string.IsNullOrEmpty(old.DirectoryDigest))
                        {
                            // 旧库没有历史摘要可比：这是建立基线，不是发现不一致。
                            digestBaseline++;

                            // 两个文件都可能读不出目录，但错误页换成文本时诊断已不同。
                            if (string.IsNullOrEmpty(actual) && verified?.Problem == old.Problem)
                            {
                                verified = null;
                            }
                        }
                        else if (!string.Equals(actual, old.DirectoryDigest, StringComparison.Ordinal)
                            || verified?.Problem != old.Problem)
                        {
                            digestMismatched++;
                            diagnostics.Add(
                                $"{group.Key}: 元数据未变但目录摘要不同（库={Trunc(old.DirectoryDigest)} 实测={Trunc(actual)}），已重新索引。");
                        }
                        else
                        {
                            verified = null;
                        }
                    }

                    if (verified is null)
                    {
                        var preview = verifyDigests ? inspectedEntries[i]!.PreviewImagePath : previewPaths[i];
                        if (preview != old.PreviewPath)
                            _store.UpdatePreviewPath(installId, group.Key, old.Epoch, preview, tx);

                        // 本轮 addonlist 不可信时仍保留上次启停状态。
                        if (enabledTrustworthy)
                        {
                            var listedState = addonList.Find(group.RelativeKey)?.Enabled;
                            if (listedState != old.Enabled)
                            {
                                _store.UpdateEnabled(installId, group.Key, listedState, tx);
                                enabledOnlyUpdates++;
                            }
                        }

                        reused++;
                        continue;
                    }

                    // 目录复核发现问题：按更新处理
                    var id = _store.Upsert(installId, verified, fingerprint, epoch, tx, preserveEnabled: !enabledTrustworthy);
                    if (id < 0)
                    {
                        rejected++;
                        continue;
                    }

                    // Same size/time does not imply the old resource list is still valid.
                    // Evict inside the same transaction as the corrected MOD record.
                    _store.InvalidateEntryCache(installId, group.Key, tx);
                    inspected++;
                    CountParse(verified, ref parseSucceeded, ref parseFailed);
                    updated++;
                    continue;
                }

                var mod = inspectedEntries[i]!;
                inspected++;
                CountParse(mod, ref parseSucceeded, ref parseFailed);

                var modId = _store.Upsert(installId, mod, fingerprint, epoch, tx, preserveEnabled: !enabledTrustworthy);
                if (modId < 0)
                {
                    rejected++;
                    continue;
                }

                if (knownThis)
                {
                    updated++;
                }
                else
                {
                    added++;
                }
            }

            tx.Commit();
        }

        // 改名工坊包也会使用 local: 文件键。是否允许移除取决于磁盘来源，不取决于键名。
        var stale = new List<string>();
        var skippedStaleRemovals = 0;
        foreach (var (key, previous) in known)
        {
            if (seen.Contains(key)) continue;
            if (discovery.IsSourceComplete(previous.Source)) stale.Add(key);
            else skippedStaleRemovals++;
        }
        if (skippedStaleRemovals > 0)
        {
            diagnostics.Add(
                $"{skippedStaleRemovals} 个旧条目所在来源目录本轮不完整（缺失/枚举失败），已跳过删除，保留库中记录。");
        }

        var removed = stale.Count > 0 ? _store.Remove(installId, stale, epoch) : 0;

        if (enabledOnlyUpdates > 0)
        {
            diagnostics.Add($"{enabledOnlyUpdates} 个包只更新了启停状态（未重解析 VPK）。");
        }

        if (removed > 0)
        {
            diagnostics.Add($"{removed} 个条目在磁盘上已消失，已从索引删除。");
        }

        if (rejected > 0)
        {
            diagnostics.Add($"{rejected} 次写入因代数较旧被拒绝（防止旧结果覆盖新结果）。");
        }

        sw.Stop();
        return new IncrementalScanResult
        {
            Inspected = inspected,
            ParseSucceeded = parseSucceeded,
            ParseFailed = parseFailed,
            Reused = reused,
            DigestVerified = digestVerified,
            DigestBaselineEstablished = digestBaseline,
            DigestMismatched = digestMismatched,
            Added = added,
            Updated = updated,
            Removed = removed,
            RejectedStaleWrites = rejected,
            Elapsed = sw.Elapsed,
            IndexedUtc = DateTimeOffset.UtcNow,
            Diagnostics = diagnostics,
        };
    }

    private static void CountParse(ModEntry mod, ref int succeeded, ref int failed)
    {
        if (mod.Problem is null)
        {
            succeeded++;
        }
        else
        {
            failed++;
        }
    }

    private static string Trunc(string? value) =>
        string.IsNullOrEmpty(value) ? "?" : value.Length <= 12 ? value : value[..12];
}
