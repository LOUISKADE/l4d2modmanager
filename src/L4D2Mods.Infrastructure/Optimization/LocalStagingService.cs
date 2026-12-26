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

namespace L4D2Mods.Infrastructure.Optimization;

public sealed record StagedWorkshopRecord
{
    public required string WorkshopId { get; init; }
    public required string SourceRelativeKey { get; init; }
    public required string StagedFileName { get; init; }
    // 旧版记录没有文件标识。不可凭文件名前缀认领用户自己的图片。
    public string? FileIdentity { get; init; }
    public string? PreviewIdentity { get; init; }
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

    public LocalStagingService(string? workRoot = null)
    {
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
        return id.Length > 0 && id.All(char.IsDigit) ? id : null;
    }

    public string ResolveManifestPath(GameInstallation installation)
    {
        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return Path.Combine(_workRoot, $"local_staging_manifest.{hash}.json");
    }

    public LocalStagingStatus InspectStatus(GameInstallation installation)
    {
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
                if (string.IsNullOrEmpty(wid) || !wid.All(char.IsDigit)) continue;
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
            summary = $"已本地化 {activeRecords.Count} 个工坊 MOD（硬链接 {hardLinks}，0 额外占用），启动游戏同步直载免热加载";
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
        var createdFiles = new List<string>();
        var overwrittenBackups = new List<(string OriginalPath, string BackupPath)>();
        var nextRecords = new Dictionary<string, StagedWorkshopRecord>(existingManifest, StringComparer.Ordinal);
        string? appliedJournalPath = null;
        string? stagedManifestPath = null;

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
                if (!string.IsNullOrEmpty(wid) && wid.All(char.IsDigit))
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

                string linkKind;
                if (needsRefresh)
                {
                    if (alreadyExists)
                    {
                        var backupPath = stagedVpk + $".{Guid.NewGuid():N}.oldbak";
                        File.Move(stagedVpk, backupPath);
                        overwrittenBackups.Add((stagedVpk, backupPath));
                    }

                    linkKind = CreateOrRefreshLink(sourceVpk, stagedVpk, out var createdFresh);
                    if (createdFresh && !alreadyExists) createdFiles.Add(stagedVpk);
                    if (alreadyExists) updated++;
                    else newlyStaged++;
                }
                else
                {
                    linkKind = existingManifest[wid].LinkKind;
                }

                // 同步预览缩略图硬链接，保证游戏与管理器都能显示封面
                var sourceJpg = Path.Combine(installation.WorkshopAddonsRoot, $"{wid}.jpg");
                var stagedJpg = Path.Combine(installation.AddonsRoot, $"{StagedFilePrefix}{wid}.jpg");
                var previewIdentity = tracked?.PreviewIdentity;
                if (File.Exists(sourceJpg) && !File.Exists(stagedJpg))
                {
                    try
                    {
                        CreateOrRefreshLink(sourceJpg, stagedJpg, out var jpgCreated);
                        if (jpgCreated)
                        {
                            createdFiles.Add(stagedJpg);
                            previewIdentity = IdentityOf(stagedJpg);
                        }
                    }
                    catch
                    {
                        // 缩略图失败不影响主 VPK
                    }
                }

                desiredChanges[stagedFileName] = true;
                desiredChanges[workshopKey] = false;

                nextRecords[wid] = new StagedWorkshopRecord
                {
                    WorkshopId = wid,
                    SourceRelativeKey = workshopKey,
                    StagedFileName = stagedFileName,
                    FileIdentity = IdentityOf(stagedVpk),
                    PreviewIdentity = previewIdentity,
                    LinkKind = linkKind,
                    SourceBytes = srcInfo.Length,
                    SourceLastWriteUtc = srcInfo.LastWriteTimeUtc,
                    StagedUtc = DateTimeOffset.UtcNow,
                };
            }

            var finalRecords = nextRecords.Values
                .Where(r => File.Exists(Path.Combine(installation.AddonsRoot, r.StagedFileName)))
                .OrderBy(r => r.WorkshopId, StringComparer.Ordinal)
                .ToList();

            // R-01：先预写暂存清单验证目标目录可写，再提交 addonlist.txt；
            // 若提交后 SaveManifest 失败，catch 会自动回滚 addonlist.txt 并恢复/清理本轮代理文件。
            if (Directory.Exists(manifestPath))
            {
                throw new IOException($"无法写入本地代理清单：目标路径被目录占用（{manifestPath}）。");
            }

            var manifestDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
            if (!string.IsNullOrEmpty(manifestDir))
            {
                Directory.CreateDirectory(manifestDir);
            }

            var manifestJson = JsonSerializer.Serialize(finalRecords, JsonOptions);
            stagedManifestPath = manifestPath + $".{Guid.NewGuid():N}.stage";
            File.WriteAllText(stagedManifestPath, manifestJson, new UTF8Encoding(false));

            if (desiredChanges.Count > 0)
            {
                var edit = new AddonListEditor().Compute(config, desiredChanges);
                if (edit.Warnings.Count > 0)
                {
                    throw new IOException("addonlist.txt 无法安全更新：" + string.Join("；", edit.Warnings));
                }

                if (edit.Changed)
                {
                    var applyRes = new AddonListApplier(_workRoot).Apply(installation, edit, requireGameStopped);
                    if (!applyRes.Success)
                    {
                        throw new IOException(applyRes.Error ?? "写入 addonlist.txt 失败。");
                    }

                    appliedJournalPath = applyRes.JournalPath;
                }
            }

