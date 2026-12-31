using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Infrastructure.Profiles;

/// <summary>
/// 本地工作区进度快照：持久化未提交的启停修改草稿、已忽略冲突列表等，
/// 彻底防止关闭或重启应用后进度归零。
/// </summary>
public sealed record WorkspaceStateSnapshot
{
    public int SchemaVersion { get; init; } = 1;

    /// <summary>该安装工作区的单调递增版本号（每次落盘 +1，用于乐观并发冲突检测）。</summary>
    public long Revision { get; init; }

    /// <summary>草稿与忽略列表规范化内容的 SHA-256 摘要（与更新时间无关，用于捕捉外部编辑或回退）。</summary>
    public string? ContentDigest { get; init; }

    /// <summary>归属的规范化安装根目录（v2 按目录隔离写入时填充）。</summary>
    public string? InstallRoot { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>未提交的 MOD 启停草稿（StableKey -> DraftEnabled）。</summary>
    public Dictionary<string, bool> DraftOverrides { get; init; } = new(StringComparer.Ordinal);

    /// <summary>用户主动标记“忽略此冲突”的稳定键集合。</summary>
    public List<string> IgnoredConflictKeys { get; init; } = new();

    /// <summary>v3.4：用户加入白名单的非标准 VPK 工坊分发包稳定键（如 L4N 等 ZIP/7z/分卷包）。</summary>
    public List<string> WhitelistedNonVpkKeys { get; init; } = new();

    /// <summary>v3.4：用户手动标记为「同地图分 P 配套包」的稳定键组合（每条为按字典序以 + 拼接的 StableKey 集合）。</summary>
    public List<string> ManualCampaignFamilyGroups { get; init; } = new();
}

/// <summary>读取工作区时捕获的并发基线（保存时在跨进程锁内与磁盘当前态比对）。</summary>
public sealed record WorkspaceBaseline
{
    public long Revision { get; init; }

    public string ContentDigest { get; init; } = WorkspaceStateStore.EmptyContentDigest;

    public bool ExistsOnDisk { get; init; }

    /// <summary>为 true 表示本次基线源自单安装自动归属的旧版 v1 数据，落盘时执行迁移。</summary>
    public bool IsLegacyMigration { get; init; }

    /// <summary>读取时的不可变基线快照，供显式三方合并使用。</summary>
    public WorkspaceStateSnapshot? BaseSnapshot { get; init; }

    public static WorkspaceBaseline Empty => new()
    {
        Revision = 0,
        ContentDigest = WorkspaceStateStore.EmptyContentDigest,
        ExistsOnDisk = false,
        IsLegacyMigration = false,
        BaseSnapshot = new WorkspaceStateSnapshot(),
    };
}

/// <summary>按安装目录加载工作区的完整结果（只读，不产生磁盘写入）。</summary>
public sealed record WorkspaceLoadResult
{
    public required BackupLoadStatus BackupStatus { get; init; }

    public string? SourcePath { get; init; }

    public string? ErrorMessage { get; init; }

    public required string NormalizedInstallRoot { get; init; }

    /// <summary>当前安装的工作区快照；全部副本损坏时为 null。</summary>
    public WorkspaceStateSnapshot? Snapshot { get; init; }

    /// <summary>与本次加载对应的并发基线，后续保存必须原样传回。</summary>
    public required WorkspaceBaseline Baseline { get; init; }

    /// <summary>存在无法自动归属的旧版 v1 扁平数据（多安装并存时保留，供用户显式选择导入）。</summary>
    public bool HasUnassignedLegacyState { get; init; }

    /// <summary>单安装场景下本次快照自动归属自旧版 v1 数据（下次保存或显式迁移时落盘为 v2）。</summary>
    public bool IsAttributedFromLegacy { get; init; }

    /// <summary>保留的旧版 v1 扁平快照（供只读预览或用户确认导入）。</summary>
    public WorkspaceStateSnapshot? LegacySnapshot { get; init; }

    public bool IsRecovered => BackupStatus is BackupLoadStatus.RecoveredFromBak or BackupLoadStatus.RecoveredFromRollingBackup;

    public bool IsAllCorrupted => BackupStatus == BackupLoadStatus.AllCorrupted;

    public bool IsUnsupportedVersion => BackupStatus == BackupLoadStatus.UnsupportedVersion;
}

public enum WorkspaceSaveStatus
{
    Saved = 0,
    MergedAndSaved = 1,
    ConcurrencyConflict = 2,
    LockUnavailable = 3,
    CorruptedDiskBlocked = 4,
    Failed = 5,
}

public enum WorkspaceSaveMode
{
    /// <summary>严格乐观锁：磁盘版本或摘要与基线不一致时拒绝覆盖并返回磁盘最新状态。</summary>
    RejectOnConflict = 0,

    /// <summary>显式安全三方合并：对无重叠更改自动合并（区分未改/删除/显式 false/取消忽略），同键冲突仍拒绝覆盖。</summary>
    ThreeWayMerge = 1,
}

/// <summary>Both sides of an explicit legacy replacement, captured before showing the prompt.</summary>
public sealed record WorkspaceMigrationReview(
    string InstallRoot,
    long TargetRevision,
    string TargetDigest,
    long LegacyRevision,
    string LegacyDigest);

public sealed record WorkspaceSaveResult
{
    public WorkspaceMigrationReview? MigrationReview { get; init; }

    public required WorkspaceSaveStatus Status { get; init; }

    public bool Succeeded => Status is WorkspaceSaveStatus.Saved or WorkspaceSaveStatus.MergedAndSaved;

    /// <summary>保存成功时落盘的新快照（含递增后的 Revision 与新 ContentDigest）。</summary>
    public WorkspaceStateSnapshot? SavedSnapshot { get; init; }

    /// <summary>保存成功后用于下一次保存的新基线。</summary>
    public WorkspaceBaseline? NewBaseline { get; init; }

