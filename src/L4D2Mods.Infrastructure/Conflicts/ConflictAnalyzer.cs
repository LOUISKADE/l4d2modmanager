using System.Diagnostics;
using System.Runtime.InteropServices;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Conflicts;

/// <summary>某个资源路径的一个提供者。</summary>
public sealed record ConflictProvider
{
    public required string StableKey { get; init; }

    public required string DisplayName { get; init; }

    public uint Crc32 { get; init; }

    public uint Length { get; init; }

    /// <summary>preload/SmallData 的摘要；仅比较目录信息时用来发现「CRC=0、长度相同但 preload 内容不同」。</summary>
    public string? PreloadHash { get; init; }
}

/// <summary>
/// 同一资源路径被多个启用包覆盖。
/// <see cref="SameContent"/> 为 true 表示目录里记录的 CRC 与长度都一样 —— 实际内容大概率相同，
/// 可以折叠显示；false 才是真正需要玩家注意的覆盖。
/// </summary>
public sealed record ResourceConflict
{
    public required string EntryPath { get; init; }

    public required IReadOnlyList<ConflictProvider> Providers { get; init; }

    public bool SameContent { get; init; }

    /// <summary>路径所属的顶层目录，用来给玩家一个「这是贴图/模型/脚本」的直觉。</summary>
    public string TopLevel { get; init; } = string.Empty;

    /// <summary>
    /// 工坊元数据（<c>addoninfo.txt</c>、<c>addonimage.*</c>）。
    /// 它们只影响工坊页面的展示，不影响游戏内表现，按规格 5.2 折叠掉，不算真冲突。
    /// </summary>
    public bool IsMetadata { get; init; }
}

public sealed record ConflictReport
{
    public required int TotalMods { get; init; }

    public required int EnabledMods { get; init; }

    /// <summary>成功读到目录、真正参与比对的包数（坏包会少于启用数）。</summary>
    public required int AnalyzedMods { get; init; }

    public required int TotalEntries { get; init; }

    public required IReadOnlyList<ResourceConflict> Conflicts { get; init; }

    /// <summary>排除元数据后的真实资源冲突。</summary>
    public int ResourceConflicts => Conflicts.Count(c => !c.IsMetadata);

    /// <summary>被折叠掉的元数据重叠（addoninfo / addonimage）。</summary>
    public int MetadataOverlaps => Conflicts.Count(c => c.IsMetadata);

    public int IdenticalCount => Conflicts.Count(c => !c.IsMetadata && c.SameContent);

    public int DifferingCount => Conflicts.Count(c => !c.IsMetadata && !c.SameContent);

    /// <summary>启用且在白名单中合法跳过的非 VPK 工坊分发包数（如 L4N 压缩分包，不算未检查坏包）。</summary>
    public int WhitelistedSkippedMods { get; init; }

    /// <summary>启用但未能完成目录解析的包数（坏包、缺分卷索引等）。白名单非 VPK 包不计入。</summary>
    public int SkippedMods => Math.Max(0, EnabledMods - AnalyzedMods - WhitelistedSkippedMods);

    /// <summary>是否存在启用但未成功检查的包。</summary>
    public bool HasUncheckedMods => SkippedMods > 0;

    public Dictionary<string, List<string>> BuildResourcePathsByMod()
    {
        var paths = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var conflict in Conflicts)
        {
            if (conflict.IsMetadata) continue;
            foreach (var provider in conflict.Providers)
            {
                if (!paths.TryGetValue(provider.StableKey, out var list))
                {
                    paths[provider.StableKey] = list = new List<string>();
                }

                list.Add(conflict.EntryPath);
            }
        }

        return paths;
    }

    public required TimeSpan Elapsed { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
}

/// <summary>冲突报告来源：区分“磁盘当前配置报告”与“未提交草稿预检报告”。</summary>
public enum ConflictReportSource
{
    Disk = 0,
    DraftPreview = 1,
}

/// <summary>可注入的冲突分析契约（支持同步与可取消异步调用，便于确定性竞态测试）。</summary>
public interface IConflictAnalyzer
{
    ConflictReport Analyze(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool>? enabledOverrides = null,
        IReadOnlyDictionary<string, string>? titleByKey = null,
        CancellationToken cancellationToken = default);

    Task<ConflictReport> AnalyzeAsync(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool>? enabledOverrides = null,
        IReadOnlyDictionary<string, string>? titleByKey = null,
        CancellationToken cancellationToken = default) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<ConflictReport>(cancellationToken)
            : Task.Run(() => Analyze(installation, enabledOverrides, titleByKey, cancellationToken), cancellationToken);
}

