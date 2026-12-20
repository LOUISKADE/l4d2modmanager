namespace L4D2Mods.Core.Mods;

/// <summary>MOD 的来源。本地手装与工坊条目即使内容相同也保留各自所有权，只在展示层关联。</summary>
public enum ModSource
{
    Unknown = 0,
    Local = 1,
    Workshop = 2,
}

/// <summary>
/// 物理包形态。地图作者的 Part 1/2/3 是多个逻辑条目，
/// 而 VPK 物理拆卷（<c>_dir.vpk</c> + <c>_000.vpk</c>…）是同一逻辑条目的多个成员，二者不可混同。
/// </summary>
public enum ModPackageShape
{
    Unknown = 0,
    /// <summary>单个 .vpk 文件。</summary>
    SingleFile = 1,
    /// <summary><c>xxx_dir.vpk</c> 加其配套 <c>xxx_000.vpk</c> 分卷。</summary>
    SplitVolume = 2,
    /// <summary>普通战役的多件分卷（多个独立 VPK）。</summary>
    CampaignParts = 3,
}

/// <summary>一个 MOD 的一个物理成员文件。</summary>
public sealed record ModMember
{
    public required string AbsolutePath { get; init; }

    /// <summary>相对所属根目录的文件名，用于展示与导出。</summary>
    public required string RelativeName { get; init; }

    /// <summary>VPK 内的角色：dir / 分卷序号 / 单文件。</summary>
    public required string Role { get; init; }

    public long Bytes { get; init; }

    public DateTimeOffset LastWriteUtc { get; init; }
}

/// <summary>读取 VPK 目录得到的统计与元数据。读取失败只影响自身条目。</summary>
public sealed record VpkSummary
{
    public int EntryCount { get; init; }

    /// <summary>
    /// 目录摘要：对「路径 + CRC32 + 长度」排序后再 SHA-256。
    /// 只读 VPK 目录，不读正文。它能发现条目增减与声明 CRC 变化，
    /// 但**不能**发现「正文被改且 CRC 字段未同步更新」的篡改 —— 那需要重算正文。
    /// </summary>
    public string? DirectoryDigest { get; init; }

    /// <summary>包内 <c>addoninfo.txt</c> 的原始文本（若存在）。</summary>
    public string? AddonInfoRaw { get; init; }

    /// <summary>解析出的展示名，缺失时为 null，由上层按本地名兜底。</summary>
    public string? AddonTitle { get; init; }

    /// <summary>是否包含 <c>missions/</c> 下的条目（战役地图线索，不作为作用范围证明）。</summary>
    public bool HasMissions { get; init; }

    /// <summary>目录项的资源类别计数，例如 materials / models / scripts。</summary>
    public IReadOnlyDictionary<string, int> TopLevelCounts { get; init; } = new Dictionary<string, int>();

    /// <summary>读取失败原因。成功时为 null。</summary>
    public string? Error { get; init; }

    /// <summary>
    /// 目录里被引用、且确实存放在外部分卷（<c>_000.vpk</c> 等）中的归档序号。
    /// 内嵌在目录文件里的条目（ArchiveIndex = 0x7FFF）不计入。用于发现「目录还在、正文分卷却缺了」的坏包。
    /// </summary>
    public IReadOnlyList<int> ReferencedArchiveIndices { get; init; } = Array.Empty<int>();

    public bool Succeeded => Error is null;
}

/// <summary>一个逻辑 MOD（F02 产物）。</summary>
public sealed class ModEntry
{
    /// <summary>稳定键：工坊为 <c>workshop:&lt;id&gt;</c>，本地为 <c>local:&lt;name-hash&gt;</c>。</summary>
    public required string StableKey { get; init; }

    public required ModSource Source { get; init; }

    /// <summary>工坊 ID 字符串（十进制）。本地包为 null。</summary>
    public string? WorkshopId { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>addonlist.txt 里游戏实际使用的键，例如 <c>workshop\123.vpk</c>。</summary>
    public string? AddonListKey { get; init; }

    public required ModPackageShape Shape { get; init; }

    public required IReadOnlyList<ModMember> Members { get; init; }

    /// <summary>addonlist.txt 中的启停值；未出现在配置里为 null。</summary>
    public bool? Enabled { get; init; }

    /// <summary>启停状态的证据来源，例如 <c>addonlist.txt</c>。</summary>
    public string? EnabledEvidence { get; init; }

    public VpkSummary? Vpk { get; init; }

    /// <summary>同名 .jpg/.png 预览图路径。</summary>
    public string? PreviewImagePath { get; init; }

    /// <summary>损坏或读取失败的原因。仅影响本条。</summary>
    public string? Problem { get; init; }

    public long TotalBytes => Members.Sum(m => m.Bytes);

    public override string ToString() =>
        $"{DisplayName} [{Source}/{Shape}] {Members.Count} member(s) {(Enabled is true ? "on" : Enabled is false ? "off" : "unlisted")}";
}

/// <summary>一次扫描的完整结果。</summary>
public sealed record ModScanResult
{
    public required IReadOnlyList<ModEntry> Mods { get; init; }

    /// <summary>读取失败但被记录的包。</summary>
    public int FailedCount => Mods.Count(m => m.Problem is not null);

    public required TimeSpan Elapsed { get; init; }

    public required DateTimeOffset StartedUtc { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();

    public int WorkshopCount => Mods.Count(m => m.Source == ModSource.Workshop);

    public int LocalCount => Mods.Count(m => m.Source == ModSource.Local);

    public int EnabledCount => Mods.Count(m => m.Enabled == true);
}
