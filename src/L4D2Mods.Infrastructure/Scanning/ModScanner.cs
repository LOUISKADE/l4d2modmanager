using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;

namespace L4D2Mods.Infrastructure.Scanning;

/// <summary>
/// 一组物理文件构成的逻辑 MOD。拆卷时 <see cref="IndexFile"/> 是 <c>_dir.vpk</c>，
/// 其余分卷在 <see cref="Volumes"/> 里；单文件包两者只有一个。
/// </summary>
public sealed record ModGroup
{
    /// <summary>逻辑键，含来源前缀，例如 <c>workshop:3254847741</c>。</summary>
    public required string Key { get; init; }

    /// <summary>去掉扩展名与分卷序号的基名，例如 <c>bigmap</c>（来自 <c>bigmap_dir.vpk</c>）。</summary>
    public required string BaseName { get; init; }

    public required ModSource Source { get; init; }

    /// <summary>相对 addons 目录的主文件名，例如 <c>workshop/3254847741.vpk</c>。</summary>
    public required string RelativeKey { get; init; }

    public FileInfo? IndexFile { get; init; }

    public FileInfo? SingleFile { get; init; }

    public IReadOnlyList<(int Seq, FileInfo File)> Volumes { get; init; } = Array.Empty<(int, FileInfo)>();

    public bool HasIndex => IndexFile is not null || SingleFile is not null;

    public FileInfo Primary => IndexFile ?? SingleFile ?? Volumes[0].File;

    /// <summary>
    /// 只依赖文件名、大小与修改时间的指纹。用于判断「这个包自上次索引以来是否变过」，
    /// 不需要读文件内容，也不受重命名外层目录影响。
    /// </summary>
    public string StatFingerprint => ComputeStatFingerprint(this);