    /// <summary>发生并发冲突时，磁盘上当前的最新状态（便于保留本地草稿并提示重载）。</summary>
    public WorkspaceStateSnapshot? CurrentOnDisk { get; init; }

    /// <summary>发生并发冲突时，磁盘当前最新基线。</summary>
    public WorkspaceBaseline? CurrentOnDiskBaseline { get; init; }

    /// <summary>发生冲突的 MOD 草稿键列表。</summary>
    public IReadOnlyList<string> ConflictingDraftKeys { get; init; } = Array.Empty<string>();

    public string? ErrorMessage { get; init; }

    public string? LockOwner { get; init; }
}

/// <summary>纯三方合并结果。</summary>
public sealed record WorkspaceMergeResult
{
    public required WorkspaceStateSnapshot Merged { get; init; }

    public IReadOnlyList<string> ConflictingDraftKeys { get; init; } = Array.Empty<string>();

    public bool HasConflicts => ConflictingDraftKeys.Count > 0;
}

/// <summary>工作区持久化存储接口，便于 Desktop 协调器注入延迟/失败/冲突测试替身。</summary>
public interface IWorkspaceStateStore
{
    string FilePath { get; }

    WorkspaceLoadResult LoadForInstallation(string installRoot, bool allowAutoAttributeLegacy = false);

    WorkspaceSaveResult TrySaveForInstallation(
        string installRoot,
        WorkspaceStateSnapshot desired,
        WorkspaceBaseline expectedBaseline,
        WorkspaceSaveMode mode = WorkspaceSaveMode.RejectOnConflict,
        bool allowOverwriteCorrupted = false,
        TimeSpan? lockTimeout = null);

    WorkspaceSaveResult MigrateLegacyToInstallation(
        string installRoot,
        bool overwriteExisting = false,
        TimeSpan? lockTimeout = null,
        WorkspaceMigrationReview? confirmedReview = null);

    WorkspaceSaveResult DismissLegacyState(TimeSpan? lockTimeout = null);
}

public sealed class WorkspaceStateStore : IWorkspaceStateStore
{
    public const int CurrentSchemaVersion = 2;

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static readonly string EmptyContentDigest = ComputeContentDigest(new WorkspaceStateSnapshot());

    private readonly string _filePath;

    public WorkspaceStateStore(string? filePath = null)
    {
        _filePath = filePath ?? DefaultFilePath;
    }

    public static string DefaultFilePath => AppDataPaths.FilePath("workspace_state.json");

    public string FilePath => _filePath;

    public string LegacyPreMigrationBackupPath => _filePath + ".v1.legacy.bak";

    /// <summary>规范化安装根目录路径，与 <see cref="IndexStore.NormalizeInstallRoot"/> 保持完全一致。</summary>
    public static string NormalizeInstallRoot(string installRoot) =>
        GameInstallation.NormalizeInstallRoot(installRoot);

    /// <summary>
    /// 计算草稿与忽略列表的确定性规范化 SHA-256 摘要（长度前缀编码，防键名分隔符碰撞，忽略时间戳与集合顺序）。
    /// </summary>
    public static string ComputeContentDigest(WorkspaceStateSnapshot? snapshot)
    {
        var sb = new StringBuilder();
        sb.Append("drafts:\n");
        if (snapshot?.DraftOverrides is { Count: > 0 } drafts)
        {
            foreach (var (key, value) in drafts
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                sb.Append(key.Length).Append(':').Append(key).Append('=').Append(value ? '1' : '0').Append('\n');
            }
        }

        sb.Append("ignored:\n");
        if (snapshot?.IgnoredConflictKeys is { Count: > 0 } ignored)
        {
            foreach (var key in ignored
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal))
            {
                sb.Append(key.Length).Append(':').Append(key).Append('\n');
            }
        }

        // 仅在新增集合非空时追加分段，保证旧版空快照摘要与历史测试基线 100% 一致
        if (snapshot?.WhitelistedNonVpkKeys is { Count: > 0 } whitelisted)
        {
            sb.Append("whitelisted-non-vpk:\n");
            foreach (var key in whitelisted
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal))
            {
                sb.Append(key.Length).Append(':').Append(key).Append('\n');
            }
        }

        if (snapshot?.ManualCampaignFamilyGroups is { Count: > 0 } families)
        {
            sb.Append("campaign-families:\n");
            foreach (var key in families
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal))
            {
                sb.Append(key.Length).Append(':').Append(key).Append('\n');
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 纯函数三方合并：以 <paramref name="baseSnapshot"/> 为共同基线合并 <paramref name="localSnapshot"/> 与 <paramref name="diskSnapshot"/>。
    /// 严格区分「未改动」「删除/恢复磁盘态」「显式设为 false」「新增忽略」与「主动取消忽略」，绝不使用简单并集。
    /// 若双方对同一个 MOD 草稿做了不同修改，将其记入 <see cref="WorkspaceMergeResult.ConflictingDraftKeys"/>。
    /// </summary>
    public static WorkspaceMergeResult MergeThreeWay(
        WorkspaceStateSnapshot baseSnapshot,
        WorkspaceStateSnapshot localSnapshot,
        WorkspaceStateSnapshot diskSnapshot)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(localSnapshot);
        ArgumentNullException.ThrowIfNull(diskSnapshot);

        var baseDrafts = baseSnapshot.DraftOverrides ?? new Dictionary<string, bool>(StringComparer.Ordinal);
        var localDrafts = localSnapshot.DraftOverrides ?? new Dictionary<string, bool>(StringComparer.Ordinal);
        var diskDrafts = diskSnapshot.DraftOverrides ?? new Dictionary<string, bool>(StringComparer.Ordinal);

        var allDraftKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in baseDrafts.Keys) allDraftKeys.Add(k);
        foreach (var k in localDrafts.Keys) allDraftKeys.Add(k);
        foreach (var k in diskDrafts.Keys) allDraftKeys.Add(k);

