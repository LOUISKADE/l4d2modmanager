using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Scanning;

namespace L4D2Mods.Infrastructure.Packing;

public sealed record ExportResult
{
    public required bool Success { get; init; }
    public required string OutputPath { get; init; }
    public required bool WithFiles { get; init; }
    public int ItemCount { get; init; }
    public int MemberCount { get; init; }
    public long TotalBytes { get; init; }
    public DiskSpaceEstimate? DiskSpaceEstimate { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<string> Log { get; init; }
}

/// <summary>
/// 导出联机包（规格 7.2）。
///
/// 纯清单：只写 <c>manifest.json</c>，成员只有名字与指纹占位 —— 接收端需要自己订阅。
/// 带文件：ZIP 容器，载荷放 <c>payload/&lt;sha256&gt;.vpk</c>，相同字节只存一次。
///
/// 只导出**当前启用**的包；停用项不进清单，避免接收端被无关内容干扰。
/// </summary>
public sealed class ModPackExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly ModScanner _scanner = new();
    private readonly AddonListReader _addonListReader = new();
    private readonly DiskSpaceEstimator _diskSpaceEstimator;

    public ModPackExporter()
        : this(diskSpaceProbe: null, safetyMarginBytes: null)
    {
    }

    public ModPackExporter(IDiskSpaceProbe? diskSpaceProbe, long? safetyMarginBytes = null)
    {
        _diskSpaceEstimator = new DiskSpaceEstimator(
            diskSpaceProbe,
            safetyMarginBytes ?? DiskSpaceEstimator.DefaultSafetyMarginBytes);
    }

    /// <summary>纯只读预估导出所需目标卷与暂存卷空间（不写盘、不算大文件摘要）。</summary>
    public DiskSpaceEstimate EstimateExportSpace(
        GameInstallation installation,
        string outputPath,
        bool withFiles,
        IReadOnlySet<string>? selectedStableKeys = null)
    {
        var (manifest, payloads, _) = BuildManifest(installation, name: "estimate", selectedStableKeys: selectedStableKeys);
        var manifestBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(manifest, JsonOptions));

