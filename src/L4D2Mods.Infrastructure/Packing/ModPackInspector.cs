using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Packing;

namespace L4D2Mods.Infrastructure.Packing;

/// <summary>校验结果里附带的可读摘要。</summary>
public sealed record PackInspection
{
    public required bool Ok { get; init; }

    public required bool IsZip { get; init; }

    public ModPackManifest? Manifest { get; init; }

    public required IReadOnlyList<ManifestIssue> Issues { get; init; }

    /// <summary>随包附带文件的条目。</summary>
    public int ItemsWithPayload { get; init; }

    /// <summary>只有指纹、需要接收端自行取得的条目。</summary>
    public int ItemsWithoutPayload { get; init; }

    public long DeclaredBytes { get; init; }

    public long ActualPayloadBytes { get; init; }

    /// <summary>被校验包文件本身的 SHA-256（用于安装前确认文件未被替换）。</summary>
    public string? PackFileSha256 { get; init; }

    public int ErrorCount => Issues.Count(i => i.Severity == "error");

    public int WarningCount => Issues.Count(i => i.Severity == "warning");
}

/// <summary>
/// 接收端的第一道闸门（规格 7.3 第 1–2 步）。
///
/// 只做校验，不落地任何文件。要拦截的东西：
/// - 格式/版本/AppID 不对；
/// - 条目键重复、依赖引用不存在的键、依赖成环；
/// - 成员名是绝对路径、含 <c>..</c>、带盘符、命中 Windows 保留名、大小写等价重名；
/// - 载荷路径与摘要不符、声明大小与实际不符；
/// - 总量超过给定上限。
///
/// 摘要校验用流式读取，不把整个 VPK 读进内存。
/// </summary>
public sealed class ModPackInspector
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public const long MaxManifestBytes = 16L * 1024 * 1024;

    /// <summary>
    /// 未显式指定上限时仍强制生效的默认解压总量上限。它独立于不可信清单声明的 bytes，
    /// 覆盖完整 5 GB 级联机库并留出余量，同时阻止声称「无限制」的高压缩比载荷耗尽磁盘/内存。
    /// </summary>
    public const long DefaultMaxTotalBytes = 8L * 1024 * 1024 * 1024;

    /// <param name="maxTotalBytes">载荷总量上限；0 表示使用默认上限（8 GiB）。</param>
    /// <param name="verifyPayloadStreams">为 false 时仅校验清单、ZIP 结构与外层文件 SHA-256（供安装器跳过冗余二次全量解压，由落盘流式解压边写边算哈希）。</param>
    public PackInspection Inspect(string path, long maxTotalBytes = 0, bool verifyPayloadStreams = true)
    {
        var issues = new List<ManifestIssue>();

        if (!File.Exists(path))
        {
            issues.Add(Error("pack-missing", $"联机包不存在：{path}"));
            return new PackInspection { Ok = false, IsZip = false, Issues = issues };
        }

        var isZip = string.Equals(Path.GetExtension(path), ".l4d2pack", StringComparison.OrdinalIgnoreCase);

        if (!isZip)
        {
            var fileLen = new FileInfo(path).Length;
            if (fileLen > MaxManifestBytes)
            {
                issues.Add(Error("manifest-too-large", $"清单文件过大（{fileLen / 1024 / 1024} MB），超过 {MaxManifestBytes / 1024 / 1024} MB 安全上限，已拒绝读取。"));
                return new PackInspection { Ok = false, IsZip = false, Issues = issues };
            }

            string packSha;
            using (var fs = File.OpenRead(path))
            {
                packSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            var manifest = TryParse(json, issues);
            if (manifest is null)
            {
                return new PackInspection { Ok = false, IsZip = false, Issues = issues, PackFileSha256 = packSha };
            }

            ValidateStructure(manifest, issues);
            ResolveInsideInstallation(manifest, issues);
            var totalBytes = SumDeclaredBytes(manifest, issues);

            return new PackInspection
            {
                Ok = issues.All(i => i.Severity != "error"),
                IsZip = false,
                Manifest = manifest,
                Issues = issues,
                ItemsWithPayload = 0,
                ItemsWithoutPayload = manifest.Items.Count,
                DeclaredBytes = totalBytes,
                PackFileSha256 = packSha,
            };
        }

        return InspectZip(path, maxTotalBytes, issues, verifyPayloadStreams);
    }

    private PackInspection InspectZip(string path, long maxTotalBytes, List<ManifestIssue> issues, bool verifyPayloadStreams)
    {
        try
        {
            // 0 不再表示「无上限」：必须给不可信 ZIP 一个独立于清单声明值的硬天花板。
            var effectiveMax = maxTotalBytes > 0 ? maxTotalBytes : DefaultMaxTotalBytes;

            string packSha;
            using (var fs = File.OpenRead(path))
            {
                packSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }

            using var zip = ZipFile.OpenRead(path);

            if (zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count)
            {
                issues.Add(Error("duplicate-zip-entry", "包内存在同名文件，无法唯一确定清单或载荷。"));
                return new PackInspection { Ok = false, IsZip = true, Issues = issues, PackFileSha256 = packSha };
            }

            var manifestEntry = zip.GetEntry("manifest.json");
            if (manifestEntry is null)
            {
                issues.Add(Error("manifest-missing", "ZIP 根目录没有 manifest.json。"));
                return new PackInspection { Ok = false, IsZip = true, Issues = issues, PackFileSha256 = packSha };
            }

            if (manifestEntry.Length > MaxManifestBytes)
            {
                issues.Add(Error("manifest-too-large", "manifest.json 超过 16 MB 上限。"));
                return new PackInspection { Ok = false, IsZip = true, Issues = issues, PackFileSha256 = packSha };
            }

            string json;
            using (var stream = manifestEntry.Open())
            {
                using var ms = new MemoryStream();
                var buf = new byte[65536];
                long totalRead = 0;
                int n;
                while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    totalRead += n;
                    if (totalRead > MaxManifestBytes)
                    {
                        issues.Add(Error("manifest-too-large", "manifest.json 解压后超过 16 MB 上限。"));
                        return new PackInspection { Ok = false, IsZip = true, Issues = issues, PackFileSha256 = packSha };
                    }
                    ms.Write(buf, 0, n);
                }
                json = Encoding.UTF8.GetString(ms.ToArray());
            }

            var manifest = TryParse(json, issues);
            if (manifest is null)
            {
                return new PackInspection { Ok = false, IsZip = true, Issues = issues };
            }

            ValidateStructure(manifest, issues);

            var declaredBytes = SumDeclaredBytes(manifest, issues);

            if (declaredBytes > effectiveMax)
            {
                issues.Add(Error("total-too-large",
                    $"声明总量 {declaredBytes / 1024 / 1024} MB 超过上限 {effectiveMax / 1024 / 1024} MB，已拒绝解压。"));
                return new PackInspection
                {
                    Ok = false,
                    IsZip = true,
                    Manifest = manifest,
                    Issues = issues,
                    DeclaredBytes = declaredBytes,
                    PackFileSha256 = packSha,
                };
            }

            long actualBytes = 0;
            var payloadHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declaredPayloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 去重缓存：多个 MOD 引用同一个 payload/<sha>.vpk 时仅解压哈希与计费一次，防止重复累加误触 8 GiB 上限
            var verifiedPayloads = new Dictionary<string, (long Bytes, string Sha256)>(StringComparer.OrdinalIgnoreCase);
            var withPayload = 0;
            var withoutPayload = 0;
            var abortInspection = false;

            foreach (var item in manifest.Items)
            {
                var hasPayload = item.Members.Any(m => !string.IsNullOrEmpty(m.Payload));
                if (hasPayload)
                {
                    withPayload++;
                }
                else
                {
                    withoutPayload++;
                }

                foreach (var member in item.Members)
                {
                    if (string.IsNullOrEmpty(member.Payload))
                    {
                        continue;
                    }

                    // 载荷路径也只允许 payload/<hex>.vpk 这一种形状
                    if (!IsSafePayloadPath(member.Payload))
                    {
                        issues.Add(Error("payload-path", $"载荷路径不合法：{member.Payload}", item.Key));
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(member.Sha256)
                        || !string.Equals(member.Payload, $"payload/{member.Sha256}.vpk", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(Error("payload-digest", "载荷路径与成员摘要不一致，无法验证文件。", item.Key));
                    }
                    declaredPayloads.Add(member.Payload);

                    var entry = zip.GetEntry(member.Payload);
                    if (entry is null)
                    {
                        issues.Add(Error("payload-missing", $"清单声明了 {member.Payload}，但 ZIP 里没有。", item.Key));
                        continue;
                    }

                    if (member.Bytes <= 0)
                    {
                        issues.Add(Error("payload-empty", $"载荷大小必须大于 0 字节（{member.Payload}）。", item.Key));
                        continue;
                    }

                    if (entry.Length != member.Bytes)
                    {
                        issues.Add(Error("payload-size",
                            $"载荷大小不符：声明 {member.Bytes}，实际 {entry.Length}（{member.Payload}）。", item.Key));
                    }

                    if (!verifyPayloadStreams)
                    {
                        if (!verifiedPayloads.ContainsKey(member.Payload))
                        {
                            if (!TryAddBytes(ref actualBytes, entry.Length, effectiveMax))
                            {
                                issues.Add(Error("total-too-large",
                                    $"载荷总大小超过安全上限 {effectiveMax / 1024 / 1024} MB，已中止校验。", item.Key));
                                abortInspection = true;
                                break;
                            }

                            verifiedPayloads[member.Payload] = (entry.Length, member.Sha256 ?? string.Empty);
                        }

                        continue;
                    }

                    if (verifiedPayloads.TryGetValue(member.Payload, out var cached))
                    {
                        if (cached.Bytes != member.Bytes)
                        {
                            issues.Add(Error("payload-size",
                                $"载荷实际解压字节与声明大小 {member.Bytes} 不符（{member.Payload}）。", item.Key));
                        }

                        if (!string.IsNullOrEmpty(member.Sha256) &&
                            !string.Equals(cached.Sha256, member.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(Error("payload-hash",
                                $"载荷摘要不符：声明 {Short(member.Sha256)}，实际 {Short(cached.Sha256)}（{member.Payload}）。", item.Key));
                        }

                        continue;
                    }

                    // 流式读取并边读边校验：既受总量上限约束，也受该成员声明大小约束。
                    // 即使 ZIP 头/清单谎报大小，实际解压出的每个字节也要计数后才能写出临时文件。
                    var remainingLimit = Math.Max(0, effectiveMax - actualBytes);
                    var entryLimit = Math.Min(remainingLimit, member.Bytes);
                    var (readBytes, hash, exceeded) = HashStreamWithLimit(entry, entryLimit);
                    actualBytes = checked(actualBytes + readBytes);

                    if (exceeded)
                    {
                        if (readBytes > remainingLimit)
                        {
                            issues.Add(Error("total-too-large",
                                $"实际解压字节已超过安全上限 {effectiveMax / 1024 / 1024} MB，已中止校验。", item.Key));
                        }
                        else
                        {
                            issues.Add(Error("payload-size",
                                $"载荷实际解压字节超过声明大小 {member.Bytes}（{member.Payload}），已中止校验。", item.Key));
                        }

                        abortInspection = true;
                        break;
                    }

                    verifiedPayloads[member.Payload] = (readBytes, hash);

                    if (!string.IsNullOrEmpty(member.Sha256) &&
                        !string.Equals(hash, member.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(Error("payload-hash",
                            $"载荷摘要不符：声明 {Short(member.Sha256)}，实际 {Short(hash)}（{member.Payload}）。", item.Key));
                    }

                    payloadHashes.Add(hash);
                }

                if (abortInspection)
                {
                    break;
                }
            }

            // ZIP 里多出来的未声明条目（包括 payload/ 下未声明的文件）一律拒绝
            foreach (var entry in zip.Entries)
            {
                if (string.Equals(entry.FullName, "manifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!declaredPayloads.Contains(entry.FullName))
                {
                    issues.Add(Error("extra-entry", $"ZIP 里有未声明的条目：{entry.FullName}"));
                }
            }

            return new PackInspection
            {
                Ok = issues.All(i => i.Severity != "error"),
                IsZip = true,
                Manifest = manifest,
                Issues = issues,
                ItemsWithPayload = withPayload,
                ItemsWithoutPayload = withoutPayload,
                DeclaredBytes = declaredBytes,
                ActualPayloadBytes = actualBytes,
                PackFileSha256 = packSha,
            };
        }
        catch (InvalidDataException ex)
        {
            issues.Add(Error("zip-invalid", $"不是有效的 ZIP：{ex.Message}"));
            return new PackInspection { Ok = false, IsZip = true, Issues = issues };
        }
        catch (Exception ex)
        {
            issues.Add(Error("zip-read", $"{ex.GetType().Name}: {ex.Message}"));
            return new PackInspection { Ok = false, IsZip = true, Issues = issues };
        }
    }

    private static ModPackManifest? TryParse(string json, List<ManifestIssue> issues)
    {
        ModPackManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModPackManifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            issues.Add(Error("manifest-json", $"清单 JSON 解析失败：{ex.Message}"));
            return null;
        }

        if (manifest is null)
        {
            issues.Add(Error("manifest-null", "清单为空。"));
            return null;
        }

        if (!string.Equals(manifest.Format, ModPackManifest.FormatId, StringComparison.Ordinal))
        {
            issues.Add(Error("format", $"format 必须是 {ModPackManifest.FormatId}，实际是 {manifest.Format}。"));
        }

        if (manifest.SchemaVersion is < 1 or > 2)
        {
            issues.Add(Error("schema-version",
                manifest.SchemaVersion > 2
                    ? $"清单版本 {manifest.SchemaVersion} 高于本程序支持的 2，需要升级。"
                    : $"清单版本 {manifest.SchemaVersion} 非法。"));
        }

        if (manifest.AppId != 550)
        {
            issues.Add(Error("app-id", $"appId 必须是 550，实际是 {manifest.AppId}。"));
        }

        // System.Text.Json 能把 JSON null 写进非 nullable 的集合属性；在统计/遍历前必须挡掉，
        // 否则纯清单路径会直接抛 NullReferenceException，而不是返回可读的校验问题。
        if (manifest.Items is null)
        {
            issues.Add(Error("items-null", "清单 items 不能为 null，必须是数组。"));
            return null;
        }

        foreach (var item in manifest.Items)
        {
            if (item is null)
            {
                issues.Add(Error("item-null", "清单 items 中不能包含 null 条目。"));
                return null;
            }

            if (item.Members is null)
            {
                issues.Add(Error("members-null", "条目 members 不能为 null，必须是数组。", item.Key));
                return null;
            }

            if (item.Requires is null)
            {
                issues.Add(Error("requires-null", "条目 requires 不能为 null，必须是数组。", item.Key));
                return null;
            }

            if (string.IsNullOrWhiteSpace(item.Key) || item.Requires.Any(string.IsNullOrWhiteSpace))
            {
                issues.Add(Error("item-key", "条目或依赖的键不能为空。"));
                return null;
            }

            if (item.Members.Any(m => m is null))
            {
                issues.Add(Error("member-null", "条目 members 中不能包含 null。", item.Key));
                return null;
            }
        }

        return manifest;
    }

    internal static bool IsManagedName(string? name) =>
        Optimization.SafehousePluginService.IsManagedPluginFileName(name) ||
        Optimization.LocalStagingService.IsStagedProxyFileName(name);

    internal static void ValidateStructure(ModPackManifest manifest, List<ManifestIssue> issues)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new List<string>();

        foreach (var item in manifest.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                issues.Add(Error("item-key", "条目缺少 key。"));
                continue;
            }

            if (!keys.Add(item.Key))
            {
                duplicates.Add(item.Key);
            }

            if (!string.IsNullOrWhiteSpace(item.WorkshopId) && !IsValidWorkshopId(item.WorkshopId))
            {
                issues.Add(Error("workshop-id", $"workshopId 必须是十进制数字：{item.WorkshopId}", item.Key));
            }

            if (item.Source is not ("workshop" or "local"))
            {
                issues.Add(Error("item-source", $"source 取值异常：{item.Source}", item.Key));
            }

            if (item.Scope is not ("all" or "host" or "personal" or "review"))
            {
                issues.Add(Warning("item-scope", $"scope 取值异常：{item.Scope}", item.Key));
            }

            // 成员名安全
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in item.Members)
            {
                if (!IsSafeFileName(member.Name) || !member.Name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(Error("member-name", $"成员名不安全：{member.Name}", item.Key));
                }

                if (IsManagedName(member.Name))
                    issues.Add(Error("managed-member", "联机包不能更改管理器维护的补丁、合包或本地代理。", item.Key));

                if (!seenNames.Add(member.Name))
                {
                    issues.Add(Error("member-duplicate", $"成员名重复（大小写等价）：{member.Name}", item.Key));
                }

                if (member.Bytes < 0)
                {
                    issues.Add(Error("member-size", $"成员大小非法：{member.Bytes}", item.Key));
                }

                if (!string.IsNullOrEmpty(member.Sha256))
                {
                    var ok = member.Sha256.Length == 64 && member.Sha256.All(Uri.IsHexDigit);
                    if (!ok)
                    {
                        issues.Add(Error("member-sha", $"成员摘要格式不对：{member.Sha256}", item.Key));
                    }
                }
            }
        }

        foreach (var key in duplicates)
        {
            issues.Add(Error("item-duplicate", $"条目键重复：{key}"));
        }

        // 依赖引用
        foreach (var item in manifest.Items)
        {
            foreach (var required in item.Requires)
            {
                if (!keys.Contains(required))
                {
                    issues.Add(Warning("require-missing", $"依赖了清单里不存在的键：{required}", item.Key));
                }
            }
        }

        // 成环
        var cycle = FindCycle(manifest);
        if (cycle is not null)
        {
            issues.Add(Error("require-cycle", $"依赖成环：{string.Join(" → ", cycle)}"));
        }

        // R-07：Schema v2 扩展字段（loadOrder / overrideRules）语义与安全上限校验，违规整包拒绝
        ValidateV2Extensions(manifest, keys, issues);
    }

    private static void ValidateV2Extensions(
        ModPackManifest manifest,
        HashSet<string> validItemKeys,
        List<ManifestIssue> issues)
    {
        if (manifest.LoadOrder is not null)
        {
            if (manifest.LoadOrder.Count > ShareCodeCodec.MaxLoadOrderCount)
            {
                issues.Add(Error(
                    "load-order-limit",
                    $"loadOrder 条目数（{manifest.LoadOrder.Count}）超出安全上限（{ShareCodeCodec.MaxLoadOrderCount}）。"));
            }
            else
            {
                foreach (var entryKey in manifest.LoadOrder)
                {
                    if (string.IsNullOrWhiteSpace(entryKey)
                        || entryKey.Length > ShareCodeCodec.MaxKeyLength
                        || entryKey.Any(c => c < 0x20))
                    {
                        issues.Add(Error("load-order-entry", $"loadOrder 包含非法或超长条目键：{entryKey}"));
                        continue;
                    }

                    if (!validItemKeys.Contains(entryKey))
                    {
                        issues.Add(Error("load-order-unknown-key", $"loadOrder 引用了清单 items 中不存在的条目键：{entryKey}"));
                    }
                }
            }
        }

        if (manifest.OverrideRules is not null)
        {
            if (manifest.OverrideRules.Count > ShareCodeCodec.MaxOverrideRuleCount)
            {
                issues.Add(Error(
                    "override-rule-limit",
                    $"overrideRules 条数（{manifest.OverrideRules.Count}）超出安全上限（{ShareCodeCodec.MaxOverrideRuleCount}）。"));
                return;
            }

            var totalPaths = 0;
            foreach (var rule in manifest.OverrideRules)
            {
                if (rule is null)
                {
                    issues.Add(Error("override-rule-null", "overrideRules 中不能包含 null 规则。"));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rule.WinnerKey)
                    || rule.WinnerKey.Length > ShareCodeCodec.MaxKeyLength
                    || rule.WinnerKey.Any(c => c < 0x20))
                {
                    issues.Add(Error("override-winner-key", $"overrideRules 包含非法或超长的 winnerKey：{rule.WinnerKey}"));
                }
                else if (!validItemKeys.Contains(rule.WinnerKey))
                {
                    issues.Add(Error("override-winner-missing", $"overrideRules 的胜出方键不在清单 items 中：{rule.WinnerKey}", rule.WinnerKey));
                }

                if (rule.WinnerTitle is not null && rule.WinnerTitle.Length > ShareCodeCodec.MaxWinnerTitleLength)
                {
                    issues.Add(Error("override-winner-title", $"overrideRules 的 winnerTitle 超出安全上限（{ShareCodeCodec.MaxWinnerTitleLength} 字符）。", rule.WinnerKey));
                }

                if (rule.ConflictPaths is null || rule.ConflictPaths.Count == 0)
                {
                    issues.Add(Error("override-paths-empty", "overrideRules 规则必须包含至少 1 条冲突路径。", rule.WinnerKey));
                    continue;
                }

                if (rule.ConflictPaths.Count > ShareCodeCodec.MaxPathsPerOverrideRule)
                {
                    issues.Add(Error(
                        "override-paths-limit",
                        $"单条 overrideRules 路径数（{rule.ConflictPaths.Count}）超出安全上限（{ShareCodeCodec.MaxPathsPerOverrideRule}）。",
                        rule.WinnerKey));
                    continue;
                }

                totalPaths += rule.ConflictPaths.Count;
                if (totalPaths > ShareCodeCodec.MaxTotalOverridePaths)
                {
                    issues.Add(Error(
                        "override-total-paths-limit",
                        $"overrideRules 总路径数超出安全上限（{ShareCodeCodec.MaxTotalOverridePaths}）。",
                        rule.WinnerKey));
                    break;
                }

                foreach (var conflictPath in rule.ConflictPaths)
                {
                    if (!ShareCodeCodec.IsSafeRelativeVpkEntryPath(conflictPath))
                    {
                        issues.Add(Error(
                            "override-path-invalid",
                            $"overrideRules 包含不安全或超长的资源路径：{conflictPath}",
                            rule.WinnerKey));
                    }
                }
            }
        }
    }

    private static List<string>? FindCycle(ModPackManifest manifest)
    {
        var graph = manifest.Items
            .GroupBy(i => i.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Requires.ToList(), StringComparer.Ordinal);

        // 依赖深度取决于导入文件，显式保存游标以免长链耗尽线程栈。
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(string Key, int Next)>();
        foreach (var root in graph.Keys)
        {
            if (done.Contains(root)) continue;
            visiting.Add(root);
            stack.Push((root, 0));
            while (stack.TryPop(out var frame))
            {
                var dependencies = graph[frame.Key];
                if (frame.Next == dependencies.Count)
                {
                    visiting.Remove(frame.Key);
                    done.Add(frame.Key);
                    continue;
                }

                stack.Push((frame.Key, frame.Next + 1));
                var next = dependencies[frame.Next];
                if (!graph.ContainsKey(next) || done.Contains(next)) continue;
                if (!visiting.Add(next))
                    return stack.Reverse().Select(f => f.Key).SkipWhile(k => k != next).Append(next).ToList();
                stack.Push((next, 0));
            }
        }

        return null;
    }

    private static readonly string[] ReservedPrefixes = { ".." };
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>绝对路径、父级跳出、盘符、保留名、非法字符一律拒绝。</summary>
    private static bool IsSafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(InvalidChars) >= 0)
        {
            return false;
        }

        if (name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            // 只允许纯文件名，不允许带目录
            return false;
        }

        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            return false;
        }

        var firstSegment = name.Split('.')[0];
        if (WindowsReservedNames.Contains(firstSegment))
        {
            return false;
        }

        _ = ReservedPrefixes;
        return true;
    }

    private static (long Bytes, string Sha256, bool Exceeded) HashStreamWithLimit(ZipArchiveEntry entry, long maxBytes)
    {
        var buffer = new byte[81920];
        long total = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = entry.Open();

        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            total = checked(total + read);
            if (total > maxBytes)
            {
                return (total, string.Empty, true);
            }

            hasher.AppendData(buffer, 0, read);
        }

        return (total, Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), false);
    }

    private static bool IsSafePayloadPath(string payload)
    {
        if (!payload.StartsWith("payload/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = payload["payload/".Length..];
        return rest.Length == 68
               && rest.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
               && rest[..64].All(Uri.IsHexDigit);
    }

    internal static bool TryAddBytes(ref long total, long next, long limit)
    {
        if (next < 0 || next > limit - total) return false;
        total += next;
        return true;
    }

    private static long SumDeclaredBytes(ModPackManifest manifest, List<ManifestIssue> issues)
    {
        var total = 0L;
        foreach (var item in manifest.Items)
        {
            foreach (var member in item.Members)
            {
                if (member.Bytes < 0)
                {
                    continue; // ValidateStructure 已报 member-size
                }

                if (!TryAddBytes(ref total, member.Bytes, long.MaxValue))
                {
                    issues.Add(Error("total-overflow", "清单声明的成员总大小溢出。", item.Key));
                    return long.MaxValue;
                }
            }
        }

        return total;
    }

    private static bool IsValidWorkshopId(string workshopId) =>
        workshopId.All(char.IsAsciiDigit) && ulong.TryParse(workshopId, out var value) && value > 0;

    /// <summary>清单里不该出现本机绝对路径。</summary>
    private static void ResolveInsideInstallation(ModPackManifest manifest, List<ManifestIssue> issues)
    {
        foreach (var item in manifest.Items)
        {
            foreach (var member in item.Members)
            {
                if (member.Name is null) continue;
                if (member.Name.Contains(':', StringComparison.Ordinal) || member.Name.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    issues.Add(Error("member-absolute", $"成员名像绝对路径：{member.Name}", item.Key));
                }
            }
        }
    }

    private static ManifestIssue Error(string code, string message, string? itemKey = null) =>
        new() { Severity = "error", Code = code, Message = message, ItemKey = itemKey };

    private static ManifestIssue Warning(string code, string message, string? itemKey = null) =>
        new() { Severity = "warning", Code = code, Message = message, ItemKey = itemKey };

    private static string Short(string? hash) =>
        string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash[..12];
}
