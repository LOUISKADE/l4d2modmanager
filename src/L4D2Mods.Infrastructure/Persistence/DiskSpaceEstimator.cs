namespace L4D2Mods.Infrastructure.Persistence;

/// <summary>磁盘空间需求类别（区分目标卷、暂存卷与备份卷）。</summary>
public enum DiskSpaceRole
{
    Target = 0,
    Staging = 1,
    Backup = 2,
}

/// <summary>单条磁盘写入空间需求。</summary>
public sealed record DiskSpaceDemand
{
    public required string Path { get; init; }
    public required DiskSpaceRole Role { get; init; }
    public required long Bytes { get; init; }
    public string? Label { get; init; }
}

/// <summary>单卷可用空间查询结果。</summary>
public sealed record DiskSpaceQueryResult
{
    public required bool Available { get; init; }
    public required string VolumeRoot { get; init; }
    public long AvailableFreeBytes { get; init; }
    public string? Error { get; init; }
}

/// <summary>磁盘可用空间探测抽象（默认使用 <see cref="DriveInfoDiskSpaceProbe"/>，测试可注入替身覆盖单卷/多卷/空间不足场景）。</summary>
public interface IDiskSpaceProbe
{
    DiskSpaceQueryResult QueryAvailableSpace(string path);
}

public sealed class DriveInfoDiskSpaceProbe : IDiskSpaceProbe
{
    public static DriveInfoDiskSpaceProbe Instance { get; } = new();

    public DiskSpaceQueryResult QueryAvailableSpace(string path)
    {
        var volumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path);
        if (string.IsNullOrWhiteSpace(volumeRoot))
        {
            return new DiskSpaceQueryResult
            {
                Available = false,
                VolumeRoot = "(unknown)",
                Error = "无法解析目标路径所在卷根。",
            };
        }

        try
        {
            // DriveInfo 仅支持本地盘符根（如 C:\）；UNC 路径优雅降级为不可查询，不抛未处理异常。
            if (volumeRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return new DiskSpaceQueryResult
                {
                    Available = false,
                    VolumeRoot = volumeRoot,
                    Error = "网络路径（UNC）不支持 DriveInfo 精确剩余空间探测，已跳过硬拦截。",
                };
            }

            var drive = new DriveInfo(volumeRoot);
            if (!drive.IsReady)
            {
                return new DiskSpaceQueryResult
                {
                    Available = false,
                    VolumeRoot = volumeRoot,
                    Error = $"卷 {volumeRoot} 当前未就绪。",
                };
            }

            return new DiskSpaceQueryResult
            {
                Available = true,
                VolumeRoot = volumeRoot,
                AvailableFreeBytes = drive.AvailableFreeSpace,
            };
        }
        catch (Exception ex)
        {
            return new DiskSpaceQueryResult
            {
                Available = false,
                VolumeRoot = volumeRoot,
                Error = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }
}

/// <summary>单个磁盘卷的空间估算与核验结果。</summary>
public sealed record VolumeSpaceCheck
{
    public required string VolumeRoot { get; init; }
    public long TargetBytes { get; init; }
    public long StagingBytes { get; init; }
    public long BackupBytes { get; init; }
    public long RequiredDataBytes => DiskSpaceEstimator.SaturatingAdd(
        DiskSpaceEstimator.SaturatingAdd(TargetBytes, StagingBytes),
        BackupBytes);
    public long SafetyMarginBytes { get; init; }
    public long TotalRequiredBytes => DiskSpaceEstimator.SaturatingAdd(RequiredDataBytes, SafetyMarginBytes);
    public required bool SpaceQueried { get; init; }
    public long? AvailableFreeBytes { get; init; }
    public required bool HasSufficientSpace { get; init; }
    public long DeficitBytes => SpaceQueried && AvailableFreeBytes.HasValue && TotalRequiredBytes > AvailableFreeBytes.Value
        ? TotalRequiredBytes - AvailableFreeBytes.Value
        : 0;
    public string? DiagnosticNote { get; init; }
}

/// <summary>跨卷磁盘空间估算总览（同卷累加，跨卷独立核验）。</summary>
public sealed record DiskSpaceEstimate
{
    public required bool HasSufficientSpace { get; init; }
    public required IReadOnlyList<VolumeSpaceCheck> Volumes { get; init; }
    public long TotalTargetBytes { get; init; }
    public long TotalStagingBytes { get; init; }
    public long TotalBackupBytes { get; init; }
    public long TotalSafetyMarginBytes { get; init; }
    public long TotalRequiredBytes { get; init; }
    public required string Summary { get; init; }
    public string? InsufficientSpaceMessage { get; init; }
}

/// <summary>
/// 多卷磁盘空间估算器（Batch D1）：
/// 按规范化卷根聚合目标卷（Target）、暂存卷（Staging）与备份/日志卷（Backup）空间需求，
/// 同卷严格累加，跨卷独立校验，每卷附可配置安全余量（默认 16 MiB）。
/// </summary>
public sealed class DiskSpaceEstimator
{
    /// <summary>默认每卷安全余量（16 MiB），吸收文件系统簇对齐、日志与元数据开销。</summary>
    public const long DefaultSafetyMarginBytes = 16L * 1024 * 1024;