            beforeSaveManifest?.Invoke();
            SaveManifest(installation, finalRecords);
            foreach (var (_, bak) in overwrittenBackups)
            {
                try { File.Delete(bak); }
                catch (IOException) { warnings.Add($"旧代理备份被占用，已保留：{bak}"); }
                catch (UnauthorizedAccessException) { warnings.Add($"旧代理备份未删除：{bak}"); }
            }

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
                    ? $"已本地化 {finalRecords.Count} 个工坊 MOD（本次新增 {newlyStaged} / 更新同步 {updated}；硬链接 {hlCount}，0 额外占用）。启动游戏将直接同步加载，无需主菜单等待热加载！"
                    : $"全部 {finalRecords.Count} 个本地化代理已是最新，无需重复处理。",
            };
        }
        catch (Exception ex)
        {
            if (appliedJournalPath is not null)
            {
                try { new AddonListApplier(_workRoot).Revert(appliedJournalPath); } catch { }
            }

            foreach (var f in createdFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }

            for (var i = overwrittenBackups.Count - 1; i >= 0; i--)
            {
                var (orig, bak) = overwrittenBackups[i];
                try
                {
                    if (File.Exists(bak))
                    {
                        File.Move(bak, orig, overwrite: true);
                    }
                }
                catch { }
            }

            return new LocalStagingOperationResult
            {
                Success = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
                Warnings = warnings,
            };
        }
        finally
        {
            if (stagedManifestPath is not null)
            {
                try { if (File.Exists(stagedManifestPath)) File.Delete(stagedManifestPath); } catch { }
            }
        }
    }

    /// <summary>一键关闭本地化代理并 100% 还原所有工坊条目与清理硬链接文件（不伤任何原始工坊 VPK）。</summary>
    public LocalStagingOperationResult DisableAndRestore(
        GameInstallation installation,
        bool requireGameStopped = true)
    {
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

        var desiredChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var filesToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in manifest)
        {
            var stagedVpk = Path.Combine(installation.AddonsRoot, rec.StagedFileName);
            var stagedJpg = Path.Combine(installation.AddonsRoot, $"{StagedFilePrefix}{rec.WorkshopId}.jpg");
            if (!File.Exists(Path.Combine(installation.WorkshopAddonsRoot, $"{rec.WorkshopId}.vpk"))
                && File.Exists(stagedVpk))
                return new LocalStagingOperationResult { Success = false,
                    Error = $"工坊原件 {rec.WorkshopId}.vpk 缺失，已保留代理和配置。请先恢复原件。" };
            if (File.Exists(stagedVpk) && !IsOwned(stagedVpk, rec))
                return new LocalStagingOperationResult { Success = false,
                    Error = $"代理 {rec.StagedFileName} 已被替换，保留文件和配置。" };

            var wasEnabled = config.Find(rec.StagedFileName)?.Enabled == true;
            if (config.Find(rec.StagedFileName) is not null)
            {
                desiredChanges[rec.StagedFileName] = false;
            }

            if (wasEnabled && File.Exists(Path.Combine(installation.WorkshopAddonsRoot, $"{rec.WorkshopId}.vpk")))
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
            if (desiredChanges.Count > 0)
            {
                var edit = new AddonListEditor().Compute(config, desiredChanges);
                if (edit.Warnings.Count != 0) throw new IOException(string.Join("；", edit.Warnings));
                if (edit.Changed)
                {
                    var applyRes = new AddonListApplier(_workRoot).Apply(installation, edit, requireGameStopped);
                    if (!applyRes.Success)
                    {
                        throw new IOException(applyRes.Error ?? "还原 addonlist.txt 失败。");
                    }
                }
            }

            // 清理失败时保留清单，用户解除占用后仍可重试。
            foreach (var f in filesToDelete) File.Delete(f);
            File.Delete(ResolveManifestPath(installation));

            return new LocalStagingOperationResult
            {
                Success = true,
                RestoredCount = restored,
                Message = $"已一键还原 {restored} 个工坊 MOD 至标准 Steam 工坊加载模式，所有本地代理文件已安全清理。",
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

    private static string? IdentityOf(string path) => TryGetFileIdentity(path, out var id)
        ? $"{id.VolumeSerial:X8}-{id.IndexHigh:X8}-{id.IndexLow:X8}" : null;

    private static bool IsOwned(string path, StagedWorkshopRecord record)
    {
        if (record.FileIdentity is not null) return record.FileIdentity == IdentityOf(path);
        var file = new FileInfo(path);
        return file.Exists && file.Length == record.SourceBytes &&
               Math.Abs((file.LastWriteTimeUtc - record.SourceLastWriteUtc.UtcDateTime).TotalSeconds) <= 2;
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

    private void SaveManifest(GameInstallation installation, IReadOnlyList<StagedWorkshopRecord> records)
    {
        var path = ResolveManifestPath(installation);
        var json = JsonSerializer.Serialize(records, JsonOptions);
        Persistence.AppDataPaths.AtomicWriteWithBackup(path, json, maxRollingBackups: 3);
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

    private static string CreateOrRefreshLink(string sourcePath, string targetPath, out bool createdFresh)
    {
        createdFresh = !File.Exists(targetPath);
        var tempLink = targetPath + $".{Guid.NewGuid():N}.linktmp";

        try
        {
            string kind;
            if (OperatingSystem.IsWindows() && CreateHardLinkW(tempLink, sourcePath, IntPtr.Zero))
            {
                kind = "HardLink";
            }
            else
            {
                File.Copy(sourcePath, tempLink, overwrite: true);
                kind = "Copy";
            }

            File.Move(tempLink, targetPath, overwrite: false);
            return kind;
        }
        catch
        {
            try { if (File.Exists(tempLink)) File.Delete(tempLink); } catch { }
            throw;
        }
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);
}
