using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;

namespace L4D2Mods.Infrastructure.Optimization;

public sealed record VpkBundleManifest
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public required IReadOnlyList<string> BundleFileNames { get; init; }
    public required IReadOnlyList<string> BundledSourceAddonKeys { get; init; }
    public Dictionary<string, string> SourceDigests { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> BundleDigests { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> BundleIdentities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> InsertedConfigLines { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int TotalEntryCount { get; init; }
    public long TotalBundleBytes { get; init; }
}

public sealed record VpkBundleCandidate
{
    public required string AddonListKey { get; init; }
    public required string VpkPath { get; init; }
    public required long Bytes { get; init; }
    public required int EntryCount { get; init; }
    public required int PriorityRank { get; init; }
}

public sealed record VpkBundleStatus
{
    public required bool IsActive { get; init; }
    public required int BundleFileCount { get; init; }
    public required int ConsolidatedModCount { get; init; }
    public IReadOnlySet<string>? SourceKeys { get; init; }
    public bool AllPartsActive { get; init; }
    public required int EligibleCandidateCount { get; init; }
    public required long EligibleCandidateBytes { get; init; }
    public required string Summary { get; init; }
}

/// <summary>Only the reviewed versions of the changed originals may be enabled.</summary>
public sealed record UpdatedBundleReview(string Installation, string Manifest, string Config, string Keys, string Fingerprint);

public sealed record VpkBundleOperationResult
{
    public required bool Success { get; init; }
    public UpdatedBundleReview? UpdatedOriginals { get; init; }
    public int BundleFileCount { get; init; }
    public int ConsolidatedModCount { get; init; }
    public int TotalEntryCount { get; init; }
    public long TotalBundleBytes { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 目标 2 核心突破：外观/音效小包 VPK 智能合包加速引擎（Pack Consolidator）。
///
/// 原理：当玩家启用数十甚至上百个零散贴图/模型/音效小 VPK 时，L4D2 的 Source 引擎
/// CFileSystem 搜索路径链变得极长，启动挂载和进图读取显著变慢。
/// 本服务按 <c>addonlist.txt</c> 生效优先级，把安全的纯外观/音效/模型小包（排除含地图/任务/脚本/配置逻辑的包）
/// 以流式写入合并为 1~N 个顺序读取大包 <c>_02_l4d2mods_bundle_01.vpk</c>（单卷上限 1.5 GiB，绝不修改任何原 VPK），
/// 在 <c>addonlist.txt</c> 中启用合包并停用被合入的碎片源包；随时可一键拆包 100% 复原。
/// </summary>
public sealed class VpkBundleService
{
    public const long DefaultMaxSingleSourceBytes = 150L * 1024 * 1024; // 150 MB
    public const long DefaultMaxChunkBytes = 1536L * 1024 * 1024;       // 1.5 GiB per bundle chunk

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _workRoot;
    private readonly PluginWriteSpace _space;

    public VpkBundleService(string? workRoot = null, Persistence.IDiskSpaceProbe? diskSpaceProbe = null)
    {
        _space = new PluginWriteSpace(diskSpaceProbe);
        _workRoot = string.IsNullOrWhiteSpace(workRoot)
            ? Persistence.AppDataPaths.RootDirectory
            : Path.GetFullPath(workRoot);
    }

    public string ResolveManifestPath(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return Path.Combine(_workRoot, $"vpk_bundle_manifest.{hash}.json");
    }

    public static bool IsSafeCosmeticBundleEntryPath(string normalizedPath)
    {
        ArgumentNullException.ThrowIfNull(normalizedPath);
        var lower = normalizedPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        var ext = Path.GetExtension(lower);

        // 任何地图、战役任务、玩法脚本、cfg 配置都不参与自动合包，确保零逻辑风险
        if (lower.StartsWith("maps/", StringComparison.Ordinal)
            || lower.StartsWith("missions/", StringComparison.Ordinal)
            || lower.StartsWith("scripts/", StringComparison.Ordinal)
            || lower.StartsWith("cfg/", StringComparison.Ordinal)
            || lower.StartsWith("console/", StringComparison.Ordinal)
            || ext is ".bsp" or ".nav" or ".nut" or ".cfg")
        {
            return false;
        }

        return true;
    }

    public IReadOnlyList<VpkBundleCandidate> FindEligibleCandidates(
        GameInstallation installation,
        long maxSingleSourceBytes = DefaultMaxSingleSourceBytes) =>
        AnalyzeEligibleCandidates(installation, maxSingleSourceBytes).Candidates;

    private sealed record IndexedSource(CachedMod Mod, IReadOnlyList<VpkEntryRef> Entries);

    // Keep the exact files examined by the eligibility pass open until the manifest commits.
    // Ordinary status scans never retain packages or compute payload digests.
    private sealed class BundleInputs : IDisposable
    {
        internal readonly Dictionary<string, (Package Package, FileStream Source)> Files = new(StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            foreach (var (package, source) in Files.Values)
            {
                package.Dispose();
                source.Dispose();
            }
        }
    }

    internal Action? AfterEligibilityCheck { get; init; }

    private (List<VpkBundleCandidate> Candidates, int SkippedStagedProxyCount, int SkippedPriorityConflictCount) AnalyzeEligibleCandidates(
        GameInstallation installation,
        long maxSingleSourceBytes, IReadOnlySet<string>? previousSources = null, AddonListDocument? captured = null,
        IReadOnlyDictionary<string, IndexedSource>? indexed = null, BundleInputs? inputs = null)
    {
        var config = captured ?? new AddonListReader().Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return (new List<VpkBundleCandidate>(), 0, 0);
        }

        var unbundledOccupiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tentative = new List<(VpkBundleCandidate Candidate, HashSet<string> Paths)>();
        var skippedStagedProxy = 0;

        for (var i = 0; i < config.Entries.Count; i++)
        {
            var entry = config.Entries[i];
            if (!entry.Enabled && previousSources?.Contains(entry.NormalizedKey) != true) continue;
            if (!IsSourceKey(entry.Key)) continue;

            var fullPath = Path.GetFullPath(Path.Combine(installation.AddonsRoot, entry.Key.Replace('/', '\\')));
            var isStagedProxy = LocalStagingService.IsStagedProxyFileName(entry.Key);
            var isSplitVolume = fullPath.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase);
            FileStream? pinned = null;
            Package? pkg = null;
            try
            {
                long bytes;
                var entryCount = 0;
                var allSafe = true;
                var hasExternalArchive = false;
                var nonMetaPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AnalyzePath(string? path)
                {
                    entryCount++;
                    var p = (path ?? "").Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(p)) return;
                    if (!IsSafeCosmeticBundleEntryPath(p)) allSafe = false;
                    if (!IsPackageRootMetadata(p.ToLowerInvariant())) nonMetaPaths.Add(p);
                }

                if (indexed is not null)
                {
                    if (!indexed.TryGetValue(entry.NormalizedKey, out var source)) continue;
                    bytes = source.Mod.TotalBytes;
                    hasExternalArchive = source.Mod.Shape != ModPackageShape.SingleFile;
                    foreach (var resource in source.Entries) AnalyzePath(resource.Path);
                }
                else
                {
                    var fi = new FileInfo(fullPath);
                    if (!fi.Exists) continue;
                    if (inputs is not null)
                    {
                        if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        pinned = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    bytes = pinned?.Length ?? fi.Length;
                    pkg = Package.Open(fullPath, StringComparison.OrdinalIgnoreCase);
                    if (pkg.Entries is null) continue;
                    foreach (var (_, list) in pkg.Entries)
                    foreach (var pe in list)
                    {
                        if (pe.ArchiveIndex != 0x7FFF) hasExternalArchive = true;
                        AnalyzePath(pe.GetFullPath());
                    }
                }
                if (isStagedProxy) skippedStagedProxy++;
                var withinSizeLimit = bytes > 0 && bytes <= maxSingleSourceBytes;

                // R-02：跳过本地化硬链接代理 _lm_<id>.vpk（它只是原工坊 VPK 的别名，合包会导致双重代理状态损坏）
                var eligible = !isStagedProxy
                               && !isSplitVolume
                               && withinSizeLimit
                               && allSafe
                               && !hasExternalArchive
                               && entryCount > 0
                               && nonMetaPaths.Count > 0;

                if (eligible)
                {
                    if (inputs is not null)
                    {
                        inputs.Files.Add(entry.Key, (pkg!, pinned!));
                        pkg = null;
                        pinned = null;
                    }
                    tentative.Add((new VpkBundleCandidate
                    {
                        AddonListKey = entry.Key,
                        VpkPath = fullPath,
                        Bytes = bytes,
                        EntryCount = entryCount,
                        PriorityRank = i,
                    }, nonMetaPaths));
                }
                else
                {
                    // 未合包启用包（含脚本/地图/超大包/分卷包/_lm_ 代理）的全部资源路径纳入占用图，用于 R-03 优先级守恒检查
                    foreach (var p in nonMetaPaths)
                    {
                        unbundledOccupiedPaths.Add(p);
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
            {
                // 坏包跳过
            }
            finally
            {
                pkg?.Dispose();
                pinned?.Dispose();
            }
        }

        // R-03 不动点闭包：任何与未合包启用 MOD 共享资源路径的候选包都不得自动合包（将其移出并把其路径加入占用图，循环至收敛），
        // 确保最终合包集合 S 与全部未合包启用集合 U 的资源路径严格不相交，100% 保持相对优先级无损。
        var skippedPriorityConflict = 0;
        bool removedAny;
        do
        {
            removedAny = false;
            for (var i = tentative.Count - 1; i >= 0; i--)
            {
                if (tentative[i].Paths.Any(unbundledOccupiedPaths.Contains))
                {
                    foreach (var p in tentative[i].Paths)
                    {
                        unbundledOccupiedPaths.Add(p);
                    }

                    if (inputs is not null && inputs.Files.Remove(tentative[i].Candidate.AddonListKey, out var file))
                    {
                        file.Package.Dispose();
                        file.Source.Dispose();
                    }
                    tentative.RemoveAt(i);
                    skippedPriorityConflict++;
                    removedAny = true;
                }
            }
        } while (removedAny);

        var candidates = tentative
            .Select(x => x.Candidate)
            .OrderBy(c => c.PriorityRank)
            .ToList();

        return (candidates, skippedStagedProxy, skippedPriorityConflict);
    }

    public VpkBundleStatus InspectStatus(GameInstallation installation) =>
        InspectStatusCore(installation, new AddonListReader().Read(installation.AddonListPath), null);

    /// <summary>Only for the diagnostic panel. A real build always reopens and verifies each source.</summary>
    internal VpkBundleStatus InspectScanResult(GameInstallation installation, AddonListDocument baseline,
        IReadOnlyList<CachedMod> mods, IReadOnlyDictionary<string, IReadOnlyList<VpkEntryRef>> entries)
    {
        var sources = new Dictionary<string, IndexedSource>(StringComparer.Ordinal);
        foreach (var mod in mods)
        {
            if (mod.Problem is not null || string.IsNullOrWhiteSpace(mod.AddonListKey)
                || !entries.TryGetValue(mod.StableKey, out var resources)) continue;
            sources.TryAdd(AddonListDocument.Normalize(mod.AddonListKey), new IndexedSource(mod, resources));
        }
        return InspectStatusCore(installation, baseline, sources);
    }

    private VpkBundleStatus InspectStatusCore(GameInstallation installation, AddonListDocument config,
        IReadOnlyDictionary<string, IndexedSource>? indexed)
    {
        var manifest = LoadManifest(installation);

        var sourceKeys = manifest?.BundledSourceAddonKeys.Select(AddonListDocument.Normalize).ToHashSet(StringComparer.Ordinal);
        if (manifest is not null)
        {
            var activeBundles = manifest.BundleFileNames
                .Where(name => File.Exists(Path.Combine(installation.AddonsRoot, name))
                               && config.Find(name)?.Enabled == true)
                .ToList();
            if (activeBundles.Count > 0)
            {
                return new VpkBundleStatus
                {
                    IsActive = true,
                    SourceKeys = sourceKeys,
                    AllPartsActive = activeBundles.Count == manifest.BundleFileNames.Count,
                    BundleFileCount = activeBundles.Count,
                    ConsolidatedModCount = manifest.BundledSourceAddonKeys.Count,
                    EligibleCandidateCount = 0,
                    EligibleCandidateBytes = manifest.TotalBundleBytes,
                    Summary = $"合包加速生效中：已将 {manifest.BundledSourceAddonKeys.Count} 个外观/音效小包合并为 {activeBundles.Count} 个大包（{manifest.TotalBundleBytes / 1024.0 / 1024.0:F1} MB），大幅缩短搜索链；随时可一键拆包还原。",
                };
            }
        }

        var (candidates, skippedStaged, skippedPriority) = AnalyzeEligibleCandidates(installation, DefaultMaxSingleSourceBytes, captured: config, indexed: indexed);
        var totalBytes = candidates.Sum(c => c.Bytes);
        var noteParts = new List<string>();
        if (skippedStaged > 0) noteParts.Add($"已自动排除 {skippedStaged} 个本地硬链接代理");
        if (skippedPriority > 0) noteParts.Add($"已保留 {skippedPriority} 个与未合包 MOD 共享路径的小包以防优先级变化");
        var extraNote = noteParts.Count > 0 ? $"（{string.Join("，", noteParts)}）" : string.Empty;

        return new VpkBundleStatus
        {
            IsActive = false,
            SourceKeys = sourceKeys,
            BundleFileCount = 0,
            ConsolidatedModCount = 0,
            EligibleCandidateCount = candidates.Count,
            EligibleCandidateBytes = totalBytes,
            Summary = candidates.Count >= 3
                ? $"检测到 {candidates.Count} 个纯外观/音效/模型小包（共 {totalBytes / 1024.0 / 1024.0:F1} MB）可一键合包为 1~2 个顺序读取大包，缩短引擎挂载链{extraNote}。"
                : $"当前仅有 {candidates.Count} 个可安全合包的外观小包（建议至少 3 个以上再合包）{extraNote}。",
        };
    }

    /// <summary>
    /// 按 <c>addonlist.txt</c> 优先级流式合并所有安全的外观/音效小包。
    /// 重建时先生成并验证新包，旧包和清单在提交完成前始终可还原。
    /// </summary>
    public VpkBundleOperationResult BuildBundles(
        GameInstallation installation,
        bool requireGameStopped = true,
        long maxSingleSourceBytes = DefaultMaxSingleSourceBytes,
        long maxChunkBytes = DefaultMaxChunkBytes,
        CancellationToken cancellationToken = default) =>
        BuildBundlesInternal(installation, requireGameStopped, maxSingleSourceBytes, maxChunkBytes, beforeSaveManifest: null, cancellationToken);

    internal VpkBundleOperationResult BuildBundlesInternal(
        GameInstallation installation,
        bool requireGameStopped,
        long maxSingleSourceBytes,
        long maxChunkBytes,
        Action? beforeSaveManifest,
        CancellationToken cancellationToken)
    {
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = "L4D2 正在运行，请先退出游戏后再执行 VPK 合包加速。",
            };
        }

        using var writeLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "vpk_bundle.lock"), "vpk-bundle-build");
        if (!writeLock.IsHeld)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"另一个 VPK 合包操作正在进行（持有者：{writeLock.OwnerInfo}），请稍候重试。",
            };
        }

        // R-01 预检：在改动任何文件或配置之前，先确认清单路径未被目录占用且工作目录可写
        var manifestPath = ResolveManifestPath(installation);
        if (Directory.Exists(manifestPath))
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"无法写入合包清单：目标路径被目录占用（{manifestPath}），本次未改动配置或 MOD 文件。",
            };
        }

        var config = new AddonListReader().Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
            return new VpkBundleOperationResult { Success = false, Error = config.Problem ?? "缺少 addonlist.txt。" };
        LibraryStamp? manifestBefore;
        try { manifestBefore = LibraryStamp.Read(manifestPath); }
        catch (Exception ex) { return new VpkBundleOperationResult { Success = false, Error = ex.Message }; }
        var existing = LoadManifest(installation);
        if (existing is null && manifestBefore is not null)
            return new VpkBundleOperationResult { Success = false, Error = "合包清单异常，请先恢复清单备份。" };

        // After disabling the bundle, the current account's individual choices
        // take precedence over the former owner's bundle membership.
        var previous = existing is not null && existing.BundleFileNames.Any(name => config.Find(name)?.Enabled == true)
            ? existing.BundledSourceAddonKeys.Select(AddonListDocument.Normalize).ToHashSet(StringComparer.Ordinal)
            : null;
        if (previous?.Any(key => !File.Exists(Path.Combine(installation.AddonsRoot, key))
            || config.Find(key) is null) == true)
            return new VpkBundleOperationResult { Success = false, Error = "部分原始 MOD 或配置条目已缺失，已保留旧合包。" };

        using var inputs = new BundleInputs();
        var (candidates, skippedStaged, skippedPriority) =
            AnalyzeEligibleCandidates(installation, maxSingleSourceBytes, previous, config, inputs: inputs);
        if (candidates.Count < 2)
        {
            var reasons = new List<string>();
            if (skippedStaged > 0) reasons.Add($"跳过 {skippedStaged} 个本地硬链接代理");
            if (skippedPriority > 0) reasons.Add($"跳过 {skippedPriority} 个与未合包 MOD 存在路径重叠的小包以保持优先级");
            var reasonText = reasons.Count > 0 ? $"（已{string.Join("、", reasons)}）" : string.Empty;
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"仅找到 {candidates.Count} 个可安全合包的外观/音效小包（至少需要 2 个）{reasonText}，无需合包。",
            };
        }

        using var transaction = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.Bundle, requireGameStopped);
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var identities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            AfterEligibilityCheck?.Invoke();
            // 按优先级高→低遍历候选包，去重合并条目（高优先级胜出），跳过包级元数据 addoninfo/addonimage
            var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var chunks = new List<List<VpkStreamingSource>>();
            var currentChunk = new List<VpkStreamingSource>();
            long currentChunkBytes = 0;
            var bundledKeys = new List<string>();

            foreach (var cand in candidates.OrderBy(c => c.PriorityRank))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (pkg, source) = inputs.Files[cand.AddonListKey];
                if (pkg.Entries is null) continue;

                var addedFromThisMod = 0;
                foreach (var (_, entries) in pkg.Entries)
                {
                    foreach (var pe in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var normPath = (pe.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                        if (string.IsNullOrEmpty(normPath)) continue;
                        if (IsPackageRootMetadata(normPath)) continue;
                        if (!claimedPaths.Add(normPath)) continue;

                        var length = ValvePakVpkReader.CheckedEntryLength(pe);
                        if (length > cand.Bytes) throw new InvalidDataException("合包条目长度超过源文件大小。");
                        if (currentChunk.Count > 0 && currentChunkBytes + length > maxChunkBytes)
                        {
                            chunks.Add(currentChunk);
                            currentChunk = new List<VpkStreamingSource>();
                            currentChunkBytes = 0;
                        }

                        var capturedPkg = pkg;
                        var capturedEntry = pe;
                        currentChunk.Add(new VpkStreamingSource
                        {
                            EntryPath = normPath,
                            Length = length,
                            KnownCrc32 = pe.CRC32,
                            OpenRead = () => capturedPkg.OpenEntryStream(capturedEntry),
                        });
                        currentChunkBytes += length;
                        addedFromThisMod++;
                    }
                }

                if (addedFromThisMod > 0)
                {
                    bundledKeys.Add(cand.AddonListKey);
                    sources[cand.AddonListKey] = Convert.ToHexString(SHA256.HashData(source));
                }
            }

            if (currentChunk.Count > 0)
            {
                chunks.Add(currentChunk);
            }

            if (chunks.Count == 0 || bundledKeys.Count < 2)
            {
                return new VpkBundleOperationResult
                {
                    Success = false,
                    Error = "未收集到足够的可合并资源条目，已取消合包。",
                };
            }

            // Rebuilding can return excluded members to normal loading. Never enable
            // a changed member (for example a new script) without the unpack review.
            var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (previous is not null && existing is not null)
            {
                foreach (var key in existing.BundledSourceAddonKeys)
                {
                    var entry = config.Find(key)!;
                    if (sources.ContainsKey(entry.Key) || entry.Enabled) continue;
                    if (existing.SchemaVersion == 2 &&
                        LibraryStamp.Read(Path.Combine(installation.AddonsRoot, key))?.Digest != existing.SourceDigests[key])
                        return new VpkBundleOperationResult { Success = false, Error = $"原件已更新且不再参与合包：{key}。请先拆包并核对原件。" };
                    desired[entry.Key] = true;
                }
            }

            // Use the deduplicated plan, including each VPK tree and generated addoninfo.
            long bundleBytes = chunks.Count * 4096L;
            foreach (var entry in chunks.SelectMany(chunk => chunk))
            {
                bundleBytes = Persistence.DiskSpaceEstimator.SaturatingAdd(bundleBytes,
                    entry.Length + 32L + Encoding.UTF8.GetByteCount(entry.EntryPath));
            }
            _space.Check(installation, _workRoot, bundledKeys.Count + chunks.Count, bundleBytes);

            Directory.CreateDirectory(installation.AddonsRoot);
            var bundleFileNames = new List<string>(chunks.Count);
            long totalWrittenBytes = 0;
            int totalEntryCount = 0;

            for (var i = 0; i < chunks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileName = $"{SafehousePluginService.VpkBundlePrefix}{i + 1:D2}.vpk";
                var outPath = Path.Combine(installation.AddonsRoot, fileName);

                var chunkSources = new List<VpkStreamingSource>(chunks[i].Count + 1);
                var addonInfoBytes = new UTF8Encoding(false).GetBytes(
                    "\"AddonInfo\"\r\n" +
                    "{\r\n" +
                    "\taddonSteamAppID\t\t550\r\n" +
                    $"\taddontitle\t\t\"[安全屋加速合包 #{i + 1}] 外观与音效合并包 ({bundledKeys.Count} 项)\"\r\n" +
                    "\taddonversion\t\t\"1.0\"\r\n" +
                    "\taddonauthor\t\t\"L4D2ModManager\"\r\n" +
                    $"\taddondescription\t\"无损合并 {bundledKeys.Count} 个外观/音效小包以缩短引擎挂载链，随时可在管理器一键拆包还原。\"\r\n" +
                    "}\r\n");
                chunkSources.Add(new VpkStreamingSource
                {
                    EntryPath = "addoninfo.txt",
                    Length = (uint)addonInfoBytes.Length,
                    OpenRead = () => new MemoryStream(addonInfoBytes, writable: false),
                });
                chunkSources.AddRange(chunks[i]);

                if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                    throw new IOException("游戏已经启动，未继续合包。");
                var existingOutput = OwnedOutput(existing, outPath, allowLegacyCompare: true);
                long generatedBytes = 0;
                var stamp = transaction.Stage(outPath, staged =>
                {
                    VpkPatchWriter.WriteVpk1Streaming(staged, chunkSources, cancellationToken, overwrite: false);
                    var verify = new ValvePakVpkReader().Read(staged, cancellationToken);
                    if (!verify.Succeeded || verify.EntryCount != chunkSources.Count)
                        throw new IOException($"合包文件 {fileName} 读回校验失败：{verify.Error}");
                    generatedBytes = new FileInfo(staged).Length;
                }, existingOutput);
                if (existingOutput is not null && existing?.SchemaVersion == 1 && stamp.Digest != existingOutput.Digest)
                    throw new IOException($"旧清单没有身份信息，重建结果不同，已保留 {fileName}。请先移走该文件核对。");
                outputs[fileName] = stamp.Digest;
                if (stamp.Identity is not null) identities[fileName] = stamp.Identity;
                bundleFileNames.Add(fileName);
                totalWrittenBytes += generatedBytes;
                totalEntryCount += chunks[i].Count;
            }

            var manifest = new VpkBundleManifest
            {
                SchemaVersion = 2,
                SourceDigests = sources,
                BundleDigests = outputs,
                BundleIdentities = identities,
                BundleFileNames = bundleFileNames,
                BundledSourceAddonKeys = bundledKeys,
                TotalEntryCount = totalEntryCount,
                TotalBundleBytes = totalWrittenBytes,
            };

            // R-01：先预写暂存清单验证目录可写与空间充足，再提交 addonlist.txt；
            // 若提交后落盘清单失败，catch 会自动通过 journal 回滚 addonlist.txt 并清理合包产物。
            if (Directory.Exists(manifestPath))
            {
                throw new IOException($"无法写入合包清单：目标路径被目录占用（{manifestPath}）。");
            }

            if (existing is not null)
            {
                foreach (var old in existing.BundleFileNames.Except(bundleFileNames, StringComparer.OrdinalIgnoreCase))
                {
                    var oldPath = Path.Combine(installation.AddonsRoot, old);
                    if (OwnedOutput(existing, oldPath) is { } stamp) transaction.Remove(oldPath, stamp);
                    if (config.Find(old) is not null) desired[old] = false;
                }
            }
            foreach (var key in bundledKeys) desired[key] = false;
            foreach (var bName in bundleFileNames) desired[bName] = true;
            var oldLines = OwnedConfigLines(existing);
            var edit = new AddonListEditor().ComputeManagedRestore(config, desired, oldLines);
            foreach (var name in bundleFileNames)
                if (edit.InsertedLines.TryGetValue(name, out var line) || oldLines.TryGetValue(name, out line))
                    manifest.InsertedConfigLines[name] = line;
            transaction.ReplaceManifest(manifest, manifestBefore, JsonOptions);
            transaction.Commit(edit, cancellationToken, () =>
            {
                beforeSaveManifest?.Invoke();
                foreach (var (key, digest) in sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (LibraryStamp.Read(Path.Combine(installation.AddonsRoot, key))?.Digest != digest)
                        throw new IOException($"合包期间原件已变化，已停止替换：{key}");
                }
            });

            var skippedHint = skippedPriority > 0
                ? $"（另保留 {skippedPriority} 个与未合包 MOD 共享路径的小包以防优先级变化）"
                : string.Empty;

            return new VpkBundleOperationResult
            {
                Success = true,
                BundleFileCount = bundleFileNames.Count,
                ConsolidatedModCount = bundledKeys.Count,
                TotalEntryCount = totalEntryCount,
                TotalBundleBytes = totalWrittenBytes,
                Message = transaction.CleanupWarning ?? $"合包加速完成！已将 {bundledKeys.Count} 个小包（{totalEntryCount} 个资源）无损合并为 {bundleFileNames.Count} 个大包（{totalWrittenBytes / 1024.0 / 1024.0:F1} MB）{skippedHint}，原 MOD 零修改，随时可一键拆包还原。",
            };
        }
        catch (Exception ex)
        {
            return new VpkBundleOperationResult { Success = false, Error = ex.Message };
        }
    }

    private static Dictionary<string, string> OwnedConfigLines(VpkBundleManifest? manifest)
    {
        var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (manifest?.InsertedConfigLines is null) return rows;
        foreach (var name in manifest.BundleFileNames)
            if (manifest.InsertedConfigLines.TryGetValue(name, out var line) && !string.IsNullOrEmpty(line))
                rows[name] = line;
        return rows;
    }

    private static LibraryStamp? OwnedOutput(VpkBundleManifest? manifest, string path, bool allowLegacyCompare = false)
    {
        var current = LibraryStamp.Read(path);
        if (current is null) return null;
        var name = Path.GetFileName(path);
        if (manifest is null || !manifest.BundleFileNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new IOException($"已有同名文件，不会覆盖：{name}");
        if (manifest.SchemaVersion == 1)
        {
            if (allowLegacyCompare) return current;
            throw new IOException($"旧清单没有文件身份。请先重建以核对，或移走 {name} 再还原。");
        }
        if (!manifest.BundleDigests.TryGetValue(name, out var digest) || digest != current.Digest ||
            (manifest.BundleIdentities.TryGetValue(name, out var identity) && identity != current.Identity))
            throw new IOException($"合包文件已被替换或编辑，已保留：{name}");
        return current;
    }

    public VpkBundleOperationResult RemoveBundles(GameInstallation installation, bool requireGameStopped = true,
        UpdatedBundleReview? reviewed = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = "L4D2 正在运行，请先退出游戏后再拆包还原。",
            };
        }

        using var writeLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "vpk_bundle.lock"), "vpk-bundle-remove");
        if (!writeLock.IsHeld)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"另一个 VPK 合包操作正在进行（持有者：{writeLock.OwnerInfo}），请稍候重试。",
            };
        }

        try { return RemoveBundlesCore(installation, requireGameStopped, reviewed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new VpkBundleOperationResult { Success = false, Error = ex.Message };
        }
    }

    private VpkBundleOperationResult RemoveBundlesCore(GameInstallation installation, bool requireGameStopped,
        UpdatedBundleReview? reviewed)
    {
        var manifestPath = ResolveManifestPath(installation);
        var manifestBefore = LibraryStamp.Read(manifestPath);
        var manifest = LoadManifest(installation);
        var config = new AddonListReader().Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = config.Problem ?? "缺少 addonlist.txt，无法拆包还原。",
            };
        }

        if (manifest is null || manifestBefore is null)
            return new VpkBundleOperationResult { Success = false, Error = "没有可验证的合包清单，未删除任何文件。" };

        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in manifest.BundleFileNames)
            if (config.Find(name) is not null) desired[name] = false;

        // Account changes may already have disabled every bundle file. In that
        // case only remove owned output, without changing the member switches.
        var restore = manifest.BundleFileNames.Any(name => config.Find(name)?.Enabled == true);
        var changed = new Dictionary<string, LibraryStamp>(StringComparer.OrdinalIgnoreCase);
        if (restore)
        {
            foreach (var key in manifest.BundledSourceAddonKeys)
            {
                var path = Path.Combine(installation.AddonsRoot, key.Replace('/', '\\'));
                if (!File.Exists(path) && LocalStagingService.TryExtractWorkshopId(key) is { } id &&
                    File.Exists(Path.Combine(installation.WorkshopAddonsRoot, $"{id}.vpk")))
                {
                    desired[$"workshop\\{id}.vpk"] = true;
                    continue;
                }
                var stamp = LibraryStamp.Read(path);
                if (stamp is null)
                    return new VpkBundleOperationResult { Success = false, Error = $"缺少原始 MOD：{key}。已保留合包和配置，请先恢复原件。" };
                if (manifest.SchemaVersion == 2 && manifest.SourceDigests[key] != stamp.Digest)
                    changed.Add(key, stamp);
                desired[key] = true;
            }
        }

        var review = changed.Count == 0 ? null : new UpdatedBundleReview(
            installation.NormalizedKey, manifestBefore.Fingerprint, config.Sha256, string.Join("\n", changed.Keys),
            string.Join("\n", changed.Values.Select(stamp => stamp.Fingerprint)));
        if (review != reviewed)
            return new VpkBundleOperationResult
            {
                Success = false,
                UpdatedOriginals = review,
                Error = review is null ? "合包或原件已变化，请重新检查。" : "原件已更新，请确认是否启用当前版本后再拆包。",
            };

        try
        {
            using var transaction = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.Bundle, requireGameStopped);
            foreach (var name in manifest.BundleFileNames)
            {
                var path = Path.Combine(installation.AddonsRoot, name);
                if (OwnedOutput(manifest, path) is { } stamp) transaction.Remove(path, stamp);
            }
            transaction.Remove(manifestPath, manifestBefore);
            var edit = new AddonListEditor().ComputeManagedRestore(config, desired, OwnedConfigLines(manifest));
            transaction.Commit(edit, beforeManifest: () =>
            {
                foreach (var (key, stamp) in changed)
                    if (LibraryStamp.Read(Path.Combine(installation.AddonsRoot, key)) != stamp)
                        throw new IOException($"确认后原件又发生变化：{key}。请重新核对。");
            });

            var restored = desired.Count(item => item.Value);
            return new VpkBundleOperationResult
            {
                Success = true,
                ConsolidatedModCount = restored,
                Message = transaction.CleanupWarning ?? (restore
                    ? $"已拆包并启用 {restored} 个原始 MOD，原件内容保持不变。"
                    : "已清理停用的合包，保留原始 MOD 的当前启停选择。"),
            };
        }
        catch (Exception ex)
        {
            return new VpkBundleOperationResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private static bool IsPackageRootMetadata(string normPath)
    {
        if (normPath.Contains('/', StringComparison.Ordinal)) return false;
        return normPath == "addoninfo.txt"
               || normPath.StartsWith("addonimage", StringComparison.OrdinalIgnoreCase)
               || normPath == "addonicon.jpg"
               || normPath == "addonicon.png";
    }

    private VpkBundleManifest? LoadManifest(GameInstallation installation)
    {
        var path = ResolveManifestPath(installation);
        if (!File.Exists(path)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<VpkBundleManifest>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (data is not { SchemaVersion: 1 or 2, BundleFileNames.Count: > 0, BundledSourceAddonKeys.Count: > 0 })
                return null;
            if (data.BundleFileNames.Where((name, i) => !string.Equals(name,
                $"{SafehousePluginService.VpkBundlePrefix}{i + 1:D2}.vpk", StringComparison.OrdinalIgnoreCase)).Any())
                return null;
            if (data.BundledSourceAddonKeys.Any(k => !IsSourceKey(k))) return null;
            if (data.SourceDigests is null || data.BundleDigests is null || data.BundleIdentities is null) return null;
            if (data.SchemaVersion == 2 && (data.BundleFileNames.Any(n => !data.BundleDigests.ContainsKey(n))
                || data.BundledSourceAddonKeys.Any(k => !data.SourceDigests.ContainsKey(k)))) return null;
            return data;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSourceKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !key.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = key.Replace('\\', '/').Split('/');
        return (parts.Length == 1 || (parts.Length == 2 && parts[0].Equals("workshop", StringComparison.OrdinalIgnoreCase)))
            && parts[^1].IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !SafehousePluginService.IsManagedPluginFileName(parts[^1]);
    }

}
