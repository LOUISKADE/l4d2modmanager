using System.IO.Hashing;
using System.Runtime.InteropServices;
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
using Microsoft.Win32.SafeHandles;
using ValvePak;

namespace L4D2Mods.Infrastructure.Optimization;

public sealed record StagedWorkshopRecord
{
    public required string WorkshopId { get; init; }
    public required string SourceRelativeKey { get; init; }
    public required string StagedFileName { get; init; }
    // 旧版记录没有文件标识。不可凭文件名前缀认领用户自己的图片。
    public string? FileIdentity { get; init; }
    public string? CopyDigest { get; init; }
    public string? PreviewDigest { get; init; }
    public string? PreviewIdentity { get; init; }
    public string? InsertedConfigLine { get; init; }
    public required string LinkKind { get; init; } // HardLink | Copy
    public required long SourceBytes { get; init; }
    public required DateTimeOffset SourceLastWriteUtc { get; init; }
    public DateTimeOffset StagedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record LocalStagingStatus
{
    public required bool IsActive { get; init; }
    public required int StagedCount { get; init; }
    public required int HardLinkCount { get; init; }
    public required int CopyCount { get; init; }
    public required int OutOfSyncCount { get; init; }
    public required int EligibleWorkshopCount { get; init; }
    public required IReadOnlyList<string> OutOfSyncWorkshopIds { get; init; }
    public required string Summary { get; init; }
}

public sealed record LocalStagingOperationResult
{
    public required bool Success { get; init; }
    public int StagedCount { get; init; }
    public int UpdatedCount { get; init; }
    public int RestoredCount { get; init; }
    public int HardLinkCount { get; init; }
    public int CopyCount { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 目标 1 核心突破：工坊 MOD「本地化免热加载代理（NTFS 硬链接）」。
///
/// 实机原理：
/// L4D2 每次启动都会将 <c>addonlist.txt</c> 中已启用的 <c>workshop\*.vpk</c> 暂时移除，
/// 再于主菜单等待 Steam UGC 异步校验并逐个热加载（断网或启动异常时甚至会被清表）；
/// 而位于 <c>addons\</c> 根目录的本地 VPK 则在引擎启动瞬间同步挂载，零热加载等待且离线不丢表。
///
/// 本服务通过 NTFS 硬链接（0 字节额外磁盘占用，跨卷自动降级复制）把已启用的工坊 VPK 映射到
/// <c>addons\_lm_&lt;id&gt;.vpk</c>，在 <c>addonlist.txt</c> 中启用代理并停用重复的 <c>workshop\&lt;id&gt;.vpk</c>。
/// 通过 Win32 文件句柄卷序列号 + 文件索引检测 Steam 工坊是否已替换更新，随时可一键同步或 100% 无损回退。
/// </summary>
public sealed class LocalStagingService
{
    public const string StagedFilePrefix = "_lm_";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _workRoot;
    private readonly PluginWriteSpace _space;

    public LocalStagingService(string? workRoot = null, Persistence.IDiskSpaceProbe? diskSpaceProbe = null)
    {
        _space = new PluginWriteSpace(diskSpaceProbe);
        _workRoot = string.IsNullOrWhiteSpace(workRoot)
            ? Persistence.AppDataPaths.RootDirectory
            : Path.GetFullPath(workRoot);
    }

    public static bool IsStagedProxyFileName(string? addonListKey)
    {
        if (string.IsNullOrWhiteSpace(addonListKey)) return false;
        var name = Path.GetFileName(addonListKey.Replace('\\', '/'));
        return name.StartsWith(StagedFilePrefix, StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryExtractWorkshopId(string? addonListKey)
    {
        if (!IsStagedProxyFileName(addonListKey)) return null;
        var name = Path.GetFileNameWithoutExtension(addonListKey!.Replace('\\', '/'));
        if (name.Length <= StagedFilePrefix.Length) return null;
        var id = name[StagedFilePrefix.Length..];
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    public string ResolveManifestPath(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return Path.Combine(_workRoot, $"local_staging_manifest.{hash}.json");
    }

    public LocalStagingStatus InspectStatus(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var manifest = LoadManifest(installation);
        var addonList = new AddonListReader().Read(installation.AddonListPath);

        var activeRecords = new List<StagedWorkshopRecord>();
        var outOfSync = new List<string>();

        foreach (var rec in manifest)
        {
            var stagedPath = Path.Combine(installation.AddonsRoot, rec.StagedFileName);
            if (!File.Exists(stagedPath)) continue;
            if (addonList.Exists && addonList.Find(rec.StagedFileName)?.Enabled != true) continue;

            activeRecords.Add(rec);
            var sourcePath = Path.Combine(installation.WorkshopAddonsRoot, $"{rec.WorkshopId}.vpk");
            if (File.Exists(sourcePath) && IsSourceNewerOrDetached(sourcePath, stagedPath, rec))
            {
                outOfSync.Add(rec.WorkshopId);
            }
        }

        // 统计当前尚未代理的已启用工坊单文件 VPK 数量
        var eligible = 0;
        if (addonList.Exists && addonList.Problem is null)
        {
            foreach (var entry in addonList.Entries)
            {
                if (!entry.Enabled) continue;
                var norm = entry.NormalizedKey;
                if (!norm.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase)) continue;
                var wid = Path.GetFileNameWithoutExtension(norm);
                if (string.IsNullOrEmpty(wid) || !wid.All(char.IsAsciiDigit)) continue;
                var full = Path.Combine(installation.WorkshopAddonsRoot, $"{wid}.vpk");
                if (File.Exists(full)) eligible++;
            }
        }

        var hardLinks = activeRecords.Count(r => string.Equals(r.LinkKind, "HardLink", StringComparison.OrdinalIgnoreCase));
        var copies = activeRecords.Count - hardLinks;
        var isActive = activeRecords.Count > 0;

        string summary;
        if (!isActive)
        {
            summary = eligible > 0
                ? $"未开启（当前有 {eligible} 个已启用工坊 MOD 可零空间硬链接本地化，消除主菜单热加载转圈）"
                : "未开启（当前无已启用的工坊 MOD）";
        }
        else if (outOfSync.Count > 0)
        {
            summary = $"已本地化 {activeRecords.Count} 个工坊 MOD（硬链接 {hardLinks} / 复制 {copies}），检测到 {outOfSync.Count} 个工坊有新版本待一键同步";
        }
        else if (eligible > 0)
        {
            summary = $"已本地化 {activeRecords.Count} 个工坊 MOD，另有 {eligible} 个新启用工坊 MOD 可一键同步纳入";
        }
        else
        {
            summary = $"已本地化 {activeRecords.Count} 个工坊 MOD（硬链接 {hardLinks} / 副本 {copies}）";
        }

        return new LocalStagingStatus
        {
            IsActive = isActive,
            StagedCount = activeRecords.Count,
            HardLinkCount = hardLinks,
            CopyCount = copies,
            OutOfSyncCount = outOfSync.Count,
            EligibleWorkshopCount = eligible,
            OutOfSyncWorkshopIds = outOfSync,
            Summary = summary,
        };
    }

    /// <summary>
    /// 一键开启或同步本地化免热加载代理：
    /// 1) 把所有当前已启用的工坊 VPK（以及已代理但工坊更新的 VPK）创建/刷新为 <c>addons\_lm_&lt;id&gt;.vpk</c> 硬链接；
    /// 2) 原子更新 <c>addonlist.txt</c>：启用代理、停用对应 <c>workshop\&lt;id&gt;.vpk</c> 防重复挂载；
    /// 3) 写入清单以便随时 100% 一键回滚。
    /// </summary>
    public LocalStagingOperationResult EnableAndSync(
        GameInstallation installation,
        bool requireGameStopped = true) =>
        EnableAndSyncInternal(installation, requireGameStopped, beforeSaveManifest: null);

    internal LocalStagingOperationResult EnableAndSyncInternal(
        GameInstallation installation,
        bool requireGameStopped,
        Action? beforeSaveManifest)
    {
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = "L4D2 正在运行，请先退出游戏后再开启或同步本地化免热加载。",
            };
        }

        using var writeLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "local_staging.lock"), "local-staging-sync");
        if (!writeLock.IsHeld)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"另一个本地化代理操作正在进行（持有者：{writeLock.OwnerInfo}），请稍候重试。",
            };
        }