/// <summary>
/// F06 文件冲突引擎。
///
/// 规则（规格 5.2）：
/// - 只看**当前启用**的包；停用项不进入当前告警。
/// - 以「规范化路径」分桶，只有多个候选的桶才继续比较。
/// - 长度或 CRC 不同 → 内容不同；CRC 与长度都相同 → 视为同内容可折叠。
/// - 只读 VPK 目录，不读正文。能发现「同路径不同版本」，但不能证明正文一致。
///
/// 已知边界：CRC32 有碰撞可能，正文损坏也不会反映在目录 CRC 上。
/// 所以这里的「同内容」是**目录层面的判断**，导出/联机对齐时仍需正文摘要确认。
/// </summary>
public sealed class ConflictAnalyzer : IConflictAnalyzer
{
    private readonly ModScanner _scanner;
    private readonly IVpkReader _vpkReader;
    private readonly AddonListReader _addonListReader;

    public ConflictAnalyzer(ModScanner? scanner = null, IVpkReader? vpkReader = null)
    {
        _vpkReader = vpkReader ?? new Vpk.ValvePakVpkReader();
        _scanner = scanner ?? new ModScanner(_vpkReader);
        _addonListReader = new AddonListReader();
    }

    public ConflictReport Analyze(
        GameInstallation installation,
        CancellationToken cancellationToken = default) =>
        Analyze(installation, enabledOverrides: null, titleByKey: null, cancellationToken);

    public Task<ConflictReport> AnalyzeAsync(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool>? enabledOverrides = null,
        IReadOnlyDictionary<string, string>? titleByKey = null,
        CancellationToken cancellationToken = default) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<ConflictReport>(cancellationToken)
            : Task.Run(() => Analyze(installation, enabledOverrides, titleByKey, cancellationToken), cancellationToken);

    /// <summary>
    /// 分析资源冲突。可传入 <paramref name="enabledOverrides"/>（用于预览草稿/切换方案的冲突）
    /// 与 <paramref name="titleByKey"/>（用于显示真实 MOD 名称而非纯文件名）。
    /// </summary>
    public ConflictReport Analyze(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool>? enabledOverrides,
        IReadOnlyDictionary<string, string>? titleByKey,
        CancellationToken cancellationToken = default) =>
        Analyze(installation, enabledOverrides, titleByKey, preDiscovered: null, preReadAddonList: null, cancellationToken);

    /// <summary>
    /// 冲突分析扩展重载：支持复用单轮扫描已完成的目录发现与 addonlist 读取结果，并跳过白名单非 VPK 工坊包。
    /// </summary>
    public ConflictReport Analyze(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool>? enabledOverrides,
        IReadOnlyDictionary<string, string>? titleByKey,
        ModDiscoveryResult? preDiscovered,
        AddonListDocument? preReadAddonList = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? whitelistedNonVpkKeys = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        var diagnostics = new List<string>();

        var groups = preDiscovered?.Groups ?? _scanner.Discover(installation, diagnostics);
        var addonList = preReadAddonList ?? _addonListReader.Read(installation.AddonListPath);

        var enabled = new List<ModGroup>();
        foreach (var group in groups)
        {
            // 管理器自身生成的覆盖补丁与 VMT 修复补丁不计入冲突源，避免自相冲突噪音
            if (SafehousePluginService.IsManagedPluginFileName(group.RelativeKey))
            {
                continue;
            }

            bool isEnabled;
            if (enabledOverrides is not null && enabledOverrides.TryGetValue(group.Key, out var overridden))
            {
                isEnabled = overridden;
            }
            else
            {
                isEnabled = addonList.Find(group.RelativeKey)?.Enabled == true;
            }

            if (isEnabled)
            {
                enabled.Add(group);
            }
        }

        diagnostics.Add($"共 {groups.Count} 个包，其中启用 {enabled.Count} 个（停用与未列出的不参与冲突判断）。");

        // 大多数路径只有一个来源，直到第二个包命中才创建提供者列表。
        var buckets = new Dictionary<string, Bucket>(StringComparer.OrdinalIgnoreCase);
        var totalEntries = 0;
        var analyzed = 0;
        var whitelistedSkipped = 0;

        foreach (var group in enabled)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var label = group.Primary.Name;
            var isKeyWhitelisted = whitelistedNonVpkKeys is not null && whitelistedNonVpkKeys.Contains(group.Key);

            // R-02：绝不盲信历史白名单键！始终优先尝试按正常 VPK 解析；
            // 仅当该文件当前确实无法按标准 VPK 解析、且文件头嗅探确认仍属于非 VPK 分发容器候选时，白名单才生效跳过。
            if (!group.HasIndex)
            {
                if (isKeyWhitelisted && ArchiveHeaderSniffer.Sniff(group.Primary.FullName).IsNonVpkDistributionCandidate)
                {
                    whitelistedSkipped++;
                    diagnostics.Add($"{label}: 白名单非 VPK 分发包，安全跳过冲突比对。");
                }
                else
                {
                    diagnostics.Add($"{label}: 缺少 _dir.vpk 索引，跳过。");
                }

                continue;
            }

            IReadOnlyList<VpkEntryRef> details;
            try
            {
                details = _vpkReader.ListEntryDetails(group.Primary.FullName, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (isKeyWhitelisted && ArchiveHeaderSniffer.Sniff(group.Primary.FullName, ex.Message).IsNonVpkDistributionCandidate)
                {
                    whitelistedSkipped++;
                    diagnostics.Add($"{label}: 白名单非 VPK 分发包，安全跳过冲突比对。");
                }
                else
                {
                    diagnostics.Add($"{label}: 读取目录失败（{ex.GetType().Name}: {ex.Message}），跳过。");
                }

                continue;
            }

            analyzed++;
            var displayName = titleByKey is not null && titleByKey.TryGetValue(group.Key, out var knownTitle) && !string.IsNullOrWhiteSpace(knownTitle)
                ? knownTitle
                : Path.GetFileNameWithoutExtension(group.Primary.Name);

            if (buckets.Count == 0) buckets.EnsureCapacity(details.Count);
            foreach (var entry in details)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalEntries++;
                var key = NormalizePath(entry.Path);

                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(buckets, key, out var found);
                if (!found)
                {
                    bucket = new Bucket(group.Key, displayName, entry);
                    continue;
                }

                // 同一包的目录连续处理，重复路径只保留第一条。
                if (bucket.Providers is null)
                {
                    if (bucket.Key == group.Key) continue;
                    bucket.Providers = new List<ConflictProvider>(2)
                    {
                        CreateProvider(bucket.Key, bucket.Title, bucket.Entry),
                    };
                }
                else if (bucket.Providers[^1].StableKey == group.Key)
                {
                    continue;
                }

                bucket.Providers.Add(CreateProvider(group.Key, displayName, entry));
            }
        }