        var mergedDrafts = new Dictionary<string, bool>(StringComparer.Ordinal);
        var conflicts = new List<string>();

        foreach (var key in allDraftKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var inBase = baseDrafts.TryGetValue(key, out var baseVal);
            var inLocal = localDrafts.TryGetValue(key, out var localVal);
            var inDisk = diskDrafts.TryGetValue(key, out var diskVal);

            var localChanged = inBase != inLocal || (inBase && baseVal != localVal);
            var diskChanged = inBase != inDisk || (inBase && baseVal != diskVal);

            if (!localChanged && !diskChanged)
            {
                if (inBase) mergedDrafts[key] = baseVal;
            }
            else if (localChanged && !diskChanged)
            {
                if (inLocal) mergedDrafts[key] = localVal;
            }
            else if (!localChanged && diskChanged)
            {
                if (inDisk) mergedDrafts[key] = diskVal;
            }
            else
            {
                if (inLocal == inDisk && (!inLocal || localVal == diskVal))
                {
                    if (inLocal) mergedDrafts[key] = localVal;
                }
                else
                {
                    conflicts.Add(key);
                }
            }
        }

        var mergedIgnored = MergeStringSetThreeWay(
            baseSnapshot.IgnoredConflictKeys,
            localSnapshot.IgnoredConflictKeys,
            diskSnapshot.IgnoredConflictKeys);
        var mergedWhitelisted = MergeStringSetThreeWay(
            baseSnapshot.WhitelistedNonVpkKeys,
            localSnapshot.WhitelistedNonVpkKeys,
            diskSnapshot.WhitelistedNonVpkKeys);
        var mergedFamilies = MergeStringSetThreeWay(
            baseSnapshot.ManualCampaignFamilyGroups,
            localSnapshot.ManualCampaignFamilyGroups,
            diskSnapshot.ManualCampaignFamilyGroups);

        var merged = new WorkspaceStateSnapshot
        {
            SchemaVersion = CurrentSchemaVersion,
            InstallRoot = diskSnapshot.InstallRoot ?? localSnapshot.InstallRoot,
            DraftOverrides = mergedDrafts,
            IgnoredConflictKeys = mergedIgnored,
            WhitelistedNonVpkKeys = mergedWhitelisted,
            ManualCampaignFamilyGroups = mergedFamilies,
        };
        merged = merged with { ContentDigest = ComputeContentDigest(merged) };

