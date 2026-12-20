using L4D2Mods.Core.Mods;

namespace L4D2Mods.Core.Indexing;

/// <summary>索引里的一条物理成员（派生数据，可随时重建）。</summary>
public sealed record CachedMember
{
    public required string RelativeName { get; init; }
    public required string Role { get; init; }
    public long Bytes { get; init; }
    public DateTimeOffset LastWriteUtc { get; init; }
}

/// <summary>
/// 索引里的一条逻辑 MOD。它由磁盘实测派生，可重建；
/// 用户方案、标签等真正的用户数据不放在这里。
/// </summary>
public sealed record CachedMod
{
    public required string StableKey { get; init; }

    public required ModSource Source { get; init; }

    public string? WorkshopId { get; init; }

    public required string DisplayName { get; init; }

    public string? AddonListKey { get; init; }

    public required ModPackageShape Shape { get; init; }

    public bool? Enabled { get; init; }

    public string? PreviewPath { get; init; }

    public string? Problem { get; init; }

    public int EntryCount { get; init; }

    public bool HasMissions { get; init; }

    public long TotalBytes { get; init; }

    public string? PrimaryPath { get; init; }

    /// <summary>索引时使用的「文件名 + 大小 + 修改时间」指纹，用于增量判定。</summary>
    public required string StatFingerprint { get; init; }

    /// <summary>VPK 目录摘要（路径+CRC32+长度）。只读目录，不读正文。</summary>
    public string? DirectoryDigest { get; init; }

    /// <summary>写入代数。用于防止迟到的旧结果覆盖新结果。</summary>
    public long Epoch { get; init; }

    public DateTimeOffset IndexedUtc { get; init; }

    public IReadOnlyList<CachedMember> Members { get; init; } = Array.Empty<CachedMember>();

    public bool IsBroken => Problem is not null;
}

/// <summary>一次增量索引的统计。口径必须分开，不能把「尝试解析」当成「解析成功」。</summary>
public sealed record IncrementalScanResult
{
    /// <summary>本次尝试解析的包数（元数据变化或新增）。</summary>
    public int Inspected { get; init; }

    /// <summary>其中解析成功、VPK 可读的数量。</summary>
    public int ParseSucceeded { get; init; }

    /// <summary>其中解析失败（坏包、缺索引）的数量。</summary>
    public int ParseFailed { get; init; }

    /// <summary>元数据未变、直接复用库中结果的数量。</summary>
    public int Reused { get; init; }

    /// <summary>做了目录复核（读 VPK 目录并比摘要）的数量。</summary>
    public int DigestVerified { get; init; }

    /// <summary>
    /// 库中原本没有目录摘要、本次建立了基线的数量。
    /// 这**不是**「发现不一致」—— 旧库升级后第一次复核必然落到这里。
    /// </summary>
    public int DigestBaselineEstablished { get; init; }

    /// <summary>库中已有摘要且与实测不一致、因而被重新解析的数量。</summary>
    public int DigestMismatched { get; init; }

    public int Added { get; init; }

    public int Updated { get; init; }

    public int Removed { get; init; }

    /// <summary>因 epoch 较旧而被拒绝写入的数量（防迟到旧结果覆盖新结果）。</summary>
    public int RejectedStaleWrites { get; init; }

    public required TimeSpan Elapsed { get; init; }

    public required DateTimeOffset IndexedUtc { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();

    public int Total => Added + Updated + Reused;
}

/// <summary>库里现有内容的概览，供首屏使用（不依赖全量解析）。</summary>
public sealed record IndexSummary
{
    public int Total { get; init; }
    public int Workshop { get; init; }
    public int Local { get; init; }
    public int Enabled { get; init; }
    public int Unlisted { get; init; }
    public int Broken { get; init; }
    public long TotalBytes { get; init; }
    public DateTimeOffset? LastIndexedUtc { get; init; }
}
