using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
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
    public required int EligibleCandidateCount { get; init; }
    public required long EligibleCandidateBytes { get; init; }
    public required string Summary { get; init; }
}

public sealed record VpkBundleOperationResult
{
    public required bool Success { get; init; }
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

    public VpkBundleService(string? workRoot = null)
    {
        _workRoot = string.IsNullOrWhiteSpace(workRoot)
            ? Persistence.AppDataPaths.RootDirectory
            : Path.GetFullPath(workRoot);
    }

    public string ResolveManifestPath(GameInstallation installation)
    {
        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return Path.Combine(_workRoot, $"vpk_bundle_manifest.{hash}.json");
    }

    public static bool IsSafeCosmeticBundleEntryPath(string normalizedPath)
    {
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
        long maxSingleSourceBytes = DefaultMaxSingleSourceBytes)
    {
        var config = new AddonListReader().Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return Array.Empty<VpkBundleCandidate>();
        }

        var result = new List<VpkBundleCandidate>();
        for (var i = 0; i < config.Entries.Count; i++)
        {
            var entry = config.Entries[i];
            if (!entry.Enabled) continue;
            if (SafehousePluginService.IsManagedPluginFileName(entry.Key)) continue;

            var fullPath = Path.GetFullPath(Path.Combine(installation.AddonsRoot, entry.Key.Replace('/', '\\')));
            if (!File.Exists(fullPath)) continue;

            // 跳过分卷 _dir.vpk（只合单卷包）
            if (fullPath.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase)) continue;

            var fi = new FileInfo(fullPath);
            if (fi.Length <= 0 || fi.Length > maxSingleSourceBytes) continue;