        return new WorkspaceMergeResult
        {
            Merged = merged,
            ConflictingDraftKeys = conflicts,
        };
    }

    private static List<string> MergeStringSetThreeWay(
        IReadOnlyList<string>? baseList,
        IReadOnlyList<string>? localList,
        IReadOnlyList<string>? diskList)
    {
        var baseSet = new HashSet<string>((baseList ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal);
        var localSet = new HashSet<string>((localList ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal);
        var diskSet = new HashSet<string>((diskList ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal);

        var all = new HashSet<string>(StringComparer.Ordinal);
        all.UnionWith(baseSet);
        all.UnionWith(localSet);
        all.UnionWith(diskSet);

        var merged = new List<string>();
        foreach (var key in all.OrderBy(k => k, StringComparer.Ordinal))
        {
            var inBase = baseSet.Contains(key);
            var inLocal = localSet.Contains(key);
            var inDisk = diskSet.Contains(key);
            var localChanged = inLocal != inBase;
            var diskChanged = inDisk != inBase;

            var keep = (!localChanged && !diskChanged)
                ? inBase
                : (localChanged && !diskChanged)
                    ? inLocal
                    : (!localChanged && diskChanged)
                        ? inDisk
                        : inLocal;

            if (keep)
            {
                merged.Add(key);
            }
        }

        return merged;
    }

    /// <summary>
    /// 按规范化安装根目录加载工作区状态（纯只读，零写入）。
    /// 自动回退主文件 → .bak → 滚动备份；若存在旧版 v1 扁平数据，仅在 <paramref name="allowAutoAttributeLegacy"/> 为 true 时自动归属，
    /// 否则在 <see cref="WorkspaceLoadResult.LegacySnapshot"/> 中完整保留供用户显式选择导入。
    /// </summary>
    public WorkspaceLoadResult LoadForInstallation(string installRoot, bool allowAutoAttributeLegacy = false)
    {
        var normalizedRoot = NormalizeInstallRoot(installRoot);
        var load = LoadDocumentWithStatus();

        if (load.IsAllCorrupted || load.Status == BackupLoadStatus.UnsupportedVersion)
        {
            return new WorkspaceLoadResult
            {
                BackupStatus = load.Status,
                SourcePath = load.SourcePath,
                ErrorMessage = load.ErrorMessage,
                NormalizedInstallRoot = normalizedRoot,
                Snapshot = null,
                Baseline = WorkspaceBaseline.Empty,
            };
        }

        if (load.Status == BackupLoadStatus.Missing || load.Value is null)
        {
            var empty = CreateEmptySnapshot(normalizedRoot);
            return new WorkspaceLoadResult
            {
                BackupStatus = BackupLoadStatus.Missing,
                NormalizedInstallRoot = normalizedRoot,
                Snapshot = empty,
                Baseline = WorkspaceBaseline.Empty,
            };
        }

        var doc = load.Value;
        var hasLegacy = IsNonEmpty(doc.LegacyUnassigned);
        var legacyClone = hasLegacy ? CloneSnapshot(doc.LegacyUnassigned!) : null;

        if (doc.Installations.TryGetValue(normalizedRoot, out var existing))
        {
            var cloned = CloneSnapshot(existing);
            return new WorkspaceLoadResult
            {
                BackupStatus = load.Status,
                SourcePath = load.SourcePath,
                NormalizedInstallRoot = normalizedRoot,
                Snapshot = cloned,
                Baseline = CreateBaselineFromDisk(cloned),
                HasUnassignedLegacyState = hasLegacy,
                IsAttributedFromLegacy = false,
                LegacySnapshot = legacyClone,
            };
        }

        if (hasLegacy && allowAutoAttributeLegacy)
        {
            var attributed = CloneSnapshot(doc.LegacyUnassigned!) with
            {
                SchemaVersion = CurrentSchemaVersion,
                InstallRoot = normalizedRoot,
                Revision = 0,
            };
            attributed = attributed with { ContentDigest = ComputeContentDigest(attributed) };

            return new WorkspaceLoadResult
            {
                BackupStatus = load.Status,
                SourcePath = load.SourcePath,
                NormalizedInstallRoot = normalizedRoot,
                Snapshot = attributed,
                Baseline = new WorkspaceBaseline
                {
                    Revision = 0,
                    ContentDigest = attributed.ContentDigest!,
                    ExistsOnDisk = true,
                    IsLegacyMigration = true,
                    BaseSnapshot = CloneSnapshot(attributed),
                },
                HasUnassignedLegacyState = false,
                IsAttributedFromLegacy = true,
                LegacySnapshot = legacyClone,
            };
        }

        var freshEmpty = CreateEmptySnapshot(normalizedRoot);
        return new WorkspaceLoadResult
        {
            BackupStatus = load.Status,
            SourcePath = load.SourcePath,
            NormalizedInstallRoot = normalizedRoot,
            Snapshot = freshEmpty,
            Baseline = WorkspaceBaseline.Empty,
            HasUnassignedLegacyState = hasLegacy,
            IsAttributedFromLegacy = false,
            LegacySnapshot = legacyClone,
        };
    }

    /// <summary>
    /// 在跨进程独占锁内校验版本与摘要基线后保存指定安装的工作区状态。
    /// 磁盘已变化时绝不静默覆盖：默认返回 <see cref="WorkspaceSaveStatus.ConcurrencyConflict"/> 并携带磁盘最新快照；
    /// 指定 <see cref="WorkspaceSaveMode.ThreeWayMerge"/> 时仅自动合并无重叠修改，同键冲突仍拒绝覆盖。
    /// </summary>
    public WorkspaceSaveResult TrySaveForInstallation(
        string installRoot,
        WorkspaceStateSnapshot desired,
        WorkspaceBaseline expectedBaseline,
        WorkspaceSaveMode mode = WorkspaceSaveMode.RejectOnConflict,
        bool allowOverwriteCorrupted = false,
        TimeSpan? lockTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(expectedBaseline);

        var normalizedRoot = NormalizeInstallRoot(installRoot);
        var normalizedDesired = NormalizeSnapshot(desired, normalizedRoot, CurrentSchemaVersion);

        using var writeLock = TryAcquireLock("workspace-save", lockTimeout ?? DefaultLockTimeout);
        if (!writeLock.IsHeld)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.LockUnavailable,
                LockOwner = writeLock.OwnerInfo,
                ErrorMessage = $"另一个进程正在写入工作区状态（{writeLock.OwnerInfo}），当前更改未落盘。",
            };
        }

        try
        {
            var load = LoadDocumentWithStatus();
            if (load.Status == BackupLoadStatus.UnsupportedVersion)
                return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.CorruptedDiskBlocked, ErrorMessage = load.ErrorMessage };

            WorkspaceDocument doc;
            var upgradingFromV1 = false;

            if (load.IsAllCorrupted)
            {
                if (!allowOverwriteCorrupted || !IsNonEmpty(normalizedDesired))
                {
                    return new WorkspaceSaveResult
                    {
                        Status = WorkspaceSaveStatus.CorruptedDiskBlocked,
                        ErrorMessage = $"磁盘工作区文件及所有备份均已损坏（{load.ErrorMessage}），已阻止覆盖以保护现场。",
                    };
                }

                PreserveCorruptedPrimaryCopyIfExists();
                doc = new WorkspaceDocument
                {
                    SchemaVersion = CurrentSchemaVersion,
                    Installations = new Dictionary<string, WorkspaceStateSnapshot>(StringComparer.Ordinal),
                };
            }
            else if (load.Status == BackupLoadStatus.Missing || load.Value is null)
            {
                doc = new WorkspaceDocument
                {
                    SchemaVersion = CurrentSchemaVersion,
                    Installations = new Dictionary<string, WorkspaceStateSnapshot>(StringComparer.Ordinal),
                };
            }
            else
            {
                doc = load.Value;
                upgradingFromV1 = doc.SchemaVersion < CurrentSchemaVersion;
            }

            var hasDiskEntry = doc.Installations.TryGetValue(normalizedRoot, out var diskEntry);
            WorkspaceStateSnapshot currentDiskSnapshot;
            WorkspaceBaseline currentDiskBaseline;
            bool baselineMatches;

            if (hasDiskEntry && diskEntry is not null)
            {
                currentDiskSnapshot = CloneSnapshot(diskEntry);
                currentDiskBaseline = CreateBaselineFromDisk(currentDiskSnapshot);
                baselineMatches = !expectedBaseline.IsLegacyMigration
                                  && expectedBaseline.ExistsOnDisk
                                  && expectedBaseline.Revision == currentDiskSnapshot.Revision
                                  && string.Equals(expectedBaseline.ContentDigest, currentDiskSnapshot.ContentDigest, StringComparison.Ordinal);
            }
            else if (expectedBaseline.IsLegacyMigration)
            {
                var legacyNow = doc.LegacyUnassigned;
                if (IsNonEmpty(legacyNow))
                {
                    var normalizedLegacy = NormalizeSnapshot(legacyNow!, normalizedRoot, CurrentSchemaVersion) with { Revision = 0 };
                    currentDiskSnapshot = normalizedLegacy;
                    currentDiskBaseline = new WorkspaceBaseline
                    {
                        Revision = 0,
                        ContentDigest = normalizedLegacy.ContentDigest!,
                        ExistsOnDisk = true,
                        IsLegacyMigration = true,
                        BaseSnapshot = CloneSnapshot(normalizedLegacy),
                    };
                    baselineMatches = string.Equals(expectedBaseline.ContentDigest, normalizedLegacy.ContentDigest, StringComparison.Ordinal);
                }
                else
                {
                    currentDiskSnapshot = CreateEmptySnapshot(normalizedRoot);
                    currentDiskBaseline = WorkspaceBaseline.Empty;
                    baselineMatches = false;
                }
            }
            else
            {
                currentDiskSnapshot = CreateEmptySnapshot(normalizedRoot);
                currentDiskBaseline = WorkspaceBaseline.Empty;
                baselineMatches = !expectedBaseline.ExistsOnDisk
                                  && expectedBaseline.Revision == 0
                                  && string.Equals(expectedBaseline.ContentDigest, EmptyContentDigest, StringComparison.Ordinal);
            }

            WorkspaceStateSnapshot toPersist;
            WorkspaceSaveStatus successStatus;

            if (baselineMatches)
            {
                var nextRevision = Math.Max(currentDiskSnapshot.Revision, expectedBaseline.Revision) + 1;
                toPersist = normalizedDesired with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    InstallRoot = normalizedRoot,
                    Revision = nextRevision,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                };
                successStatus = WorkspaceSaveStatus.Saved;
            }
            else if (mode == WorkspaceSaveMode.ThreeWayMerge && expectedBaseline.BaseSnapshot is not null)
            {
                var merge = MergeThreeWay(expectedBaseline.BaseSnapshot, normalizedDesired, currentDiskSnapshot);
                if (merge.HasConflicts)
                {
                    return new WorkspaceSaveResult
                    {
                        Status = WorkspaceSaveStatus.ConcurrencyConflict,
                        CurrentOnDisk = CloneSnapshot(currentDiskSnapshot),
                        CurrentOnDiskBaseline = currentDiskBaseline,
                        ConflictingDraftKeys = merge.ConflictingDraftKeys,
                        ErrorMessage = $"检测到其他实例修改了相同 MOD 的草稿（{merge.ConflictingDraftKeys.Count} 项冲突），已保留本地草稿未覆盖磁盘。",
                    };
                }

                var nextRevision = currentDiskSnapshot.Revision + 1;
                toPersist = merge.Merged with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    InstallRoot = normalizedRoot,
                    Revision = nextRevision,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                };
                successStatus = WorkspaceSaveStatus.MergedAndSaved;
            }
            else
            {
                var differingKeys = ComputeDifferingDraftKeys(normalizedDesired, currentDiskSnapshot);
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.ConcurrencyConflict,
                    CurrentOnDisk = CloneSnapshot(currentDiskSnapshot),
                    CurrentOnDiskBaseline = currentDiskBaseline,
                    ConflictingDraftKeys = differingKeys,
                    ErrorMessage = "检测到工作区文件已被另一个实例更新，已保留本地草稿并停止覆盖，请重新加载磁盘最新状态。",
                };
            }

            if (upgradingFromV1)
            {
                EnsureLegacyV1BackupExists(load.SourcePath!);
            }

            var updatedInstallations = new Dictionary<string, WorkspaceStateSnapshot>(doc.Installations, StringComparer.Ordinal)
            {
                [normalizedRoot] = toPersist,
            };

            var nextDoc = new WorkspaceDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Installations = updatedInstallations,
                LegacyUnassigned = expectedBaseline.IsLegacyMigration ? null : doc.LegacyUnassigned,
            };

            WriteDocumentAtomic(nextDoc);

            var savedClone = CloneSnapshot(toPersist);
            return new WorkspaceSaveResult
            {
                Status = successStatus,
                SavedSnapshot = savedClone,
                NewBaseline = CreateBaselineFromDisk(savedClone),
            };
        }
        catch (Exception ex)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    /// <summary>
    /// 显式将旧版 v1 全局工作区数据迁移/导入到指定安装目录（写前保留 <c>.v1.legacy.bak</c> 永久备份及常规滚动备份）。
    /// 非空目标必须传回用户确认过的迁移版本，在写锁内核验来源与目标后才可覆盖。
    /// </summary>
    public WorkspaceSaveResult MigrateLegacyToInstallation(
        string installRoot,
        bool overwriteExisting = false,
        TimeSpan? lockTimeout = null,
        WorkspaceMigrationReview? confirmedReview = null)
    {
        var normalizedRoot = NormalizeInstallRoot(installRoot);

        using var writeLock = TryAcquireLock("workspace-migrate-legacy", lockTimeout ?? DefaultLockTimeout);
        if (!writeLock.IsHeld)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.LockUnavailable,
                LockOwner = writeLock.OwnerInfo,
                ErrorMessage = $"另一个进程正在写入工作区状态（{writeLock.OwnerInfo}），无法迁移旧版进度。",
            };
        }

        try
        {
            var load = LoadDocumentWithStatus();
            if (load.Status == BackupLoadStatus.UnsupportedVersion)
                return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.CorruptedDiskBlocked, ErrorMessage = load.ErrorMessage };

            if (load.IsAllCorrupted)
            {
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.CorruptedDiskBlocked,
                    ErrorMessage = $"磁盘工作区文件及所有备份均已损坏（{load.ErrorMessage}），已阻止迁移。",
                };
            }

            if (load.Status == BackupLoadStatus.Missing || load.Value is null || !IsNonEmpty(load.Value.LegacyUnassigned))
            {
                if (overwriteExisting)
                {
                    return new WorkspaceSaveResult
                    {
                        Status = WorkspaceSaveStatus.ConcurrencyConflict,
                        ErrorMessage = "旧版草稿已变化或不再可用，请刷新后重新核对。",
                    };
                }
                var current = load.Value?.Installations.TryGetValue(normalizedRoot, out var existingEntry) == true
                    ? CloneSnapshot(existingEntry)
                    : CreateEmptySnapshot(normalizedRoot);
                var baseline = current.Revision > 0 ? CreateBaselineFromDisk(current) : WorkspaceBaseline.Empty;
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.Saved,
                    SavedSnapshot = current,
                    NewBaseline = baseline,
                };
            }

            var doc = load.Value;
            doc.Installations.TryGetValue(normalizedRoot, out var existing);

            var legacy = doc.LegacyUnassigned!;
            var review = existing is null ? null : new WorkspaceMigrationReview(
                normalizedRoot, existing.Revision, ComputeContentDigest(existing),
                legacy.Revision, ComputeContentDigest(legacy));
            // A replacement prompt also becomes invalid if another window cleared the target.
            if (overwriteExisting && (review is null || review != confirmedReview))
            {
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.ConcurrencyConflict,
                    CurrentOnDisk = existing is null ? null : CloneSnapshot(existing),
                    CurrentOnDiskBaseline = existing is null ? WorkspaceBaseline.Empty : CreateBaselineFromDisk(existing),
                    ErrorMessage = "确认期间工作区或旧版草稿已变化，请核对最新版本后重试。",
                };
            }

            if (existing is not null && IsNonEmpty(existing) && !overwriteExisting)
            {
                var existingClone = CloneSnapshot(existing);
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.ConcurrencyConflict,
                    CurrentOnDisk = existingClone,
                    CurrentOnDiskBaseline = CreateBaselineFromDisk(existingClone),
                    MigrationReview = review,
                    ConflictingDraftKeys = ComputeDifferingDraftKeys(doc.LegacyUnassigned!, existingClone),
                    ErrorMessage = "当前游戏目录已有独立的工作区进度；如需覆盖导入旧版数据请显式确认。",
                };
            }

            if (doc.SchemaVersion < CurrentSchemaVersion)
            {
                EnsureLegacyV1BackupExists(load.SourcePath!);
            }

            var nextRevision = (existing?.Revision ?? 0) + 1;
            var migrated = NormalizeSnapshot(doc.LegacyUnassigned!, normalizedRoot, CurrentSchemaVersion) with
            {
                Revision = nextRevision,
                UpdatedUtc = DateTimeOffset.UtcNow,
            };

            var updatedInstallations = new Dictionary<string, WorkspaceStateSnapshot>(doc.Installations, StringComparer.Ordinal)
            {
                [normalizedRoot] = migrated,
            };

            var nextDoc = new WorkspaceDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Installations = updatedInstallations,
                LegacyUnassigned = null,
            };

            WriteDocumentAtomic(nextDoc);

            var savedClone = CloneSnapshot(migrated);
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Saved,
                SavedSnapshot = savedClone,
                NewBaseline = CreateBaselineFromDisk(savedClone),
            };
        }
        catch (Exception ex)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    /// <summary>用户明确放弃导入旧版 v1 遗留数据时调用：保留 <c>.v1.legacy.bak</c> 备份并清理文档内未归属标记。</summary>
    public WorkspaceSaveResult DismissLegacyState(TimeSpan? lockTimeout = null)
    {
        using var writeLock = TryAcquireLock("workspace-dismiss-legacy", lockTimeout ?? DefaultLockTimeout);
        if (!writeLock.IsHeld)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.LockUnavailable,
                LockOwner = writeLock.OwnerInfo,
                ErrorMessage = $"另一个进程正在写入工作区状态（{writeLock.OwnerInfo}）。",
            };
        }

        try
        {
            var load = LoadDocumentWithStatus();
            if (load.Status == BackupLoadStatus.UnsupportedVersion)
                return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.CorruptedDiskBlocked, ErrorMessage = load.ErrorMessage };

            if (load.IsAllCorrupted)
            {
                return new WorkspaceSaveResult
                {
                    Status = WorkspaceSaveStatus.CorruptedDiskBlocked,
                    ErrorMessage = load.ErrorMessage,
                };
            }

            if (load.Status == BackupLoadStatus.Missing || load.Value is null || load.Value.LegacyUnassigned is null)
            {
                return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.Saved };
            }

            var doc = load.Value;
            if (doc.SchemaVersion < CurrentSchemaVersion)
            {
                EnsureLegacyV1BackupExists(load.SourcePath!);
            }

            var nextDoc = new WorkspaceDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Installations = new Dictionary<string, WorkspaceStateSnapshot>(doc.Installations, StringComparer.Ordinal),
                LegacyUnassigned = null,
            };

            WriteDocumentAtomic(nextDoc);
            return new WorkspaceSaveResult { Status = WorkspaceSaveStatus.Saved };
        }
        catch (Exception ex)
        {
            return new WorkspaceSaveResult
            {
                Status = WorkspaceSaveStatus.Failed,
                ErrorMessage = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    // ── 向后兼容旧版无 installRoot 接口（保留既有单测与未迁移调用方兼容） ──────────

    public BackupLoadResult<WorkspaceStateSnapshot> LoadWithStatus()
    {
        var docResult = LoadDocumentWithStatus();
        if (docResult.Status is BackupLoadStatus.Missing or BackupLoadStatus.AllCorrupted || docResult.Value is null)
        {
            return new BackupLoadResult<WorkspaceStateSnapshot>
            {
                Status = docResult.Status,
                SourcePath = docResult.SourcePath,
                ErrorMessage = docResult.ErrorMessage,
                Value = null,
            };
        }

        var doc = docResult.Value;
        WorkspaceStateSnapshot snapshot;
        if (doc.LegacyUnassigned is not null)
        {
            snapshot = CloneSnapshot(doc.LegacyUnassigned);
        }
        else if (doc.Installations.Count == 1)
        {
            snapshot = CloneSnapshot(doc.Installations.Values.First());
        }
        else
        {
            snapshot = new WorkspaceStateSnapshot
            {
                SchemaVersion = doc.SchemaVersion,
                ContentDigest = EmptyContentDigest,
            };
        }

        return new BackupLoadResult<WorkspaceStateSnapshot>
        {
            Status = docResult.Status,
            SourcePath = docResult.SourcePath,
            Value = snapshot,
        };
    }

    public WorkspaceStateSnapshot Load()
    {
        var result = LoadWithStatus();
        return result.Value ?? new WorkspaceStateSnapshot { ContentDigest = EmptyContentDigest };
    }

    public void Save(WorkspaceStateSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);

        using var writeLock = TryAcquireLock("workspace-save-legacy", DefaultLockTimeout);
        if (!writeLock.IsHeld)
        {
            throw new IOException($"另一个进程正在修改工作区文件（{writeLock.OwnerInfo}），请稍后重试。");
        }

        var normalized = NormalizeSnapshot(state, state.InstallRoot, schemaVersion: 1);
        var updated = normalized with
        {
            Revision = state.Revision > 0 ? state.Revision : 1,
            UpdatedUtc = DateTimeOffset.UtcNow,
        };
        var json = JsonSerializer.Serialize(updated, JsonOptions);
        AppDataPaths.AtomicWriteWithBackup(_filePath, json, validateExisting: IsReadableDocument);
    }

    // ── 内部文档序列化、解析、锁与备份 ───────────────────────────────────────

    private sealed record WorkspaceDocument
    {
        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public Dictionary<string, WorkspaceStateSnapshot> Installations { get; init; } = new(StringComparer.Ordinal);
        public WorkspaceStateSnapshot? LegacyUnassigned { get; init; }
    }

    private BackupLoadResult<WorkspaceDocument> LoadDocumentWithStatus()
    {
        return AppDataPaths.LoadJsonWithBackupFallback(
            _filePath,
            ParseDocument,
            IsValidDocument);
    }

    private static bool IsReadableDocument(string json) => ParseDocument(json) is { } doc && IsValidDocument(doc);

    private static bool IsValidDocument(WorkspaceDocument doc) =>
        doc.SchemaVersion is >= 1 and <= CurrentSchemaVersion
        && doc.Installations is not null;

    private static void CheckSupportedVersion(int version)
    {
        if (version > CurrentSchemaVersion)
            throw new UnsupportedDataVersionException($"工作区格式版本 {version} 需要新版管理器，已保留原文件和备份。");
    }

    private static bool IsValidStoredSnapshot(WorkspaceStateSnapshot snapshot)
    {
        CheckSupportedVersion(snapshot.SchemaVersion);
        // 旧版省略的字段会沿用默认空集合。显式 null 是损坏，不能在规范化时当作清空。
        return snapshot.SchemaVersion >= 1 && snapshot.DraftOverrides is not null
            && snapshot.IgnoredConflictKeys is not null && snapshot.WhitelistedNonVpkKeys is not null
            && snapshot.ManualCampaignFamilyGroups is not null;
    }

    private static WorkspaceDocument? ParseDocument(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var root = doc.RootElement;
        var hasInstallations = TryGetPropertyIgnoreCase(root, "installations", out var installationsProp);
        var hasSchemaVersion = TryGetPropertyIgnoreCase(root, "schemaVersion", out var schemaProp);
        var schemaVersion = 1;
        if (hasSchemaVersion)
        {
            if (schemaProp.ValueKind != JsonValueKind.Number || !schemaProp.TryGetInt32(out schemaVersion))
            {
                return null;
            }
        }

        CheckSupportedVersion(schemaVersion);
        if (schemaVersion < 1)
        {
            return null;
        }

        if (schemaVersion >= 2 || hasInstallations)
        {
            if (!hasInstallations || installationsProp.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var rawDoc = JsonSerializer.Deserialize<WorkspaceDocument>(json, JsonOptions);
            if (rawDoc is null || rawDoc.SchemaVersion < 1 || rawDoc.Installations is null)
            {
                return null;
            }

            CheckSupportedVersion(rawDoc.SchemaVersion);
            var normalizedMap = new Dictionary<string, WorkspaceStateSnapshot>(StringComparer.Ordinal);
            foreach (var (rawKey, rawSnap) in rawDoc.Installations)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawSnap is null || !IsValidStoredSnapshot(rawSnap)
                    || rawSnap.Revision < 0)
                {
                    return null;
                }

                string canonicalKey;
                try
                {
                    canonicalKey = NormalizeInstallRoot(rawKey);
                }
                catch
                {
                    canonicalKey = rawKey.Trim().ToUpperInvariant();
                }

                var normSnap = NormalizeSnapshot(rawSnap, canonicalKey, CurrentSchemaVersion) with
                {
                    Revision = rawSnap.Revision,
                    UpdatedUtc = rawSnap.UpdatedUtc,
                };
                normalizedMap[canonicalKey] = normSnap;
            }

            WorkspaceStateSnapshot? legacy = null;
            if (rawDoc.LegacyUnassigned is not null)
            {
                if (!IsValidStoredSnapshot(rawDoc.LegacyUnassigned)) return null;
                legacy = NormalizeSnapshot(rawDoc.LegacyUnassigned, null, 1) with
                {
                    Revision = Math.Max(0, rawDoc.LegacyUnassigned.Revision),
                    UpdatedUtc = rawDoc.LegacyUnassigned.UpdatedUtc,
                };
            }

            return new WorkspaceDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                UpdatedUtc = rawDoc.UpdatedUtc,
                Installations = normalizedMap,
                LegacyUnassigned = legacy,
            };
        }

        // 旧版 v1 扁平格式：必须至少包含可识别字段之一
        var hasKnownV1Field = hasSchemaVersion
                              || TryGetPropertyIgnoreCase(root, "draftOverrides", out _)
                              || TryGetPropertyIgnoreCase(root, "ignoredConflictKeys", out _);
        if (!hasKnownV1Field)
        {
            return null;
        }

        var parsedV1 = JsonSerializer.Deserialize<WorkspaceStateSnapshot>(json, JsonOptions);
        if (parsedV1 is null || !IsValidStoredSnapshot(parsedV1))
        {
            return null;
        }

        var normalizedV1 = NormalizeSnapshot(parsedV1, parsedV1.InstallRoot, 1) with
        {
            Revision = Math.Max(0, parsedV1.Revision),
            UpdatedUtc = parsedV1.UpdatedUtc,
        };

        return new WorkspaceDocument
        {
            SchemaVersion = 1,
            UpdatedUtc = normalizedV1.UpdatedUtc,
            Installations = new Dictionary<string, WorkspaceStateSnapshot>(StringComparer.Ordinal),
            LegacyUnassigned = normalizedV1,
        };
    }

    private void WriteDocumentAtomic(WorkspaceDocument doc)
    {
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        AppDataPaths.AtomicWriteWithBackup(_filePath, json, validateExisting: IsReadableDocument);
    }

    private void EnsureLegacyV1BackupExists(string sourcePath)
    {
        try
        {
            if (!File.Exists(LegacyPreMigrationBackupPath))
            {
                File.Copy(sourcePath, LegacyPreMigrationBackupPath, overwrite: false);
            }
        }
        catch
        {
            // 常规 .bak 与滚动备份仍会兜底，不因辅助备份失败阻塞迁移
        }
    }

    private void PreserveCorruptedPrimaryCopyIfExists()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture);
                File.Copy(_filePath, $"{_filePath}.corrupted.{stamp}.bak", overwrite: false);
            }
        }
        catch
        {
        }
    }

    private WriteLock TryAcquireLock(string operation, TimeSpan timeout)
    {
        var first = WriteLock.TryAcquire(_filePath, operation);
        if (first.IsHeld || timeout <= TimeSpan.Zero)
        {
            return first;
        }

        var sw = Stopwatch.StartNew();
        var latest = first;
        while (sw.Elapsed < timeout)
        {
            Thread.Sleep(15);
            var attempt = WriteLock.TryAcquire(_filePath, operation);
            if (attempt.IsHeld)
            {
                latest.Dispose();
                return attempt;
            }

            latest.Dispose();
            latest = attempt;
        }

        return latest;
    }

    private static WorkspaceStateSnapshot CreateEmptySnapshot(string normalizedRoot) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Revision = 0,
        ContentDigest = EmptyContentDigest,
        InstallRoot = normalizedRoot,
        DraftOverrides = new Dictionary<string, bool>(StringComparer.Ordinal),
        IgnoredConflictKeys = new List<string>(),
    };

    private static WorkspaceStateSnapshot NormalizeSnapshot(
        WorkspaceStateSnapshot source,
        string? installRoot,
        int schemaVersion)
    {
        var drafts = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (source.DraftOverrides is not null)
        {
            foreach (var (k, v) in source.DraftOverrides)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    drafts[k] = v;
                }
            }
        }

        var ignored = (source.IgnoredConflictKeys ?? new List<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var whitelisted = (source.WhitelistedNonVpkKeys ?? new List<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var families = (source.ManualCampaignFamilyGroups ?? new List<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var normalized = new WorkspaceStateSnapshot
        {
            SchemaVersion = schemaVersion,
            Revision = source.Revision,
            InstallRoot = installRoot,
            UpdatedUtc = source.UpdatedUtc,
            DraftOverrides = drafts,
            IgnoredConflictKeys = ignored,
            WhitelistedNonVpkKeys = whitelisted,
            ManualCampaignFamilyGroups = families,
        };

        return normalized with { ContentDigest = ComputeContentDigest(normalized) };
    }

    private static WorkspaceStateSnapshot CloneSnapshot(WorkspaceStateSnapshot source) => new()
    {
        SchemaVersion = source.SchemaVersion,
        Revision = source.Revision,
        ContentDigest = source.ContentDigest ?? ComputeContentDigest(source),
        InstallRoot = source.InstallRoot,
        UpdatedUtc = source.UpdatedUtc,
        DraftOverrides = new Dictionary<string, bool>(source.DraftOverrides ?? new Dictionary<string, bool>(), StringComparer.Ordinal),
        IgnoredConflictKeys = new List<string>(source.IgnoredConflictKeys ?? new List<string>()),
        WhitelistedNonVpkKeys = new List<string>(source.WhitelistedNonVpkKeys ?? new List<string>()),
        ManualCampaignFamilyGroups = new List<string>(source.ManualCampaignFamilyGroups ?? new List<string>()),
    };

    private static WorkspaceBaseline CreateBaselineFromDisk(WorkspaceStateSnapshot diskSnapshot) => new()
    {
        Revision = diskSnapshot.Revision,
        ContentDigest = diskSnapshot.ContentDigest ?? ComputeContentDigest(diskSnapshot),
        ExistsOnDisk = true,
        IsLegacyMigration = false,
        BaseSnapshot = CloneSnapshot(diskSnapshot),
    };

    private static bool IsNonEmpty(WorkspaceStateSnapshot? snapshot) =>
        snapshot is not null
        && (snapshot.DraftOverrides.Count > 0
            || snapshot.IgnoredConflictKeys.Count > 0
            || snapshot.WhitelistedNonVpkKeys.Count > 0
            || snapshot.ManualCampaignFamilyGroups.Count > 0);

    private static IReadOnlyList<string> ComputeDifferingDraftKeys(
        WorkspaceStateSnapshot local,
        WorkspaceStateSnapshot disk)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in local.DraftOverrides.Keys) keys.Add(k);
        foreach (var k in disk.DraftOverrides.Keys) keys.Add(k);

        var diff = new List<string>();
        foreach (var key in keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var inLocal = local.DraftOverrides.TryGetValue(key, out var lv);
            var inDisk = disk.DraftOverrides.TryGetValue(key, out var dv);
            if (inLocal != inDisk || (inLocal && lv != dv))
            {
                diff.Add(key);
            }
        }

        return diff;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