    public static string ComputeStatFingerprint(ModGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var sb = new StringBuilder(256);
        sb.Append(group.Key.ToLowerInvariant()).Append('\n');

        void Append(FileInfo file, string role)
        {
            sb.Append(role).Append('|')
              .Append(file.Name.ToLowerInvariant()).Append('|')
              .Append(file.Length).Append('|')
              .Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        }

        if (group.IndexFile is not null)
        {
            Append(group.IndexFile, "dir");
        }

        if (group.SingleFile is not null)
        {
            Append(group.SingleFile, "single");
        }

        foreach (var (seq, file) in group.Volumes.OrderBy(v => v.Seq))
        {
            Append(file, $"v{seq:D3}");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

/// <summary>
/// 一次发现结果。除了分组，还带「来源根是否存在、枚举是否完整」，
/// 供增量索引在目录临时不可用时避免把整库误删。
/// </summary>
public sealed record ModDiscoveryResult
{
    public required IReadOnlyList<ModGroup> Groups { get; init; }
    public bool LocalRootExists { get; init; }
    public bool LocalEnumerationComplete { get; init; }
    public bool WorkshopRootExists { get; init; }
    public bool WorkshopEnumerationComplete { get; init; }
    public bool LocalComplete => LocalRootExists && LocalEnumerationComplete;
    public bool WorkshopComplete => WorkshopRootExists && WorkshopEnumerationComplete;
    public bool IsComplete => LocalComplete && WorkshopComplete;

    public bool IsSourceComplete(ModSource source) => source switch
    {
        ModSource.Local => LocalComplete,
        ModSource.Workshop => WorkshopComplete,
        _ => IsComplete,
    };
}

/// <summary>
/// F02：按来源枚举 VPK，识别单文件 / <c>_dir.vpk</c> 拆卷，建立逻辑 MOD 与物理位置。
/// 拆成两段以便增量索引：<see cref="Discover"/> 只做枚举与分组（快），
/// <see cref="Inspect"/> 才读 VPK 目录（贵）。
/// 只读：绝不修改游戏目录。
/// </summary>
public sealed class ModScanner
{
    private static readonly Regex VolumeRegex = new(@"^(?<base>.+)_(?<seq>[0-9]{3})$", RegexOptions.Compiled);
    private static readonly Regex DirRegex = new(@"^(?<base>.+)_dir$", RegexOptions.Compiled);
    private static readonly Regex WorkshopIdRegex = new(@"^\d+$", RegexOptions.Compiled);

    private static readonly string[] PreviewExtensions = { ".jpg", ".jpeg", ".png", ".bmp" };

    private readonly IVpkReader _vpkReader;
    private readonly AddonListReader _addonListReader;

    public ModScanner(IVpkReader? vpkReader = null, AddonListReader? addonListReader = null)
    {
        _vpkReader = vpkReader ?? new Vpk.ValvePakVpkReader();
        _addonListReader = addonListReader ?? new AddonListReader();
    }

    /// <summary>全量扫描：全部分组都解析。保留给测试与一次性诊断。</summary>
    public ModScanResult Scan(GameInstallation installation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var startedUtc = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        var diagnostics = new List<string>();
        var mods = new List<ModEntry>();

        if (!Directory.Exists(installation.AddonsRoot))
        {
            diagnostics.Add($"addons 目录不存在: {installation.AddonsRoot}（首次安装属正常空状态）");
            sw.Stop();
            return new ModScanResult
            {
                Mods = mods,
                Elapsed = sw.Elapsed,
                StartedUtc = startedUtc,
                Diagnostics = diagnostics,
            };
        }

        var addonList = _addonListReader.Read(installation.AddonListPath);
        diagnostics.Add(addonList.Exists
            ? $"addonlist.txt: {addonList.Entries.Count} 条, {addonList.EncodingName}, {addonList.NewlineStyle}, sha256={Trunc(addonList.Sha256)}"
            : "addonlist.txt 不存在（首次安装属正常空状态）");

        if (addonList.Problem is not null)
        {
            diagnostics.Add($"addonlist.txt 提示: {addonList.Problem}");
        }

        foreach (var group in Discover(installation, diagnostics))
        {
            cancellationToken.ThrowIfCancellationRequested();
            mods.Add(Inspect(group, installation, addonList, diagnostics, cancellationToken));
        }

        var unlisted = mods.Count(m => m.Enabled is null);
        if (unlisted > 0)
        {
            diagnostics.Add($"{unlisted} 个包未出现在 addonlist.txt 中（Enabled 记为 null）。");
        }

        sw.Stop();
        return new ModScanResult
        {
            Mods = mods,
            Elapsed = sw.Elapsed,
            StartedUtc = startedUtc,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// 只做枚举与拆卷分组，不读任何 VPK。增量索引靠它拿到「磁盘上现在有什么」。
    /// </summary>
    public IReadOnlyList<ModGroup> Discover(GameInstallation installation, List<string>? diagnostics = null) =>
        DiscoverDetailed(installation, diagnostics).Groups;

    /// <summary>
    /// 与 <see cref="Discover"/> 相同，但显式报告每个来源目录是否完整枚举成功。
    /// </summary>
    public ModDiscoveryResult DiscoverDetailed(GameInstallation installation, List<string>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var groups = new List<ModGroup>();
        var localRootExists = Directory.Exists(installation.AddonsRoot);
        var workshopRootExists = Directory.Exists(installation.WorkshopAddonsRoot);
        var localOk = false;
        var workshopOk = false;

        if (!localRootExists)
        {
            diagnostics?.Add($"addons 目录不存在: {installation.AddonsRoot}（首次安装属正常空状态）");
        }
        else
        {
            var localFiles = SafeEnumerateVpk(installation.AddonsRoot, diagnostics, out localOk);
            groups.AddRange(GroupFiles(localFiles, ModSource.Local, installation));
        }

        if (!workshopRootExists)
        {
            diagnostics?.Add($"工坊目录不存在: {installation.WorkshopAddonsRoot}");
        }
        else
        {
            var workshopFiles = SafeEnumerateVpk(installation.WorkshopAddonsRoot, diagnostics, out workshopOk);
            groups.AddRange(GroupFiles(workshopFiles, ModSource.Workshop, installation));
        }

        return new ModDiscoveryResult
        {
            Groups = groups,
            LocalRootExists = localRootExists,
            LocalEnumerationComplete = localOk,
            WorkshopRootExists = workshopRootExists,
            WorkshopEnumerationComplete = workshopOk,
        };
    }

    /// <summary>解析单个分组（读 VPK 目录、取 addoninfo、挂接 addonlist 状态）。</summary>
    public ModEntry Inspect(
        ModGroup group,
        GameInstallation installation,
        AddonListDocument addonList,
        List<string>? diagnostics = null) =>
        Inspect(group, installation, addonList, diagnostics, CancellationToken.None);

    /// <summary>支持取消令牌的单分组解析重载。</summary>
    public ModEntry Inspect(
        ModGroup group,
        GameInstallation installation,
        AddonListDocument addonList,
        List<string>? diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addonList);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        var members = new List<ModMember>();
        ModPackageShape shape;
        FileInfo primary;
        string? problem = null;

        if (group.SingleFile is not null)
        {
            shape = ModPackageShape.SingleFile;
            primary = group.SingleFile;
            members.Add(ToMember(primary, installation.AddonsRoot, "vpk"));
        }
        else if (group.IndexFile is not null)
        {
            shape = ModPackageShape.SplitVolume;
            primary = group.IndexFile;
            members.Add(ToMember(primary, installation.AddonsRoot, "dir"));
            foreach (var (seq, file) in group.Volumes)
            {
                members.Add(ToMember(file, installation.AddonsRoot, $"volume-{seq:D3}"));
            }
        }
        else
        {
            shape = ModPackageShape.SplitVolume;
            primary = group.Volumes[0].File;
            problem = $"缺少 {group.BaseName}_dir.vpk 索引文件，包不可加载。";
            foreach (var (seq, file) in group.Volumes)
            {
                members.Add(ToMember(file, installation.AddonsRoot, $"volume-{seq:D3}"));
            }

            diagnostics?.Add($"{group.Key}: {problem}");
        }

        var listed = addonList.Find(group.RelativeKey);

        VpkSummary? vpkSummary = null;
        if (problem is null)
        {
            try
            {
                vpkSummary = _vpkReader.Read(primary.FullName, cancellationToken);
                if (!vpkSummary.Succeeded)
                {
                    var sniff = Vpk.ArchiveHeaderSniffer.Sniff(primary.FullName, vpkSummary.Error);
                    problem = sniff.ProblemText;
                    diagnostics?.Add($"{primary.Name}: {problem}");
                }
                else
                {
                    // 目录文件本身可能完好，但它引用的正文分卷缺失时游戏会缺模型/贴图甚至报错。
                    // ValvePak 只读目录时不会替我们验证分卷，必须在扫描阶段把它标成坏包。
                    var presentVolumes = group.Volumes.Select(v => v.Seq).ToHashSet();
                    var missingVolumes = vpkSummary.ReferencedArchiveIndices
                        .Where(seq => !presentVolumes.Contains(seq))
                        .ToList();
                    if (missingVolumes.Count > 0)
                    {
                        var stem = group.IndexFile is not null
                            ? group.BaseName
                            : Path.GetFileNameWithoutExtension(group.Primary.Name);
                        var names = string.Join("、", missingVolumes.Select(seq => $"{stem}_{seq:D3}.vpk"));
                        problem = $"缺少分卷文件：{names}（目录仍引用这些分卷，包无法完整加载）。";
                        diagnostics?.Add($"{primary.Name}: {problem}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                problem = $"VPK 读取异常: {ex.GetType().Name}: {ex.Message}";
                diagnostics?.Add($"{primary.Name}: {problem}");
            }
        }

        // R-02：本地化免热加载硬链接代理 _lm_<id>.vpk 仍保留独立 StableKey（防与 workshop:<id> 键冲突），
        // 但显式挂载其原工坊 WorkshopId，以便显示真实工坊标题/封面并与方案、分享保持身份一致。
        var workshopId = ResolveWorkshopId(group.Source, group.BaseName, primary)
            ?? Optimization.LocalStagingService.TryExtractWorkshopId(primary.Name);

        var displayName = vpkSummary?.AddonTitle ?? Path.GetFileNameWithoutExtension(primary.Name);

        return new ModEntry
        {
            StableKey = group.Key,
            Source = group.Source,
            WorkshopId = workshopId,
            DisplayName = displayName,
            AddonListKey = listed?.Key ?? group.RelativeKey.Replace('/', '\\'),
            Shape = shape,
            Members = members,
            Enabled = listed?.Enabled,
            EnabledEvidence = listed is null ? null : "addonlist.txt",
            Vpk = vpkSummary,
            PreviewImagePath = FindPreview(primary),
            Problem = problem,
        };
    }

    private static IEnumerable<ModGroup> GroupFiles(
        IReadOnlyList<FileInfo> files,
        ModSource source,
        GameInstallation installation)
    {
        var groups = new Dictionary<string, VpkGroupBuilder>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            var nameNoExt = Path.GetFileNameWithoutExtension(file.Name);

            var dirMatch = DirRegex.Match(nameNoExt);
            if (dirMatch.Success)
            {
                var group = groups.GetOrAdd(dirMatch.Groups["base"].Value);
                group.IndexFile = file;
                continue;
            }

            var volMatch = VolumeRegex.Match(nameNoExt);
            if (volMatch.Success)
            {
                var group = groups.GetOrAdd(volMatch.Groups["base"].Value);
                group.Volumes.Add((int.Parse(volMatch.Groups["seq"].Value, System.Globalization.CultureInfo.InvariantCulture), file));
                continue;
            }

            groups[file.Name] = new VpkGroupBuilder { SingleFile = file };
        }

        foreach (var (baseName, builder) in groups)
        {
            builder.Volumes.Sort((a, b) => a.Seq.CompareTo(b.Seq));

            // 命名只是候选：名为 xxx_001.vpk / xxx_002.vpk 的独立 VPK（各自带完整 VPK 魔数且无 _dir.vpk）
            // 是合法的独立单卷包，不能误合并成「缺少 _dir.vpk」的损坏分卷。
            if (builder.IndexFile is null
                && builder.SingleFile is null
                && builder.Volumes.Count > 1
                && builder.Volumes.All(v => HasVpkMagic(v.File)))
            {
                foreach (var (_, volFile) in builder.Volumes)
                {
                    var volRelKey = Path.GetRelativePath(installation.AddonsRoot, volFile.FullName).Replace('\\', '/');
                    var volBase = Path.GetFileNameWithoutExtension(volFile.Name);
                    yield return new ModGroup
                    {
                        Key = ResolveWorkshopId(source, volBase, volFile) is { } volWid
                            ? $"workshop:{volWid}"
                            : $"local:{StableHash(volRelKey)}",
                        BaseName = volBase,
                        Source = source,
                        RelativeKey = volRelKey,
                        IndexFile = null,
                        SingleFile = volFile,
                        Volumes = Array.Empty<(int, FileInfo)>(),
                    };
                }

                continue;
            }

            var singleFile = builder.SingleFile;
            IReadOnlyList<(int Seq, FileInfo File)> volumes = builder.Volumes;
            if (builder.IndexFile is null
                && singleFile is null
                && builder.Volumes.Count == 1
                && HasVpkMagic(builder.Volumes[0].File))
            {
                singleFile = builder.Volumes[0].File;
                volumes = Array.Empty<(int, FileInfo)>();
            }

            var primary = builder.IndexFile ?? singleFile ?? volumes[0].File;
            var relativeKey = Path.GetRelativePath(installation.AddonsRoot, primary.FullName).Replace('\\', '/');

            yield return new ModGroup
            {
                Key = ResolveWorkshopId(source, baseName, primary) is { } workshopId
                    ? $"workshop:{workshopId}"
                    : $"local:{StableHash(relativeKey)}",
                BaseName = baseName,
                Source = source,
                RelativeKey = relativeKey,
                IndexFile = builder.IndexFile,
                SingleFile = singleFile,
                Volumes = volumes,
            };
        }
    }

    public static string? ResolveWorkshopId(ModGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return ResolveWorkshopId(group.Source, group.BaseName, group.Primary);
    }

    private static string? ResolveWorkshopId(ModSource source, string baseName, FileInfo primary)
    {
        if (source != ModSource.Workshop)
        {
            return null;
        }

        // 拆卷时目录文件是 <id>_dir.vpk，分卷基名才是纯数字 ID；单文件时基名带扩展名，退回主文件名。
        if (WorkshopIdRegex.IsMatch(baseName))
        {
            return baseName;
        }

        var name = Path.GetFileNameWithoutExtension(primary.Name);
        return WorkshopIdRegex.IsMatch(name) ? name : null;
    }

    private static bool HasVpkMagic(FileInfo file)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            using var stream = file.OpenRead();
            return stream.Read(header) == 4
                   && header[0] == 0x34 && header[1] == 0x12 && header[2] == 0xAA && header[3] == 0x55;
        }
        catch
        {
            return false;
        }
    }

    private static ModMember ToMember(FileInfo file, string addonsRoot, string role)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(addonsRoot, file.FullName);
        }
        catch
        {
            relative = file.Name;
        }

        return new ModMember
        {
            AbsolutePath = file.FullName,
            RelativeName = relative,
            Role = role,
            Bytes = file.Length,
            LastWriteUtc = file.LastWriteTimeUtc,
        };
    }

    private static string? FindPreview(FileInfo vpkFile)
    {
        foreach (var ext in PreviewExtensions)
        {
            var candidate = Path.ChangeExtension(vpkFile.FullName, ext);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<FileInfo> SafeEnumerateVpk(
        string directory,
        List<string>? diagnostics,
        out bool enumerationSucceeded)
    {
        try
        {
            var options = new EnumerationOptions
            {
                // 拒绝访问时走异常分支，避免把读取不完整的来源误报为空。
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*.vpk", options)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            enumerationSucceeded = true;
            return files;
        }
        catch (Exception ex)
        {
            diagnostics?.Add($"枚举失败 ({directory}): {ex.GetType().Name}: {ex.Message}");
            enumerationSucceeded = false;
            return Array.Empty<FileInfo>();
        }
    }

    private static string StableHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input.ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static string Trunc(string value) => value.Length <= 12 ? value : value[..12];

    private sealed class VpkGroupBuilder
    {
        public FileInfo? IndexFile { get; set; }

        public FileInfo? SingleFile { get; init; }

        public List<(int Seq, FileInfo File)> Volumes { get; } = new();
    }
}

internal static class DictionaryExtensions
{
    public static TValue GetOrAdd<TKey, TValue>(this Dictionary<TKey, TValue> dict, TKey key)
        where TKey : notnull
        where TValue : new()
    {
        if (!dict.TryGetValue(key, out var value))
        {
            value = new TValue();
            dict[key] = value;
        }

        return value;
    }
}
