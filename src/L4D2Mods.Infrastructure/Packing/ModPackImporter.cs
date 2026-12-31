using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;

namespace L4D2Mods.Infrastructure.Packing;

/// <summary>导入时对单个条目的处置。</summary>
public enum ImportAction
{
    /// <summary>本地已有同内容，直接用。</summary>
    Reuse = 0,

    /// <summary>本地没有，但包里带了载荷，可以导入。</summary>
    ImportFile = 1,

    /// <summary>本地没有，包里也没带，需要接收端自己去工坊订阅。</summary>
    NeedDownload = 2,

    /// <summary>本地有但内容不同（版本差异），需要玩家决定。</summary>
    VersionDiffers = 3,

    /// <summary>包里带了文件，但会超过约定的总量上限；本次不导入。</summary>
    Blocked = 4,
}

public sealed record ImportItemPlan
{
    public required string Key { get; init; }

    public required string Title { get; init; }

    public required ImportAction Action { get; init; }

    /// <summary>给人看的一句话理由。</summary>
    public required string Reason { get; init; }

    public string? LocalPath { get; init; }

    public string? PayloadPath { get; init; }

    public string? PackSha256 { get; init; }

    public string? LocalSha256 { get; init; }

    // The receiving installation's key can differ from the pack name after content
    // matching or local-proxy mapping. Include the actual decision in preview equality.
    public string? ConfigKey { get; init; }
    public bool? DesiredEnabled { get; init; }
    public bool HasSettingConflict { get; init; }
    public bool HasPayloadConflict { get; init; }

    public long Bytes { get; init; }
}

public sealed record ImportPlan
{
    public required string PackPath { get; init; }

    public required string GameDataRoot { get; init; }

    public ModPackManifest? Manifest { get; init; }

    public required IReadOnlyList<ImportItemPlan> Items { get; init; }

    public int ReuseCount => Items.Count(i => i.Action == ImportAction.Reuse);

    public int ImportCount => Items.Count(i => i.Action == ImportAction.ImportFile);

    public int NeedDownloadCount => Items.Count(i => i.Action == ImportAction.NeedDownload);

    public int VersionDiffersCount => Items.Count(i => i.Action == ImportAction.VersionDiffers);

    public int BlockedCount => Items.Count(i => i.Action == ImportAction.Blocked);

    /// <summary>需要修改 addonlist.txt 启停状态的条目数（含全部复用但启停不同的情况）。</summary>
    public int PlannedConfigChanges { get; init; }

    /// <summary>Only the exact configuration used to calculate the preview may be updated.</summary>
    internal AddonListDocument? ConfigSnapshot { get; init; }
    internal bool InstallWorkshopAsLocalProxy { get; init; }
    public string? ConfigSha256 => ConfigSnapshot?.Sha256;

    /// <summary>是否存在实际待落地的变更（需复制文件或需修改配置）。</summary>
    public bool HasEffectiveChanges => ImportCount > 0 || PlannedConfigChanges > 0;

    /// <summary>真正需要写盘的总字节（只算 ImportFile）。</summary>
    public long BytesToWrite => Items.Where(i => i.Action == ImportAction.ImportFile).Sum(i => i.Bytes);

    public required IReadOnlyList<string> Diagnostics { get; init; }

    public required IReadOnlyList<ManifestIssue> Issues { get; init; }
}

/// <summary>
/// 接收端的规划阶段（规格 7.3 第 3–6 步的前半）：读包 → 匹配本地 → 出计划。
///
/// **只计算，不落地。** 真正的文件复制与配置写入由后续步骤做，
/// 并且要复用 <c>AddonListApplier</c> 那套快照 + 原子替换 + 回滚。
///
/// 匹配策略（从便宜到贵）：
/// 1. 工坊条目先按 <c>addons/workshop/&lt;id&gt;.vpk</c> 找候选；
/// 2. 本地条目按成员文件名在 <c>addons</c> 下找候选；
/// 3. 只有包声明了 SHA-256 时才真的算本地文件的摘要来确认 —— 大文件动辄几百 MB，不能白算。
/// </summary>
public sealed class ModPackImporter
{
    private readonly AddonListReader _addonListReader = new();