        // R-01 预检：先确认清单路径未被目录占用，避免中途失败污染代理或配置
        var manifestPath = ResolveManifestPath(installation);
        if (Directory.Exists(manifestPath))
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"无法写入本地代理清单：目标路径被目录占用（{manifestPath}），本次未改动配置或 MOD 文件。",
            };
        }

        var reader = new AddonListReader();
        var config = reader.Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = config.Problem ?? "缺少 addonlist.txt，无法开启本地化免热加载。",
            };
        }

        Directory.CreateDirectory(installation.AddonsRoot);
        var records = LoadManifest(installation, out var manifestError);
        if (manifestError is not null)
            return new LocalStagingOperationResult { Success = false, Error = manifestError };
        var existingManifest = records.ToDictionary(r => r.WorkshopId, StringComparer.Ordinal);
        var warnings = new List<string>();
        var desiredChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using var transaction = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.Staging, requireGameStopped);
        var nextRecords = new Dictionary<string, StagedWorkshopRecord>(existingManifest, StringComparer.Ordinal);

        var newlyStaged = 0;
        var updated = 0;

        // 1) 收集当前待纳入代理的已启用工坊条目 + 需要刷新同步的已代理条目
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in config.Entries)
        {
            if (!entry.Enabled) continue;
            var norm = entry.NormalizedKey;
            if (norm.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase))
            {
                var wid = Path.GetFileNameWithoutExtension(norm);
                if (!string.IsNullOrEmpty(wid) && wid.All(char.IsAsciiDigit))
                {
                    targetIds.Add(wid);
                }
            }
            else if (TryExtractWorkshopId(norm) is { } existingWid)
            {
                targetIds.Add(existingWid);
            }
        }

        if (targetIds.Count == 0)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = "当前没有已启用的创意工坊 MOD 需要本地化。",
            };
        }

        try
        {
            var recordCount = targetIds.Count + existingManifest.Count;
            _space.Check(installation, _workRoot, recordCount, 0);
            var previousManifest = LibraryStamp.Read(manifestPath);
            foreach (var wid in targetIds.OrderBy(x => x, StringComparer.Ordinal))
            {
                var sourceVpk = Path.Combine(installation.WorkshopAddonsRoot, $"{wid}.vpk");
                var stagedFileName = $"{StagedFilePrefix}{wid}.vpk";
                var stagedVpk = Path.Combine(installation.AddonsRoot, stagedFileName);
                var workshopKey = $"workshop\\{wid}.vpk";

                if (!File.Exists(sourceVpk))
                {
                    if (File.Exists(stagedVpk))
                    {
                        warnings.Add($"工坊原文件 {wid}.vpk 已不在 workshop 目录，保留现有本地代理 {stagedFileName}。");
                    }

                    continue;
                }

                var srcInfo = new FileInfo(sourceVpk);
                if (srcInfo.Length < 12 || !HasVpkMagicHeader(sourceVpk))
                {
                    warnings.Add($"跳过无效或占位工坊文件 {wid}.vpk（{srcInfo.Length} 字节，缺少合法 VPK 文件头）。");
                    continue;
                }

                var alreadyExists = File.Exists(stagedVpk);
                existingManifest.TryGetValue(wid, out var tracked);
                if (alreadyExists && (tracked is null || !IsOwned(stagedVpk, tracked)))
                    throw new IOException($"无法确认 {stagedFileName} 属于本次代理，请先移走该文件再重试。");
                var needsRefresh = !alreadyExists
                    || !existingManifest.TryGetValue(wid, out var prevRec)
                    || IsSourceNewerOrDetached(sourceVpk, stagedVpk, prevRec);

                var linkKind = tracked?.LinkKind ?? "Copy";
                var identity = tracked?.FileIdentity;
                var copyDigest = tracked?.CopyDigest;
                if (needsRefresh)
                {
                    var expected = LibraryStamp.Read(stagedVpk);
                    if (alreadyExists != (expected is not null) || (alreadyExists && !IsOwned(stagedVpk, tracked!)))
                        throw new IOException($"本地代理已改变，保留 {stagedFileName}。");
                    var stamp = transaction.Stage(stagedVpk, temp => linkKind = CreateLink(sourceVpk, temp, installation, recordCount), expected);
                    // A detached proxy can be the last good copy. Verify the actual staged
                    // bytes, then let the transaction recheck its stamp during promotion.
                    using var candidate = new WorkshopOriginals();
                    candidate.VerifyAndHold(sourceVpk, stamp.Digest);
                    identity = stamp.Identity;
                    copyDigest = stamp.Digest;
                    if (alreadyExists) updated++;
                    else newlyStaged++;
                }

                var sourceJpg = Path.Combine(installation.WorkshopAddonsRoot, $"{wid}.jpg");
                var stagedJpg = Path.Combine(installation.AddonsRoot, $"{StagedFilePrefix}{wid}.jpg");
                var previewIdentity = tracked?.PreviewIdentity;
                var previewDigest = tracked?.PreviewDigest;
                if (File.Exists(sourceJpg) && !File.Exists(stagedJpg))
                {
                    try
                    {
                        var stamp = transaction.Stage(stagedJpg, temp => CreateLink(sourceJpg, temp, installation, recordCount));
                        previewIdentity = stamp.Identity;
                        previewDigest = stamp.Digest;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"封面未同步：{wid}（{ex.Message}）");
                    }
                }

                desiredChanges[stagedFileName] = true;
                desiredChanges[workshopKey] = false;

                nextRecords[wid] = new StagedWorkshopRecord
                {
                    WorkshopId = wid,
                    SourceRelativeKey = workshopKey,
                    StagedFileName = stagedFileName,
                    FileIdentity = identity,
                    CopyDigest = copyDigest,
                    PreviewDigest = previewDigest,
                    PreviewIdentity = previewIdentity,
                    InsertedConfigLine = tracked?.InsertedConfigLine,
                    LinkKind = linkKind,
                    SourceBytes = srcInfo.Length,
                    SourceLastWriteUtc = srcInfo.LastWriteTimeUtc,
                    StagedUtc = DateTimeOffset.UtcNow,
                };
            }

            var finalRecords = nextRecords.Values
                .Where(r => desiredChanges.ContainsKey(r.StagedFileName) || File.Exists(Path.Combine(installation.AddonsRoot, r.StagedFileName)))
                .OrderBy(r => r.WorkshopId, StringComparer.Ordinal)
                .ToList();

            // 先准备所有代理与清单。提交期间出错时，由同一记录处理配置及代理的恢复。
            if (Directory.Exists(manifestPath))
            {
                throw new IOException($"无法写入本地代理清单：目标路径被目录占用（{manifestPath}）。");
            }

            if (desiredChanges.Count == 0)
                throw new IOException("没有可同步的有效工坊文件，保留现有清单。");
            var edit = new AddonListEditor().Compute(config, desiredChanges);
            for (var i = 0; i < finalRecords.Count; i++)
                if (edit.InsertedLines.TryGetValue(finalRecords[i].StagedFileName, out var line))
                    finalRecords[i] = finalRecords[i] with { InsertedConfigLine = line };
            transaction.ReplaceManifest(finalRecords, previousManifest, JsonOptions);
            transaction.Commit(edit, beforeManifest: beforeSaveManifest);
            if (transaction.CleanupWarning is { } note) warnings.Add(note);

            var hlCount = finalRecords.Count(r => string.Equals(r.LinkKind, "HardLink", StringComparison.OrdinalIgnoreCase));
            var cpCount = finalRecords.Count - hlCount;

            return new LocalStagingOperationResult
            {
                Success = true,
                StagedCount = finalRecords.Count,
                UpdatedCount = updated,
                HardLinkCount = hlCount,
                CopyCount = cpCount,
                Warnings = warnings,
                Message = newlyStaged > 0 || updated > 0
                    ? $"已本地化 {finalRecords.Count} 个工坊 MOD（本次新增 {newlyStaged} / 更新同步 {updated}；硬链接 {hlCount} / 副本 {cpCount}）。"
                    : $"全部 {finalRecords.Count} 个本地化代理已是最新，无需重复处理。",
            };
        }
        catch (Exception ex)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
                Warnings = warnings,
            };
        }
    }

    internal Action<LibraryStep>? RestoreCheckpoint { get; init; }

    public LocalStagingOperationResult DisableAndRestore(
        GameInstallation installation,
        bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = "L4D2 正在运行，请先退出游戏后再还原本地化代理。",
            };
        }

        using var writeLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "local_staging.lock"), "local-staging-restore");
        if (!writeLock.IsHeld)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"另一个本地化代理操作正在进行（持有者：{writeLock.OwnerInfo}），请稍候重试。",
            };
        }

        var reader = new AddonListReader();
        var config = reader.Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = config.Problem ?? "缺少 addonlist.txt，无法还原。",
            };
        }

        var manifest = LoadManifest(installation, out var manifestError);
        if (manifestError is not null)
            return new LocalStagingOperationResult { Success = false, Error = manifestError };

        using var originals = new WorkshopOriginals();
        var desiredChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var filesToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in manifest)
        {
            var stagedVpk = Path.Combine(installation.AddonsRoot, rec.StagedFileName);
            var stagedJpg = Path.Combine(installation.AddonsRoot, $"{StagedFilePrefix}{rec.WorkshopId}.jpg");
            try
            {
                originals.VerifyAndHold(Path.Combine(installation.WorkshopAddonsRoot, $"{rec.WorkshopId}.vpk"));
            }
            catch (IOException ex)
            {
                return new LocalStagingOperationResult { Success = false, Error = ex.Message };
            }
            if (File.Exists(stagedVpk) && !IsOwned(stagedVpk, rec))
                return new LocalStagingOperationResult { Success = false,
                    Error = $"代理 {rec.StagedFileName} 已被替换，保留文件和配置。" };

            var wasEnabled = config.Find(rec.StagedFileName)?.Enabled == true;
            if (config.Find(rec.StagedFileName) is not null)
            {
                desiredChanges[rec.StagedFileName] = false;
            }

            if (wasEnabled)
            {
                desiredChanges[rec.SourceRelativeKey] = true;
            }

            filesToDelete.Add(stagedVpk);
            if (rec.PreviewIdentity is not null && IdentityOf(stagedJpg) == rec.PreviewIdentity)
                filesToDelete.Add(stagedJpg);
        }

        try
        {
            var restored = desiredChanges.Count(kv => kv.Value && kv.Key.StartsWith("workshop\\", StringComparison.OrdinalIgnoreCase));
            using var transaction = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.Staging, requireGameStopped);
            var path = ResolveManifestPath(installation);
            var manifestStamp = LibraryStamp.Read(path);
            if (manifestStamp is null)
                return new LocalStagingOperationResult { Success = false, Error = "没有可验证的代理记录，已保留全部文件。" };
            foreach (var file in filesToDelete)
            {
                var stamp = LibraryStamp.Read(file);
                if (stamp is null) continue;
                var rec = manifest.First(r => Path.GetFileNameWithoutExtension(file).Equals(
                    Path.GetFileNameWithoutExtension(r.StagedFileName), StringComparison.OrdinalIgnoreCase));
                if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                {
                    if (rec.PreviewIdentity != stamp.Identity || rec.PreviewDigest != stamp.Digest) continue;
                }
                else if (!IsOwned(file, rec)) throw new IOException("代理内容发生变化，已停止还原。");
                transaction.Remove(file, stamp);
            }
            transaction.Remove(path, manifestStamp);
            var addedRows = manifest.Where(r => !string.IsNullOrEmpty(r.InsertedConfigLine))
                .ToDictionary(r => r.StagedFileName, r => r.InsertedConfigLine!, StringComparer.OrdinalIgnoreCase);
            transaction.Commit(new AddonListEditor().ComputeManagedRestore(config, desiredChanges, addedRows),
                checkpoint: RestoreCheckpoint);

            return new LocalStagingOperationResult
            {
                Success = true,
                RestoredCount = restored,
                Message = transaction.CleanupWarning ?? $"已将 {restored} 个 MOD 恢复为工坊加载，保留无法确认归属的文件。",
            };
        }
        catch (Exception ex)
        {
            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    // Protect the original path against writes and replacement until the entire transaction
    // finishes. Reading the directory alone would accept a truncated or damaged payload.
    private sealed class WorkshopOriginals : IDisposable
    {
        private readonly List<FileStream> _held = [];

        public void VerifyAndHold(string path, string? expectedDigest = null)
        {
            try
            {
                if ((File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("不支持重定向的工坊路径。");
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                _held.Add(file);
                if (expectedDigest is not null && Convert.ToHexString(SHA256.HashData(file)) != expectedDigest)
                    throw new IOException("同步期间原件已变化。");
                using var package = Package.Open(path, StringComparison.OrdinalIgnoreCase);
                if (package.Entries is null || !package.Entries.Values.Any(group => group.Any(e => e.TotalLength > 0)))
                    throw new InvalidDataException("VPK 中没有资源。");
                var crc = new Crc32();
                foreach (var entry in package.Entries.Values.SelectMany(group => group))
                {
                    // Local staging maps a single <id>.vpk, never a set of external chunks.
                    if (entry.ArchiveIndex != 0x7FFF)
                        throw new InvalidDataException("无法单独核实分卷资源。");
                    using var payload = package.OpenEntryStream(entry);
                    crc.Reset();
                    crc.Append(payload);
                    if (payload.Position != entry.TotalLength || crc.GetCurrentHashAsUInt32() != entry.CRC32)
                        throw new InvalidDataException("资源长度或校验值不匹配。");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new IOException($"工坊原件 {Path.GetFileName(path)} 缺失、被占用或无法完整读取。已保留代理和配置，请先核实原件。", ex);
            }
        }

        public void Dispose()
        {
            foreach (var file in _held) file.Dispose();
        }
    }

    internal static string? IdentityOf(string path) => TryGetFileIdentity(path, out var id)
        ? $"{id.VolumeSerial:X8}-{id.IndexHigh:X8}-{id.IndexLow:X8}" : null;

    private static bool IsOwned(string path, StagedWorkshopRecord record)
    {
        try
        {
            // ID guards replacement. A recorded digest also catches in-place edits on copies.
            var identity = IdentityOf(path);
            if (record.FileIdentity is not null && record.FileIdentity != identity) return false;
            var original = Path.Combine(Path.GetDirectoryName(path)!, "workshop", record.WorkshopId + ".vpk");
            if (identity is not null && identity == IdentityOf(original)) return true;
            return record.CopyDigest is not null && record.CopyDigest == LibraryStamp.Read(path)?.Digest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private List<StagedWorkshopRecord> LoadManifest(GameInstallation installation) =>
        LoadManifest(installation, out _);

    private List<StagedWorkshopRecord> LoadManifest(GameInstallation installation, out string? error)
    {
        error = null;
        var path = ResolveManifestPath(installation);
        if (!File.Exists(path)) return [];
        try
        {
            var records = JsonSerializer.Deserialize<List<StagedWorkshopRecord>>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (records is null || records.Any(r => r is null || string.IsNullOrEmpty(r.WorkshopId)
                || !r.WorkshopId.All(char.IsAsciiDigit) || !seen.Add(r.WorkshopId)
                || !string.Equals(r.StagedFileName, $"{StagedFilePrefix}{r.WorkshopId}.vpk", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(r.SourceRelativeKey?.Replace('\\','/'), $"workshop/{r.WorkshopId}.vpk", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("代理清单存在重复项或文件名不匹配。");
            return records;
        }
        catch (Exception ex)
        {
            error = $"代理清单读取失败，未改动文件。请检查 {path} 及备份。{ex.Message}";
            return [];
        }
    }

    private static bool HasVpkMagicHeader(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return fs.Read(header) == 4
                   && header[0] == 0x34
                   && header[1] == 0x12
                   && header[2] == 0xAA
                   && header[3] == 0x55;
        }
        catch
        {
            return false;
        }
    }

    internal Func<string, string, bool> TryLink { get; init; } = static (source, destination) =>
        OperatingSystem.IsWindows() && CreateHardLinkW(destination, source, IntPtr.Zero);

    private string CreateLink(string sourcePath, string temp, GameInstallation game, int recordCount)
    {
        try
        {
            if (TryLink(sourcePath, temp)) return "HardLink";
        }
        catch (Exception error) when (error is NotSupportedException or EntryPointNotFoundException
            or DllNotFoundException or BadImageFormatException)
        {
            // Unsupported host API. The same space check and no-overwrite copy
            // as a rejected link apply. Access and identity failures still stop.
        }
        // Hard links need no second VPK allocation. Recheck free space on each
        // actual fallback, after any earlier staged copies have consumed space.
        _space.Check(game, _workRoot, recordCount, new FileInfo(sourcePath).Length);
        File.Copy(sourcePath, temp);
        return "Copy";
    }

    private static bool IsSourceNewerOrDetached(string sourcePath, string stagedPath, StagedWorkshopRecord record)
    {
        try
        {
            var srcInfo = new FileInfo(sourcePath);
            var stgInfo = new FileInfo(stagedPath);
            if (!srcInfo.Exists || !stgInfo.Exists) return true;
            if (srcInfo.Length != stgInfo.Length) return true;

            if (string.Equals(record.LinkKind, "HardLink", StringComparison.OrdinalIgnoreCase)
                && OperatingSystem.IsWindows())
            {
                if (TryGetFileIdentity(sourcePath, out var idA) && TryGetFileIdentity(stagedPath, out var idB))
                {
                    // 若 Steam 更新替换了工坊 VPK，两个文件将指向不同 NTFS FileIndex，立刻可感知更新！
                    return idA != idB;
                }
            }

            return Math.Abs((srcInfo.LastWriteTimeUtc - stgInfo.LastWriteTimeUtc).TotalSeconds) > 2;
        }
        catch
        {
            return true;
        }
    }

    private readonly record struct Win32FileIdentity(uint VolumeSerial, uint IndexHigh, uint IndexLow);

    private static bool TryGetFileIdentity(string path, out Win32FileIdentity identity)
    {
        identity = default;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandle(fs.SafeFileHandle, out var info))
            {
                identity = new Win32FileIdentity(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);
}