            try
            {
                using var pkg = Package.Open(fullPath, StringComparison.OrdinalIgnoreCase);
                if (pkg.Entries is null) continue;

                var entryCount = 0;
                var allSafe = true;
                var hasExternalArchive = false;

                foreach (var (_, list) in pkg.Entries)
                {
                    foreach (var pe in list)
                    {
                        entryCount++;
                        if (pe.ArchiveIndex != 0x7FFF)
                        {
                            hasExternalArchive = true;
                            allSafe = false;
                            break;
                        }

                        var p = pe.GetFullPath() ?? string.Empty;
                        if (!IsSafeCosmeticBundleEntryPath(p))
                        {
                            allSafe = false;
                            break;
                        }
                    }

                    if (!allSafe) break;
                }

                if (allSafe && !hasExternalArchive && entryCount > 0)
                {
                    result.Add(new VpkBundleCandidate
                    {
                        AddonListKey = entry.Key,
                        VpkPath = fullPath,
                        Bytes = fi.Length,
                        EntryCount = entryCount,
                        PriorityRank = i,
                    });
                }
            }
            catch
            {
                // 坏包跳过
            }
        }

        return result;
    }

    public VpkBundleStatus InspectStatus(GameInstallation installation)
    {
        var manifest = LoadManifest(installation);
        var config = new AddonListReader().Read(installation.AddonListPath);

        if (manifest is not null && manifest.BundleFileNames.Count > 0)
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
                    BundleFileCount = activeBundles.Count,
                    ConsolidatedModCount = manifest.BundledSourceAddonKeys.Count,
                    EligibleCandidateCount = 0,
                    EligibleCandidateBytes = manifest.TotalBundleBytes,
                    Summary = $"合包加速生效中：已将 {manifest.BundledSourceAddonKeys.Count} 个外观/音效小包合并为 {activeBundles.Count} 个大包（{manifest.TotalBundleBytes / 1024.0 / 1024.0:F1} MB），大幅缩短搜索链；随时可一键拆包还原。",
                };
            }
        }

        var candidates = FindEligibleCandidates(installation);
        var totalBytes = candidates.Sum(c => c.Bytes);
        return new VpkBundleStatus
        {
            IsActive = false,
            BundleFileCount = 0,
            ConsolidatedModCount = 0,
            EligibleCandidateCount = candidates.Count,
            EligibleCandidateBytes = totalBytes,
            Summary = candidates.Count >= 3
                ? $"检测到 {candidates.Count} 个纯外观/音效/模型小包（共 {totalBytes / 1024.0 / 1024.0:F1} MB）可一键合包为 1~2 个顺序读取大包，缩短引擎挂载链。"
                : $"当前仅有 {candidates.Count} 个可合包的外观小包（建议至少 3 个以上再合包）。",
        };
    }

    /// <summary>
    /// 按 <c>addonlist.txt</c> 优先级流式合并所有安全的外观/音效小包。
    /// 若已有合包，会先安全还原再重新合包；绝不修改任何原 VPK。
    /// </summary>
    public VpkBundleOperationResult BuildBundles(
        GameInstallation installation,
        bool requireGameStopped = true,
        long maxSingleSourceBytes = DefaultMaxSingleSourceBytes,
        long maxChunkBytes = DefaultMaxChunkBytes,
        CancellationToken cancellationToken = default)
    {
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

        var existing = LoadManifest(installation);
        if (existing is not null && existing.BundleFileNames.Count > 0)
        {
            var restoreRes = RemoveBundlesCore(installation, requireGameStopped);
            if (!restoreRes.Success)
            {
                return restoreRes;
            }
        }

        var candidates = FindEligibleCandidates(installation, maxSingleSourceBytes);
        if (candidates.Count < 2)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"仅找到 {candidates.Count} 个可安全合包的外观/音效小包（至少需要 2 个），无需合包。",
            };
        }

        var config = new AddonListReader().Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = config.Problem ?? "缺少 addonlist.txt。",
            };
        }

        var createdBundlePaths = new List<string>();
        var openedPackages = new List<Package>();

        try
        {
            // 按优先级高→低遍历候选包，去重合并条目（高优先级胜出），跳过包级元数据 addoninfo/addonimage
            var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var chunks = new List<List<VpkStreamingSource>>();
            var currentChunk = new List<VpkStreamingSource>();
            long currentChunkBytes = 0;
            var bundledKeys = new List<string>();

            foreach (var cand in candidates.OrderBy(c => c.PriorityRank))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pkg = Package.Open(cand.VpkPath, StringComparison.OrdinalIgnoreCase);
                openedPackages.Add(pkg);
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

                        if (currentChunk.Count > 0 && currentChunkBytes + pe.TotalLength > maxChunkBytes)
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
                            Length = pe.TotalLength,
                            KnownCrc32 = pe.CRC32,
                            OpenRead = () =>
                            {
                                capturedPkg.ReadEntry(capturedEntry, out var bytes, validateCrc: false);
                                return new MemoryStream(bytes ?? Array.Empty<byte>(), writable: false);
                            },
                        });
                        currentChunkBytes += pe.TotalLength;
                        addedFromThisMod++;
                    }
                }

                if (addedFromThisMod > 0)
                {
                    bundledKeys.Add(cand.AddonListKey);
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

                VpkPatchWriter.WriteVpk1Streaming(outPath, chunkSources, cancellationToken);
                createdBundlePaths.Add(outPath);

                var verify = new ValvePakVpkReader().Read(outPath, cancellationToken);
                if (!verify.Succeeded || verify.EntryCount != chunkSources.Count)
                {
                    throw new IOException($"合包文件 {fileName} 读回校验失败：{verify.Error}");
                }

                bundleFileNames.Add(fileName);
                totalWrittenBytes += new FileInfo(outPath).Length;
                totalEntryCount += chunks[i].Count;
            }

            // 释放源 VPK 句柄后再写配置与清单
            foreach (var p in openedPackages) p.Dispose();
            openedPackages.Clear();

            var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in bundledKeys) desired[key] = false;
            foreach (var bName in bundleFileNames) desired[bName] = true;

            var edit = new AddonListEditor().Compute(config, desired);
            if (edit.Warnings.Count > 0)
            {
                throw new IOException("addonlist.txt 无法安全更新：" + string.Join("；", edit.Warnings));
            }

            if (edit.Changed)
            {
                var applyRes = new AddonListApplier(_workRoot).Apply(installation, edit, requireGameStopped, cancellationToken);
                if (!applyRes.Success)
                {
                    throw new IOException(applyRes.Error ?? "更新 addonlist.txt 失败。");
                }
            }

            var manifest = new VpkBundleManifest
            {
                BundleFileNames = bundleFileNames,
                BundledSourceAddonKeys = bundledKeys,
                TotalEntryCount = totalEntryCount,
                TotalBundleBytes = totalWrittenBytes,
            };
            SaveManifest(installation, manifest);

            return new VpkBundleOperationResult
            {
                Success = true,
                BundleFileCount = bundleFileNames.Count,
                ConsolidatedModCount = bundledKeys.Count,
                TotalEntryCount = totalEntryCount,
                TotalBundleBytes = totalWrittenBytes,
                Message = $"合包加速完成！已将 {bundledKeys.Count} 个小包（{totalEntryCount} 个资源）无损合并为 {bundleFileNames.Count} 个大包（{totalWrittenBytes / 1024.0 / 1024.0:F1} MB），原 MOD 零修改，随时可一键拆包还原。",
            };
        }
        catch (Exception ex)
        {
            foreach (var p in openedPackages)
            {
                try { p.Dispose(); } catch { }
            }

            foreach (var f in createdBundlePaths)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }

            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    /// <summary>一键拆包还原：恢复所有被合入的原始 MOD 启用状态并清理合包 VPK。</summary>
    public VpkBundleOperationResult RemoveBundles(GameInstallation installation, bool requireGameStopped = true)
    {
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

        return RemoveBundlesCore(installation, requireGameStopped);
    }

    private VpkBundleOperationResult RemoveBundlesCore(GameInstallation installation, bool requireGameStopped)
    {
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

        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restored = 0;

        if (manifest is not null)
        {
            foreach (var bName in manifest.BundleFileNames)
            {
                if (config.Find(bName) is not null) desired[bName] = false;
                toDelete.Add(Path.Combine(installation.AddonsRoot, bName));
            }

            foreach (var srcKey in manifest.BundledSourceAddonKeys)
            {
                var srcPath = Path.Combine(installation.AddonsRoot, srcKey.Replace('/', '\\'));
                if (File.Exists(srcPath))
                {
                    desired[srcKey] = true;
                    restored++;
                }
            }
        }

        if (Directory.Exists(installation.AddonsRoot))
        {
            foreach (var f in Directory.EnumerateFiles(installation.AddonsRoot, $"{SafehousePluginService.VpkBundlePrefix}*.vpk", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(f);
                if (config.Find(name) is not null) desired[name] = false;
                toDelete.Add(f);
            }
        }

        try
        {
            if (desired.Count > 0)
            {
                var edit = new AddonListEditor().Compute(config, desired);
                if (edit.Changed)
                {
                    var applyRes = new AddonListApplier(_workRoot).Apply(installation, edit, requireGameStopped);
                    if (!applyRes.Success)
                    {
                        throw new IOException(applyRes.Error ?? "还原 addonlist.txt 失败。");
                    }
                }
            }

            foreach (var f in toDelete)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }

            var manifestPath = ResolveManifestPath(installation);
            try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }

            return new VpkBundleOperationResult
            {
                Success = true,
                ConsolidatedModCount = restored,
                Message = $"已一键拆包并还原 {restored} 个原始外观/音效 MOD 的启用状态。",
            };
        }
        catch (Exception ex)
        {
            return new VpkBundleOperationResult
            {
                Success = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    private static bool IsPackageRootMetadata(string normPath)
    {
        if (normPath.Contains('/')) return false;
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
            return JsonSerializer.Deserialize<VpkBundleManifest>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveManifest(GameInstallation installation, VpkBundleManifest manifest)
    {
        var path = ResolveManifestPath(installation);
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        Persistence.AppDataPaths.AtomicWriteWithBackup(path, json, maxRollingBackups: 3);
    }
}
