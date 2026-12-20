using L4D2Mods.Core.Mods;

namespace L4D2Mods.Core.Vpk;

/// <summary>
/// VPK 读取边界接口。Core 不引用 ValvePak，实现放在 Infrastructure，
/// 测试可喂内存样本。
/// </summary>
public interface IVpkReader
{
    /// <summary>
    /// 读取一个 VPK 的目录索引并汇总信息。物理拆卷时传入 <c>_dir.vpk</c>。
    /// 不得因单包损坏抛出：错误写进 <see cref="VpkSummary.Error"/>。
    /// </summary>
    VpkSummary Read(string vpkPath, CancellationToken cancellationToken = default);

    /// <summary>枚举包内全部条目路径。用于冲突索引，调用方可分页/取消。</summary>
    IReadOnlyList<string> ListEntries(string vpkPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// 枚举包内全部条目及目录里记录的 CRC32 与长度。
    /// 冲突分析靠它判断「同路径是否同内容」——只读目录，不读正文。
    /// </summary>
    IReadOnlyList<VpkEntryRef> ListEntryDetails(string vpkPath, CancellationToken cancellationToken = default);
}

/// <summary>VPK 里的一个条目引用（只有目录信息，不含正文）。</summary>
public sealed record VpkEntryRef
{
    /// <summary>包内路径，统一用 <c>/</c> 分隔。</summary>
    public required string Path { get; init; }

    public uint Crc32 { get; init; }

    public uint Length { get; init; }

    /// <summary>
    /// Preload/SmallData 字节的 SHA-256（无 preload 时为 null）。ValvePak 的 CRC 在仅 preload 的条目上
    /// 可能为 0，且 Length 不含 preload，单看 CRC+Length 会把内容不同的 preload 误判成同内容。
    /// </summary>
    public string? PreloadHash { get; init; }
}

/// <summary>
/// 单次打开 VPK 目录解析得到的完整快照（同时包含摘要与条目详情，避免同一轮扫描重复打开 VPK）。
/// </summary>
public sealed record VpkDirectorySnapshot
{
    public required VpkSummary Summary { get; init; }

    public required IReadOnlyList<VpkEntryRef> Entries { get; init; }

    /// <summary>读取前后主文件的大小或修改时间发生变化时为 true；调用方不得将该瞬态结果写入缓存。</summary>
    public bool FileChangedDuringRead { get; init; }
}

/// <summary>支持单次目录遍历同时产出摘要与条目详情的扩展接口。</summary>
public interface IVpkSnapshotReader : IVpkReader
{
    VpkDirectorySnapshot ReadWithEntries(string vpkPath, CancellationToken cancellationToken = default);
}