    public ImportPlan BuildPlan(string packPath, GameInstallation installation, long maxBytes = 0,
        bool installWorkshopAsLocalProxy = false)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var inspection = new ModPackInspector().Inspect(packPath, Math.Max(maxBytes, ModPackInspector.DefaultMaxTotalBytes), verifyPayloadStreams: false);
        if (!inspection.Ok || inspection.Manifest is null)
            return EmptyPlan(packPath, installation, inspection.Issues.Select(i => i.Message).ToList(), inspection.Issues.ToList());

        return BuildPlan(packPath, installation, inspection.Manifest, maxBytes, installWorkshopAsLocalProxy);
    }

    /// <summary>基于已通过 <see cref="ModPackInspector"/> 校验的清单生成导入计划（避免重复读取不受信任文件）。</summary>
    public ImportPlan BuildPlan(string packPath, GameInstallation installation, ModPackManifest manifest, long maxBytes = 0,
        bool installWorkshopAsLocalProxy = false)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var diagnostics = new List<string>();
        var issues = new List<ManifestIssue>();

        if (manifest.AppId != 550)
        {
            issues.Add(new ManifestIssue { Severity = "error", Code = "app-id", Message = $"appId={manifest.AppId}，不是 550。" });
            return EmptyPlan(packPath, installation, diagnostics, issues);
        }

        if (manifest.Items.Any(item => item.Members.Any(m => ModPackInspector.IsManagedName(m.Name))))
        {
            issues.Add(new ManifestIssue { Severity = "error", Code = "managed-member", Message = "请从联机包中移除管理器托管文件。" });
            return EmptyPlan(packPath, installation, diagnostics, issues);
        }

        var added = _addonListReader.Read(installation.AddonListPath);
        var addonsRoot = installation.AddonsRoot;
        var workshopRoot = installation.WorkshopAddonsRoot;

        // 跨来源内容去重索引：按精确字节大小索引 addons/ 和 addons/workshop/ 下的所有现有 VPK，
        // 仅在字节数完全相同时才延迟计算 SHA-256，防止同一个 MOD 因文件名/来源不同被装两遍。
        var localVpksByLength = new Dictionary<long, List<string>>();
        var shaCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in new[] { addonsRoot, workshopRoot })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.vpk", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (ModPackInspector.IsManagedName(file)) continue;
                var len = new FileInfo(file).Length;
                    if (!localVpksByLength.TryGetValue(len, out var list))
                    {
                        list = new List<string>();
                        localVpksByLength[len] = list;
                    }
                    list.Add(file);
                }
                catch { }
            }
        }

        string? GetCachedHash(string filePath)
        {
            if (shaCache.TryGetValue(filePath, out var cached)) return cached;
            var h = TryHash(filePath, diagnostics);
            shaCache[filePath] = h;
            return h;
        }

        var items = new List<ImportItemPlan>();
        long plannedBytes = 0;

        foreach (var item in manifest.Items)
        {
            if (item.Members.Count > 1)
            {
                var primary = item.Members.FirstOrDefault(m => m.Role == "directory") ?? item.Members[0];
                var action = ImportAction.Reuse;
                long missingBytes = 0;
                foreach (var member in item.Members)
                {
                    if (!IsSafeSimpleFileName(member.Name))
                    {
                        action = ImportAction.Blocked;
                        break;
                    }
                    var memberPath = Destination(installation, item, member, installWorkshopAsLocalProxy);
                    if (Directory.Exists(memberPath))
                    {
                        action = ImportAction.Blocked;
                        break;
                    }
                    if (File.Exists(memberPath))
                    {
                        if (!string.IsNullOrEmpty(member.Sha256) && !string.Equals(member.Sha256, TryHash(memberPath, diagnostics), StringComparison.OrdinalIgnoreCase))
                        {
                            action = ImportAction.VersionDiffers;
                            break;
                        }
                        continue;
                    }
                    if (string.IsNullOrEmpty(member.Payload))
                    {
                        action = ImportAction.NeedDownload;
                        break;
                    }
                    missingBytes = checked(missingBytes + member.Bytes);
                    action = ImportAction.ImportFile;
                }
                if (action == ImportAction.ImportFile && maxBytes > 0 && missingBytes > maxBytes - plannedBytes)
                    action = ImportAction.Blocked;
                if (action == ImportAction.ImportFile) plannedBytes += missingBytes;
                items.Add(Make(item, action, $"拆卷共 {item.Members.Count} 个文件，处置：{action}",
                    action == ImportAction.Reuse ? Destination(installation, item, primary, installWorkshopAsLocalProxy) : null,
                    primary.Payload, primary.Sha256, null, missingBytes));
                continue;
            }
            var primaryMember = item.Members.FirstOrDefault();
            var packSha = primaryMember?.Sha256;
            long bytes = primaryMember?.Bytes ?? 0;

            // 1) 找本地候选
            string? localPath = null;
            var mapsToProxy = installWorkshopAsLocalProxy && item.Source == "workshop"
                && primaryMember is not null && IsSafeSimpleFileName(primaryMember.Name);
            if (mapsToProxy)
            {
                var proxy = Destination(installation, item, primaryMember!, true);
                if (Directory.Exists(proxy))
                {
                    items.Add(Make(item, ImportAction.Blocked, "代理目标被目录占用，已保留现场。",
                        proxy, primaryMember!.Payload, packSha, null, bytes));
                    continue;
                }
                if (File.Exists(proxy)) localPath = proxy;
            }
            // A payload explicitly requested as a local proxy must not be redirected to
            // a Workshop file or a different same-content mod by the fallback search.
            var proxyPayload = mapsToProxy && !string.IsNullOrEmpty(primaryMember?.Payload);

            if (!proxyPayload && localPath is null && IsValidWorkshopId(item.WorkshopId))
            {
                var candidate = Path.Combine(workshopRoot, $"{item.WorkshopId}.vpk");
                if (File.Exists(candidate))
                {
                    localPath = candidate;
                }
            }

            if (!proxyPayload && localPath is null && !string.IsNullOrEmpty(primaryMember?.Name) && IsSafeSimpleFileName(primaryMember.Name))
            {
                var localFirst = string.Equals(item.Source, "local", StringComparison.OrdinalIgnoreCase);
                var byName = Path.Combine(localFirst ? addonsRoot : workshopRoot, primaryMember.Name);
                if (File.Exists(byName))
                {
                    localPath = byName;
                }
                else
                {
                    var inAddons = Path.Combine(localFirst ? workshopRoot : addonsRoot, primaryMember.Name);
                    if (File.Exists(inAddons))
                    {
                        localPath = inAddons;
                    }
                }
            }

            // 1.5) 跨来源内容指纹去重：文件名与工坊 ID 均未命中时，按精确体积 + SHA-256 检查本机是否已有不同来源的同款 MOD
            if (!proxyPayload && localPath is null && !string.IsNullOrEmpty(packSha) && bytes > 0
                && localVpksByLength.TryGetValue(bytes, out var sameSizeFiles))
            {
                foreach (var candidate in sameSizeFiles)
                {
                    var candSha = GetCachedHash(candidate);
                    if (candSha is not null && string.Equals(candSha, packSha, StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = Path.GetRelativePath(addonsRoot, candidate);
                        items.Add(Make(item, ImportAction.Reuse,
                            $"跨来源去重命中：本机已有完全一致的 MOD（{rel}，SHA-256 一致），直接复用不重复安装。",
                            candidate, null, packSha, candSha, bytes));
                        localPath = candidate;
                        break;
                    }
                }

                if (localPath is not null)
                {
                    continue;
                }
            }

            // 2) 判定
            if (localPath is null)
            {
                if (!string.IsNullOrEmpty(primaryMember?.Payload))
                {
                    if (maxBytes > 0 && bytes > maxBytes - plannedBytes)
                    {
                        items.Add(Make(item, ImportAction.Blocked,
                            $"包里带了文件，但会超过总量上限 {maxBytes / 1024 / 1024} MB；本次不导入。",
                            null, primaryMember.Payload, packSha, null, bytes));
                        continue;
                    }

                    plannedBytes += bytes;
                    items.Add(Make(item, ImportAction.ImportFile,
                        "本地没有，包里带了文件，可以导入。",
                        null, primaryMember.Payload, packSha, null, bytes));
                }
                else
                {
                    items.Add(Make(item, ImportAction.NeedDownload,
                        "本地没有，包里也没带文件；需要接收端自己在工坊订阅，或用缺件入口打开原条目。",
                        null, null, packSha, null, bytes));
                }

                continue;
            }

            // 本地有：只有包声明了摘要才真算，避免白读几百 MB
            string? localSha = null;
            if (!string.IsNullOrEmpty(packSha))
            {
                localSha = TryHash(localPath, diagnostics);
            }

            if (localSha is not null && packSha is not null &&
                string.Equals(localSha, packSha, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(Make(item, ImportAction.Reuse,
                    "本地已有同内容文件（SHA-256 一致），直接复用，不额外占空间。",
                    localPath, null, packSha, localSha, bytes));
            }
            else if (localSha is not null)
            {
                items.Add(Make(item, ImportAction.VersionDiffers,
                    "本地有同名文件但内容不同（版本差异）。需要决定用哪一边；不默默覆盖 Steam 原件。",
                    localPath, primaryMember?.Payload, packSha, localSha, bytes));
            }
            else if (!string.IsNullOrEmpty(packSha))
            {
                // 包声明了摘要，但本地同名文件读不出来（被独占/拒绝访问）。此时不能按「同名」当成同内容复用。
                items.Add(Make(item, ImportAction.Blocked,
                    "本地存在同名文件，但无法读取并计算 SHA-256（可能被其他程序占用或拒绝访问），无法确认版本；已阻止复用。",
                    localPath, primaryMember?.Payload, packSha, null, bytes));
            }
            else
            {
                // 包里没有摘要可比：只能按存在性判断，且必须说明这是弱证据
                var listed = added.Find(Path.GetRelativePath(addonsRoot, localPath));
                items.Add(Make(item, ImportAction.Reuse,
                    $"本地存在同名文件（包里没有摘要可比，按文件名判定；addonlist {(listed is null ? "未列出" : listed.Enabled ? "已启用" : "已停用")}）。",
                    localPath, null, packSha, null, bytes));
            }
        }

        // 计算预计会触发多少条 addonlist.txt 启停配置变更（包含全部复用但启停状态不同的情况）
        var desiredConfig = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var manifestMap = manifest.Items.ToDictionary(m => m.Key, StringComparer.Ordinal);
        BlockConflictingPayloads(items, manifestMap, installation, installWorkshopAsLocalProxy);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var itemPlan = items[i];
            if (!manifestMap.TryGetValue(itemPlan.Key, out var def)) continue;
            string target;
            if (itemPlan.Action == ImportAction.Reuse && itemPlan.LocalPath is not null)
            {
                target = itemPlan.LocalPath;
            }
            else if (itemPlan.Action == ImportAction.ImportFile && def.Members.Count > 0)
            {
                var primary = def.Members.FirstOrDefault(m => m.Role == "directory") ?? def.Members[0];
                target = Destination(installation, def, primary, installWorkshopAsLocalProxy);
            }
            else continue;

            if (ModPackInspector.IsManagedName(target))
            {
                items[i] = itemPlan with { Action = ImportAction.Blocked, Reason = "管理器托管文件不可作为普通 MOD 复用。" };
                continue;
            }
            var key = Path.GetRelativePath(addonsRoot, target);
            items[i] = itemPlan with { ConfigKey = key, DesiredEnabled = def.Enabled };
            if (!desiredConfig.TryAdd(key, def.Enabled) && desiredConfig[key] != def.Enabled)
                conflicts.Add(key);
        }

        // No winner by row order. Reject every contradictory alias but allow unrelated items.
        foreach (var key in conflicts) desiredConfig.Remove(key);
        for (var i = 0; i < items.Count && conflicts.Count > 0; i++)
        {
            var item = items[i];
            if (item.ConfigKey is not { } key || !conflicts.Contains(key)) continue;
            items[i] = item with
            {
                Action = ImportAction.Blocked, HasSettingConflict = true,
                Reason = $"多个条目对同一文件 {key} 的启停要求冲突，保留本机状态。",
            };
        }

        var plannedConfigChanges = 0;
        if (desiredConfig.Count > 0 && added.Exists && added.Problem is null)
        {
            var previewMerge = new AddonListMerger().Compute(null, added, desiredConfig);
            plannedConfigChanges = previewMerge.ChangeCount;
        }

        diagnostics.Add($"共 {items.Count} 条：复用 {items.Count(i => i.Action == ImportAction.Reuse)}、" +
                        $"可导入 {items.Count(i => i.Action == ImportAction.ImportFile)}、" +
                        $"预计改配置 {plannedConfigChanges}、" +
                        $"需下载 {items.Count(i => i.Action == ImportAction.NeedDownload)}、" +
                        $"版本差异 {items.Count(i => i.Action == ImportAction.VersionDiffers)}。");
        diagnostics.Add("本命令只出计划，不复制文件、不改配置。");

        return new ImportPlan
        {
            PackPath = packPath,
            GameDataRoot = installation.GameDataRoot,
            Manifest = manifest,
            Items = items,
            PlannedConfigChanges = plannedConfigChanges,
            InstallWorkshopAsLocalProxy = installWorkshopAsLocalProxy,
            ConfigSnapshot = added.Exists && added.Problem is null ? added : null,
            Diagnostics = diagnostics,
            Issues = issues,
        };
    }

    private static void BlockConflictingPayloads(List<ImportItemPlan> items,
        Dictionary<string, ModPackItem> definitions, GameInstallation game, bool proxy)
    {
        var claims = new Dictionary<string, List<(int Index, string Hash, bool Primary)>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Action != ImportAction.ImportFile) continue;
            var def = definitions[items[i].Key];
            var primary = def.Members.FirstOrDefault(m => m.Role == "directory") ?? def.Members[0];
            foreach (var member in def.Members)
            {
                var path = Destination(game, def, member, proxy);
                if (!claims.TryGetValue(path, out var group)) claims[path] = group = [];
                group.Add((i, member.Sha256, member == primary));
            }
        }
        foreach (var group in claims.Values)
        {
            if (group.Count < 2 || group.All(c => string.Equals(c.Hash, group[0].Hash, StringComparison.OrdinalIgnoreCase)))
                continue;
            // A conflicting split archive must not overwrite an independent primary file.
            // If primary files themselves disagree, none of them can be chosen by order.
            var primaryHashes = group.Where(c => c.Primary).Select(c => c.Hash).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var claim in group)
            {
                if (primaryHashes.Length == 1 && string.Equals(claim.Hash, primaryHashes[0], StringComparison.OrdinalIgnoreCase)) continue;
                items[claim.Index] = items[claim.Index] with
                {
                    Action = ImportAction.Blocked, HasPayloadConflict = true,
                    Reason = "多个条目要向同一位置写入不同内容，已阻止冲突文件。",
                };
            }
        }
    }

    internal static string Destination(GameInstallation game, ModPackItem item, ModPackMember member, bool proxy)
    {
        var workshop = item.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase);
        var root = workshop && !proxy ? game.WorkshopAddonsRoot : game.AddonsRoot;
        var name = workshop && proxy ? Prefetch.WorkshopPrefetcher.SharedLocalPrefix + member.Name : member.Name;
        return Path.GetFullPath(Path.Combine(root, name));
    }

    private static bool IsSafeSimpleFileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains('/', StringComparison.Ordinal)
        && !name.Contains('\\', StringComparison.Ordinal)
        && !name.Contains(':', StringComparison.Ordinal)
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool IsValidWorkshopId(string? workshopId) =>
        !string.IsNullOrWhiteSpace(workshopId)
        && ulong.TryParse(workshopId, out var value)
        && value > 0;

    private static ImportItemPlan Make(
        ModPackItem item,
        ImportAction action,
        string reason,
        string? localPath,
        string? payload,
        string? packSha,
        string? localSha,
        long bytes) => new()
    {
        Key = item.Key,
        Title = string.IsNullOrWhiteSpace(item.Title) ? item.Key : item.Title,
        Action = action,
        Reason = reason,
        LocalPath = localPath,
        PayloadPath = payload,
        PackSha256 = packSha,
        LocalSha256 = localSha,
        Bytes = bytes,
    };

    private static string? TryHash(string path, List<string> diagnostics)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            diagnostics.Add($"算摘要失败（{Path.GetFileName(path)}）：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static ImportPlan EmptyPlan(
        string packPath,
        GameInstallation installation,
        List<string> diagnostics,
        List<ManifestIssue> issues) => new()
    {
        PackPath = packPath,
        GameDataRoot = installation.GameDataRoot,
        Manifest = null,
        Items = Array.Empty<ImportItemPlan>(),
        Diagnostics = diagnostics,
        Issues = issues,
    };
}