        var conflicts = new List<ResourceConflict>();
        foreach (var (path, bucket) in buckets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bucket.Providers is not { } providers) continue;

            var first = providers[0];
            var same = providers.All(p =>
                p.Crc32 == first.Crc32
                && p.Length == first.Length
                && string.Equals(p.PreloadHash, first.PreloadHash, StringComparison.OrdinalIgnoreCase));

            conflicts.Add(new ResourceConflict
            {
                EntryPath = path,
                Providers = providers,
                SameContent = same,
                TopLevel = path.Contains('/', StringComparison.Ordinal) ? path[..path.IndexOf('/', StringComparison.Ordinal)] : "(root)",
                IsMetadata = IsMetadataPath(path),
            });
        }

        // 排序：真实资源冲突 > 元数据；同组内内容不同的优先，其次路径
        conflicts.Sort((a, b) =>
        {
            var byMeta = a.IsMetadata.CompareTo(b.IsMetadata);
            if (byMeta != 0)
            {
                return byMeta;
            }

            var byContent = a.SameContent.CompareTo(b.SameContent);
            return byContent != 0 ? byContent : string.CompareOrdinal(a.EntryPath, b.EntryPath);
        });

        sw.Stop();

        return new ConflictReport
        {
            TotalMods = groups.Count,
            EnabledMods = enabled.Count,
            AnalyzedMods = analyzed,
            WhitelistedSkippedMods = whitelistedSkipped,
            TotalEntries = totalEntries,
            Conflicts = conflicts,
            Elapsed = sw.Elapsed,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// 判断是不是工坊元数据。这类文件只服务工坊页面展示，不进游戏资源查找，
    /// 多个包同时带它属于正常现象，不该报警。
    /// </summary>
    private static bool IsMetadataPath(string path)
    {
        if (path.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        var name = path.ToLowerInvariant();
        return name == "addoninfo.txt"
               || name.StartsWith("addonimage", StringComparison.Ordinal)
               || name == "addonicon.jpg"
               || name == "addonicon.png";
    }

    private struct Bucket(string key, string title, VpkEntryRef entry)
    {
        public readonly string Key = key;
        public readonly string Title = title;
        public readonly VpkEntryRef Entry = entry;
        public List<ConflictProvider>? Providers;
    }

    private static ConflictProvider CreateProvider(string key, string title, VpkEntryRef entry) => new()
    {
        StableKey = key,
        DisplayName = title,
        Crc32 = entry.Crc32,
        Length = entry.Length,
        PreloadHash = entry.PreloadHash,
    };

    /// <summary>统一分隔符并转小写；保留原路径用于展示由调用方负责。</summary>
    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
}