    private readonly IDiskSpaceProbe _probe;
    private readonly long _safetyMarginBytes;

    public DiskSpaceEstimator(IDiskSpaceProbe? probe = null, long safetyMarginBytes = DefaultSafetyMarginBytes)
    {
        _probe = probe ?? DriveInfoDiskSpaceProbe.Instance;
        _safetyMarginBytes = Math.Max(0, safetyMarginBytes);
    }

    public DiskSpaceEstimate Evaluate(IEnumerable<DiskSpaceDemand> demands)
    {
        ArgumentNullException.ThrowIfNull(demands);

        var buckets = new Dictionary<string, VolumeAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var demand in demands)
        {
            if (demand is null || demand.Bytes <= 0 || string.IsNullOrWhiteSpace(demand.Path))
            {
                continue;
            }

            var root = GetCanonicalVolumeRoot(demand.Path);
            if (!buckets.TryGetValue(root, out var acc))
            {
                acc = new VolumeAccumulator(root, demand.Path);
                buckets[root] = acc;
            }

            switch (demand.Role)
            {
                case DiskSpaceRole.Target:
                    acc.TargetBytes = SaturatingAdd(acc.TargetBytes, demand.Bytes);
                    break;
                case DiskSpaceRole.Staging:
                    acc.StagingBytes = SaturatingAdd(acc.StagingBytes, demand.Bytes);
                    break;
                case DiskSpaceRole.Backup:
                    acc.BackupBytes = SaturatingAdd(acc.BackupBytes, demand.Bytes);
                    break;
            }
        }

        if (buckets.Count == 0)
        {
            return new DiskSpaceEstimate
            {
                HasSufficientSpace = true,
                Volumes = Array.Empty<VolumeSpaceCheck>(),
                Summary = "本次操作无需额外写入空间。",
            };
        }

        var checks = new List<VolumeSpaceCheck>(buckets.Count);
        foreach (var acc in buckets.Values.OrderBy(v => v.VolumeRoot, StringComparer.OrdinalIgnoreCase))
        {
            var query = _probe.QueryAvailableSpace(acc.RepresentativePath);
            var volumeRoot = string.IsNullOrWhiteSpace(query.VolumeRoot) ? acc.VolumeRoot : query.VolumeRoot;
            var dataBytes = SaturatingAdd(SaturatingAdd(acc.TargetBytes, acc.StagingBytes), acc.BackupBytes);
            var requiredTotal = SaturatingAdd(dataBytes, _safetyMarginBytes);
            var sufficient = !query.Available || query.AvailableFreeBytes >= requiredTotal;

            checks.Add(new VolumeSpaceCheck
            {
                VolumeRoot = volumeRoot,
                TargetBytes = acc.TargetBytes,
                StagingBytes = acc.StagingBytes,
                BackupBytes = acc.BackupBytes,
                SafetyMarginBytes = _safetyMarginBytes,
                SpaceQueried = query.Available,
                AvailableFreeBytes = query.Available ? query.AvailableFreeBytes : null,
                HasSufficientSpace = sufficient,
                DiagnosticNote = query.Error,
            });
        }