        if (!withFiles)
        {
            return _diskSpaceEstimator.Evaluate(new[]
            {
                new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Target, Bytes = manifestBytes, Label = "纯清单文件" },
                new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Staging, Bytes = Math.Max(4096L, manifestBytes), Label = "纯清单原子暂存" },
            });
        }

        var payloadBytes = payloads.Sum(p => p.Member.Bytes);
        var zipOverhead = ComputeZipStagingOverhead(payloadBytes, payloads.Count, manifestBytes);
        return _diskSpaceEstimator.Evaluate(new[]
        {
            new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Target, Bytes = payloadBytes, Label = "导出载荷数据" },
            new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Staging, Bytes = zipOverhead, Label = "ZIP 暂存清单与目录开销" },
        });
    }

    /// <summary>只构建清单，不写盘、不算大文件摘要。支持单选/多选（<paramref name="selectedStableKeys"/>）或整套已启用方案；可选携带 v2 冲突混搭规则与加载顺序。</summary>
    public (ModPackManifest Manifest, IReadOnlyList<(ModPackMember Member, string AbsolutePath)> Payloads, List<string> Log)
        BuildManifest(
            GameInstallation installation,
            string name,
            string? mode = null,
            IReadOnlySet<string>? selectedStableKeys = null,
            IReadOnlyDictionary<string, string>? titleByKey = null,
            IReadOnlyList<ModPackOverrideRule>? overrideRules = null,
            IReadOnlyList<string>? loadOrder = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var log = new List<string>();
        var groups = _scanner.Discover(installation, log);
        var addonList = _addonListReader.Read(installation.AddonListPath);

        var items = new List<ModPackItem>();
        var payloads = new List<(ModPackMember, string)>();
        var exportedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var physicalKeys = groups.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exportAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            // 绝不把管理器自动生成的托管补丁/合包 VPK（_00_l4d2mods_override.vpk 等）当作普通本地 MOD 打包发给好友，
            // 否则好友端缺少 override_patch_manifest.json 会直接锁死冲突补丁引擎。
            if (Optimization.SafehousePluginService.IsManagedPluginFileName(group.RelativeKey)
                || Optimization.SafehousePluginService.IsManagedPluginFileName(group.Primary.Name))
            {
                log.Add($"已跳过托管补丁 VPK：{group.Primary.Name}（冲突规则请通过清单 v2 规则同步，不直接打包本机补丁二进制）。");
                continue;
            }

            var listed = addonList.Find(group.RelativeKey);
            if (selectedStableKeys is not null)
            {
                if (!selectedStableKeys.Contains(group.Key))
                {
                    continue;
                }
            }
            else if (listed?.Enabled != true)
            {
                continue;
            }

            // 若启用了本地化免热加载硬链接代理（_lm_<id>.vpk），导出时自动还原为标准 workshop:<id> 与 <id>.vpk 供好友识别
            var stagedWid = Optimization.LocalStagingService.TryExtractWorkshopId(group.Primary.Name);
            var effectiveWorkshopId = stagedWid ?? ModScanner.ResolveWorkshopId(group);
            var effectiveKey = stagedWid is not null ? $"workshop:{stagedWid}" : group.Key;
            // 独立分卷仍沿用联机清单旧键；同号单包在库中时不能冒用其身份。
            if (group.IndexFile is not null && effectiveWorkshopId is not null
                && !physicalKeys.Contains($"workshop:{effectiveWorkshopId}"))
            {
                effectiveKey = $"workshop:{effectiveWorkshopId}";
                exportAliases[group.Key] = effectiveKey;
            }
            if (!exportedKeys.Add(effectiveKey))
            {
                continue;
            }

            var effectiveSource = (stagedWid is not null || group.Source == ModSource.Workshop) ? "workshop" : "local";

            var displayName = titleByKey is not null
                              && (titleByKey.TryGetValue(group.Key, out var knownTitle)
                                  || titleByKey.TryGetValue(effectiveKey, out knownTitle))
                              && !string.IsNullOrWhiteSpace(knownTitle)
                ? knownTitle
                : Path.GetFileNameWithoutExtension(group.Primary.Name);
            var members = new List<ModPackMember>();

            foreach (var (file, role) in EnumerateGroupFilesWithRole(group))
            {
                var memberName = stagedWid is not null && file.FullName.Equals(group.Primary.FullName, StringComparison.OrdinalIgnoreCase)
                    ? $"{stagedWid}.vpk"
                    : Path.GetFileName(file.FullName);
                var member = new ModPackMember
                {
                    Name = memberName,
                    Role = role,
                    Sha256 = string.Empty,
                    Bytes = file.Length,
                    Payload = null,
                };
                members.Add(member);
                payloads.Add((member, file.FullName));
            }

            items.Add(new ModPackItem
            {
                Key = effectiveKey,
                WorkshopId = effectiveWorkshopId,
                Source = effectiveSource,
                Title = displayName,
                // 用户明确勾选/单独导出时，接收端需要的是「可用」的分享包，因此强制启用；
                // 只有「整套当前方案」导出才沿用磁盘上的启停状态（并已过滤掉停用项）。
                Enabled = selectedStableKeys is not null ? true : (listed?.Enabled ?? true),
                Scope = "review",
                Evidence = "unknown",
                VersionState = "unknown",
                Members = members,
            });
        }

        // 仅保留胜出方属于本次导出范围的覆盖规则与加载顺序
        string ExportKey(string key) => exportAliases.GetValueOrDefault(key, key);
        var filteredOverrides = overrideRules?
            .Select(r => r with { WinnerKey = ExportKey(r.WinnerKey) })
            .Where(r => r.ConflictPaths.Count > 0 && exportedKeys.Contains(r.WinnerKey))
            .ToList();
        var filteredOrder = loadOrder?
            .Select(ExportKey)
            .Where(k => exportedKeys.Contains(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var isV2 = (filteredOverrides is { Count: > 0 }) || (filteredOrder is { Count: > 0 });

        log.Add($"导出条目 {items.Count} 个，物理成员 {payloads.Count} 个{(isV2 ? $"（含 {filteredOverrides?.Count ?? 0} 条混搭规则与加载顺序，Schema v2）" : string.Empty)}。");
        log.Add("scope 一律先标 review：没有作者声明或实测证据前，不猜「全员需要」还是「仅房主」。");

        var manifest = new ModPackManifest
        {
            SchemaVersion = isV2 ? 2 : 1,
            PackId = Guid.NewGuid().ToString(),
            Revision = 1,
            Name = name,
            CreatedUtc = DateTimeOffset.UtcNow.ToString("O"),
            Purpose = "coop",
            Mode = mode,
            Items = items,
            OverrideRules = filteredOverrides is { Count: > 0 } ? filteredOverrides : null,
            LoadOrder = filteredOrder is { Count: > 0 } ? filteredOrder : null,
        };

        return (manifest, payloads, log);
    }

    public ExportResult Export(
        GameInstallation installation,
        string outputPath,
        string name,
        bool withFiles = false,
        long maxBytes = 0,
        string? mode = null,
        IReadOnlySet<string>? selectedStableKeys = null,
        IReadOnlyDictionary<string, string>? titleByKey = null,
        IReadOnlyList<ModPackOverrideRule>? overrideRules = null,
        IReadOnlyList<string>? loadOrder = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var log = new List<string>();
        var (manifest, payloads, buildLog) = BuildManifest(
            installation, name, mode, selectedStableKeys, titleByKey, overrideRules, loadOrder);
        log.AddRange(buildLog);

        ExportResult Reject(string message) => new()
        {
            Success = false, OutputPath = outputPath, WithFiles = withFiles,
            Error = message, Log = log,
        };

        if (manifest.Items.Count == 0) return Reject("没有可导出的条目。");

        // Apply the receiver's rules after selection and alias mapping, before hashing or replacing anything.
        var issues = new List<ManifestIssue>();
        ModPackInspector.ValidateStructure(manifest, issues);
        if (issues.FirstOrDefault(issue => issue.Severity == "error") is { } error)
            return Reject(error.Code == "load-order-limit"
                ? $"加载顺序最多包含 {ShareCodeCodec.MaxLoadOrderCount} 项。请减少勾选项，或取消携带冲突混搭规则与加载顺序。"
                : error.Message);

        var fullOutput = Path.GetFullPath(outputPath);
        if (fullOutput.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fullOutput, Path.GetFullPath(installation.AddonListPath), StringComparison.OrdinalIgnoreCase))
        {
            return Reject("不能用分享包覆盖游戏配置或 VPK 文件，请选择其他导出路径。");
        }

        var directory = Path.GetDirectoryName(fullOutput);

        if (!withFiles)
        {
            // 纯清单：先校验目标/暂存卷空间，再写临时文件并原子替换
            var text = JsonSerializer.Serialize(manifest, JsonOptions);
            var textBytes = Encoding.UTF8.GetByteCount(text);
            if (textBytes > ModPackInspector.MaxManifestBytes) return Reject("清单过大，请减少勾选项后重试。");
            var manifestSpace = _diskSpaceEstimator.Evaluate(new[]
            {
                new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Target, Bytes = textBytes, Label = "纯清单文件" },
                new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Staging, Bytes = Math.Max(4096L, textBytes), Label = "纯清单原子暂存" },
            });
            log.Add(manifestSpace.Summary);
            if (!manifestSpace.HasSufficientSpace)
            {
                return new ExportResult
                {
                    Success = false,
                    OutputPath = outputPath,
                    WithFiles = false,
                    ItemCount = manifest.Items.Count,
                    MemberCount = payloads.Count,
                    TotalBytes = payloads.Sum(p => p.Item1.Bytes),
                    DiskSpaceEstimate = manifestSpace,
                    Error = manifestSpace.InsufficientSpaceMessage,
                    Log = log,
                };
            }

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempJson = outputPath + $".l4d2mods-{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempJson, text, new UTF8Encoding(false));
                File.Move(tempJson, outputPath, overwrite: true);
            }
            catch
            {
                if (File.Exists(tempJson)) File.Delete(tempJson);
                throw;
            }

            log.Add($"已写出纯清单 {text.Length} 字符；成员未附带文件，接收端需自行订阅或导入。");

            return new ExportResult
            {
                Success = true,
                OutputPath = outputPath,
                WithFiles = false,
                ItemCount = manifest.Items.Count,
                MemberCount = payloads.Count,
                TotalBytes = payloads.Sum(p => p.Item1.Bytes),
                DiskSpaceEstimate = manifestSpace,
                Log = log,
            };
        }

        // 带文件：先流式算摘要，再打包到临时文件并原子重命名
        var totalBytes = payloads.Sum(p => p.Item1.Bytes);
        // 与导入端使用同一个默认硬上限，避免导出端生成一个接收端必然拒收的超大包。
        var effectiveMaxBytes = maxBytes > 0 ? maxBytes : ModPackInspector.DefaultMaxTotalBytes;
        if (totalBytes > effectiveMaxBytes)
        {
            return new ExportResult
            {
                Success = false,
                OutputPath = outputPath,
                WithFiles = true,
                TotalBytes = totalBytes,
                Error = $"载荷 {totalBytes / 1024 / 1024} MB 超过上限 {effectiveMaxBytes / 1024 / 1024} MB；请减少勾选项、用 --max-bytes 显式放宽（需接收端同样放宽），或改用纯清单。",
                Log = log,
            };
        }

        var byHash = new Dictionary<string, (string Path, long Bytes)>(StringComparer.Ordinal);
        var updatedItems = new List<ModPackItem>();
        // ModPackMember 是值相等的 record：不同目录下同名同大小的两个成员会相等。
        // 用对象身份建立映射，避免把 A 的字节/摘要算到 B 的名下（旧实现按值比较会取错来源）。
        var sourceByMember = new Dictionary<ModPackMember, string>(ReferenceEqualityComparer.Instance);
        foreach (var (member, path) in payloads)
        {
            sourceByMember[member] = path;
        }

        foreach (var item in manifest.Items)
        {
            var newMembers = new List<ModPackMember>();

            foreach (var member in item.Members)
            {
                var source = sourceByMember[member];

                string hash;
                using (var fs = File.OpenRead(source))
                {
                    hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                }

                byHash.TryAdd(hash, (source, member.Bytes));

                newMembers.Add(member with
                {
                    Sha256 = hash,
                    Payload = $"payload/{hash}.vpk",
                });
            }

            updatedItems.Add(item with { Members = newMembers, VersionState = "known" });
        }

        manifest = manifest with { Items = updatedItems };
        var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
        var manifestJsonBytes = Encoding.UTF8.GetByteCount(manifestJson);
        if (manifestJsonBytes > ModPackInspector.MaxManifestBytes) return Reject("清单过大，请减少勾选项后重试。");
        var uniquePayloadBytes = byHash.Values.Sum(v => v.Bytes);
        var zipOverheadBytes = ComputeZipStagingOverhead(uniquePayloadBytes, byHash.Count, manifestJsonBytes);

        // 写 ZIP 暂存包前先核验目标/暂存卷空间；不足时零写入干净返回。
        var zipSpace = _diskSpaceEstimator.Evaluate(new[]
        {
            new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Target, Bytes = uniquePayloadBytes, Label = "去重后载荷数据" },
            new DiskSpaceDemand { Path = outputPath, Role = DiskSpaceRole.Staging, Bytes = zipOverheadBytes, Label = "ZIP 暂存清单与目录开销" },
        });
        log.Add(zipSpace.Summary);
        if (!zipSpace.HasSufficientSpace)
        {
            return new ExportResult
            {
                Success = false,
                OutputPath = outputPath,
                WithFiles = true,
                ItemCount = manifest.Items.Count,
                MemberCount = byHash.Count,
                TotalBytes = totalBytes,
                DiskSpaceEstimate = zipSpace,
                Error = zipSpace.InsufficientSpaceMessage,
                Log = log,
            };
        }

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempZip = outputPath + $".l4d2mods-{Guid.NewGuid():N}.tmp";
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var stream = manifestEntry.Open())
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(manifestJson);
                }

                foreach (var (hash, info) in byHash)
                {
                    var entry = zip.CreateEntry($"payload/{hash}.vpk", CompressionLevel.Fastest);
                    using var target = entry.Open();
                    using var source = File.OpenRead(info.Path);
                    // 工坊可能在初次计算摘要与实际压缩之间更新文件。
                    using var check = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = source.Read(buffer)) > 0)
                    {
                        check.AppendData(buffer, 0, read);
                        target.Write(buffer, 0, read);
                    }
                    if (source.Position != info.Bytes ||
                        !string.Equals(Convert.ToHexString(check.GetHashAndReset()), hash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"打包期间文件已改变：{Path.GetFileName(info.Path)}。请重新导出。");
                }
            }

            File.Move(tempZip, outputPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }

            throw;
        }

        log.Add($"已打包 {manifest.Items.Count} 个条目、{byHash.Count} 份唯一载荷（去重后）。");

        return new ExportResult
        {
            Success = true,
            OutputPath = outputPath,
            WithFiles = true,
            ItemCount = manifest.Items.Count,
            MemberCount = byHash.Count,
            TotalBytes = totalBytes,
            DiskSpaceEstimate = zipSpace,
            Log = log,
        };
    }

    private static long ComputeZipStagingOverhead(long payloadBytes, int entryCount, long manifestBytes)
    {
        var framing = Math.Max(64L * 1024, (long)entryCount * 512 + payloadBytes / 200);
        return DiskSpaceEstimator.SaturatingAdd(manifestBytes, framing);
    }

    private static IEnumerable<(FileInfo File, string Role)> EnumerateGroupFilesWithRole(ModGroup group)
    {
        if (group.IndexFile is not null)
        {
            // The preview and both export formats must exclude unrelated files sharing the same stem.
            var summary = new Vpk.ValvePakVpkReader().Read(group.IndexFile.FullName);
            if (!summary.Succeeded)
                throw new InvalidDataException($"无法核对分卷索引 {group.IndexFile.Name}，请先检查该 MOD。");
            if (group.MissingVolumeProblem(summary) is { } missing)
                throw new InvalidDataException(missing);

            var referenced = summary.ReferencedArchiveIndices.ToHashSet();
            yield return (group.IndexFile, "directory");
            foreach (var (seq, file) in group.Volumes)
            {
                if (referenced.Contains(seq)) yield return (file, "archive");
            }

            yield break;
        }

        if (group.SingleFile is not null)
        {
            yield return (group.SingleFile, "vpk");
            yield break;
        }

        foreach (var (_, file) in group.Volumes)
        {
            yield return (file, "archive");
        }
    }

    public static string SerializeManifest(ModPackManifest manifest) =>
        JsonSerializer.Serialize(manifest, JsonOptions);

    public static ModPackManifest? DeserializeManifest(string json) =>
        JsonSerializer.Deserialize<ModPackManifest>(json, JsonOptions);
}