        var totalTarget = checks.Aggregate(0L, (sum, v) => SaturatingAdd(sum, v.TargetBytes));
        var totalStaging = checks.Aggregate(0L, (sum, v) => SaturatingAdd(sum, v.StagingBytes));
        var totalBackup = checks.Aggregate(0L, (sum, v) => SaturatingAdd(sum, v.BackupBytes));
        var totalMargin = checks.Aggregate(0L, (sum, v) => SaturatingAdd(sum, v.SafetyMarginBytes));
        var totalRequired = checks.Aggregate(0L, (sum, v) => SaturatingAdd(sum, v.TotalRequiredBytes));
        var allSufficient = checks.All(v => v.HasSufficientSpace);

        var summaryParts = checks.Select(FormatVolumeSummary).ToList();
        var summary = $"空间估算：{string.Join("；", summaryParts)}";

        string? insufficientMsg = null;
        if (!allSufficient)
        {
            var failedParts = checks
                .Where(v => !v.HasSufficientSpace)
                .Select(v =>
                    $"卷 {v.VolumeRoot} 空间不足（需 {FormatBytes(v.TotalRequiredBytes)} = 目标 {FormatBytes(v.TargetBytes)} + 暂存 {FormatBytes(v.StagingBytes)} + 备份 {FormatBytes(v.BackupBytes)} + 余量 {FormatBytes(v.SafetyMarginBytes)}，当前可用 {FormatBytes(v.AvailableFreeBytes ?? 0)}，仍缺 {FormatBytes(v.DeficitBytes)}）")
                .ToList();
            insufficientMsg = $"磁盘空间不足，已中止操作（未写入任何文件）：{string.Join("；", failedParts)}。";
        }

        return new DiskSpaceEstimate
        {
            HasSufficientSpace = allSufficient,
            Volumes = checks,
            TotalTargetBytes = totalTarget,
            TotalStagingBytes = totalStaging,
            TotalBackupBytes = totalBackup,
            TotalSafetyMarginBytes = totalMargin,
            TotalRequiredBytes = totalRequired,
            Summary = summary,
            InsufficientSpaceMessage = insufficientMsg,
        };
    }

    public static string GetCanonicalVolumeRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
            {
                return "(unknown)";
            }

            if (root.Length >= 2 && root[1] == ':')
            {
                return char.ToUpperInvariant(root[0]) + ":\\";
            }

            return root.TrimEnd('\\') + "\\";
        }
        catch
        {
            return "(unknown)";
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / 1024.0 / 1024.0:F1} MB";
        }

        if (bytes >= 1024L)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        return $"{bytes} B";
    }

    internal static long SaturatingAdd(long a, long b)
    {
        if (a <= 0) return Math.Max(0, b);
        if (b <= 0) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    private static string FormatVolumeSummary(VolumeSpaceCheck v)
    {
        var avail = v.SpaceQueried && v.AvailableFreeBytes.HasValue
            ? $"可用 {FormatBytes(v.AvailableFreeBytes.Value)}"
            : "可用空间未探测";
        return $"{v.VolumeRoot} 预计需 {FormatBytes(v.TotalRequiredBytes)}（目标 {FormatBytes(v.TargetBytes)} / 暂存 {FormatBytes(v.StagingBytes)} / 备份 {FormatBytes(v.BackupBytes)} / 余量 {FormatBytes(v.SafetyMarginBytes)}，{avail}）";
    }

    private sealed class VolumeAccumulator(string volumeRoot, string representativePath)
    {
        public string VolumeRoot { get; } = volumeRoot;
        public string RepresentativePath { get; } = representativePath;
        public long TargetBytes { get; set; }
        public long StagingBytes { get; set; }
        public long BackupBytes { get; set; }
    }
}
