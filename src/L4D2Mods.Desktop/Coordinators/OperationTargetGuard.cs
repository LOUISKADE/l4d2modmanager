using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record ReadOnlyIndexResolution
{
    public required bool HasTrustedSnapshot { get; init; }
    public required IReadOnlyList<CachedMod> Mods { get; init; }
    public string? MissingIndexMessage { get; init; }
    public bool ShouldClearPreviousUiSnapshot { get; init; }
    public bool ShouldPreservePersistedDraft { get; init; }
}

public sealed record TargetValidationResult
{
    public required bool Allowed { get; init; }
    public string? Reason { get; init; }
    public GameInstallation? Installation { get; init; }

    public static TargetValidationResult Allow(GameInstallation installation) => new()
    {
        Allowed = true,
        Installation = installation,
    };

    public static TargetValidationResult Block(string reason) => new()
    {
        Allowed = false,
        Reason = reason,
    };
}

/// <summary>
/// A1 目标路径来源与快照可信度守卫：
/// 1. 严格绑定当前安装目录、已加载快照目录与 addonlist.txt 基线路径，防止切目录或扫描未落稳时误写；
/// 2. 严格区分「索引库只读」与「游戏目录不可写」，不无故禁用只读查看与只读导出；
/// 3. 只读模式无匹配索引时绝不回退首条安装记录，清空上一目录 UI 快照并保留磁盘持久化草稿。
/// </summary>
public sealed class OperationTargetGuard
{
    // Resolve again at command execution, including calls made outside WPF bindings.
    internal Func<string?>? AccountWriteBlocker { get; set; }
    public const string ReadOnlyMissingIndexMessage = "当前游戏目录尚无可用索引，请等待索引写入完成后刷新";

    public GameInstallation? CurrentInstallation { get; private set; }
    public GameInstallation? SnapshotInstallation { get; private set; }
    public string? BaselineDocumentPath { get; private set; }
    public bool HasTrustedSnapshot { get; private set; }

    /// <summary>SQLite 索引库（catalog.db）处于只读模式（另一进程持有索引写锁）。</summary>
    public bool IsIndexReadOnly { get; private set; }
    public string? IndexReadOnlyReason { get; private set; }

    /// <summary>游戏目录实际写能力（与索引库只读严格分离）。</summary>
    public WriteCapability GameDirectoryWriteCapability { get; private set; } = WriteCapability.Unknown;
    public string? GameDirectoryWriteProblem { get; private set; }

    public string? LastJournalInstallRoot { get; private set; }
    public string? LoadedPackInstallRoot { get; private set; }
    public string? PendingOverrideInstallRoot { get; private set; }
    public string? PendingSyncInstallRoot { get; private set; }

    public static string NormalizePath(string path) =>
        GameInstallation.NormalizeInstallRoot(path);

    public static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>检查候选文件/目录路径是否确实位于指定安装根目录下（按目录边界判定，避免前缀误判）。</summary>
    public static bool IsPathInsideRoot(string? rootPath, string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            var root = NormalizePath(rootPath);
            var candidate = NormalizePath(candidatePath);
            if (string.Equals(root, candidate, StringComparison.Ordinal))
            {
                return true;
            }

            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static ReadOnlyIndexResolution ResolveReadOnlyIndexResult(
        GameInstallation installation,
        long? matchedInstallationId,
        IReadOnlyList<CachedMod>? queriedMods)
    {
        ArgumentNullException.ThrowIfNull(installation);

        if (matchedInstallationId is null)
        {
            return new ReadOnlyIndexResolution
            {
                HasTrustedSnapshot = false,
                Mods = Array.Empty<CachedMod>(),
                MissingIndexMessage = ReadOnlyMissingIndexMessage,
                ShouldClearPreviousUiSnapshot = true,
                ShouldPreservePersistedDraft = true,
            };
        }

        return new ReadOnlyIndexResolution
        {
            HasTrustedSnapshot = true,
            Mods = queriedMods ?? Array.Empty<CachedMod>(),
            MissingIndexMessage = null,
            ShouldClearPreviousUiSnapshot = false,
            ShouldPreservePersistedDraft = false,
        };
    }

    /// <summary>
    /// 开始切换到新安装目录（或清空安装）时清理与上一目录绑定的快照和辅助上下文。
    /// 若与当前安装相同则保留当前写能力探测结果，避免无意义清空。
    /// </summary>
    public bool BeginInstallationContext(GameInstallation? nextInstallation)
    {
        var switched = nextInstallation is null
            ? CurrentInstallation is not null
            : CurrentInstallation is null || !PathsEqual(CurrentInstallation.InstallRoot, nextInstallation.InstallRoot);

        CurrentInstallation = nextInstallation;
        if (!switched)
        {
            return false;
        }

        SnapshotInstallation = null;
        BaselineDocumentPath = null;
        HasTrustedSnapshot = false;
        IsIndexReadOnly = false;
        IndexReadOnlyReason = null;
        GameDirectoryWriteCapability = nextInstallation?.WriteCapability ?? WriteCapability.Unknown;
        GameDirectoryWriteProblem = nextInstallation?.WriteProblem;
        ClearScopedArtifacts();
        return true;
    }

    public void CommitTrustedSnapshot(
        GameInstallation installation,
        string? baselineDocumentPath,
        bool isIndexReadOnly,
        string? indexReadOnlyReason)
    {
        ArgumentNullException.ThrowIfNull(installation);

        var switched = CurrentInstallation is null
            || !PathsEqual(CurrentInstallation.InstallRoot, installation.InstallRoot);
        if (switched)
        {
            ClearScopedArtifacts();
            GameDirectoryWriteCapability = installation.WriteCapability;
            GameDirectoryWriteProblem = installation.WriteProblem;
        }
        else if (installation.WriteCapability != WriteCapability.Unknown)
        {
            GameDirectoryWriteCapability = installation.WriteCapability;
            GameDirectoryWriteProblem = installation.WriteProblem;
        }

        CurrentInstallation = installation;
        SnapshotInstallation = installation;
        BaselineDocumentPath = baselineDocumentPath;
        HasTrustedSnapshot = true;
        IsIndexReadOnly = isIndexReadOnly;
        IndexReadOnlyReason = indexReadOnlyReason;
    }

    public void MarkNoTrustedSnapshot(
        GameInstallation? installation,
        bool isIndexReadOnly,
        string? indexReadOnlyReason)
    {
        var switched = installation is null
            ? CurrentInstallation is not null
            : CurrentInstallation is null || !PathsEqual(CurrentInstallation.InstallRoot, installation.InstallRoot);

        CurrentInstallation = installation;
        SnapshotInstallation = null;
        BaselineDocumentPath = null;
        HasTrustedSnapshot = false;
        IsIndexReadOnly = isIndexReadOnly;
        IndexReadOnlyReason = indexReadOnlyReason;

        if (switched)
        {
            GameDirectoryWriteCapability = installation?.WriteCapability ?? WriteCapability.Unknown;
            GameDirectoryWriteProblem = installation?.WriteProblem;
        }

        ClearScopedArtifacts();
    }

    public void UpdateGameDirectoryWriteCapability(
        GameInstallation installation,
        WriteCapability capability,
        string? problem)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (CurrentInstallation is null || !PathsEqual(CurrentInstallation.InstallRoot, installation.InstallRoot))
        {
            return;
        }

        GameDirectoryWriteCapability = capability;
        GameDirectoryWriteProblem = problem;
    }

    public void RecordLastJournal(GameInstallation installation) =>
        LastJournalInstallRoot = NormalizePath(installation.InstallRoot);

    public void ClearLastJournal() => LastJournalInstallRoot = null;

    public void RecordLoadedPack(GameInstallation installation) =>
        LoadedPackInstallRoot = NormalizePath(installation.InstallRoot);

    public void ClearLoadedPack() => LoadedPackInstallRoot = null;

    public void RecordPendingOverride(GameInstallation installation) =>
        PendingOverrideInstallRoot = NormalizePath(installation.InstallRoot);

    public void ClearPendingOverride() => PendingOverrideInstallRoot = null;

    public void RecordPendingSync(GameInstallation installation) =>
        PendingSyncInstallRoot = NormalizePath(installation.InstallRoot);

    public void ClearPendingSync() => PendingSyncInstallRoot = null;

    public void ClearScopedArtifacts()
    {
        LastJournalInstallRoot = null;
        LoadedPackInstallRoot = null;
        PendingOverrideInstallRoot = null;
        PendingSyncInstallRoot = null;
    }

    /// <summary>只读查看/详情/筛选：只要有匹配快照即允许，不受索引库只读或游戏目录不可写限制。</summary>
    public TargetValidationResult ValidateReadOnlyView(string operationName)
    {
        if (CurrentInstallation is null)
        {
            return TargetValidationResult.Block($"尚未定位游戏目录，无法{operationName}。");
        }

        if (!HasTrustedSnapshot || SnapshotInstallation is null)
        {
            return TargetValidationResult.Block(
                IsIndexReadOnly
                    ? $"{ReadOnlyMissingIndexMessage}，暂无法{operationName}。"
                    : $"当前游戏目录尚无可用快照，请先刷新后再{operationName}。");
        }

        if (!PathsEqual(CurrentInstallation.InstallRoot, SnapshotInstallation.InstallRoot))
        {
            return TargetValidationResult.Block($"当前快照与所选游戏目录不一致，请刷新后再{operationName}。");
        }

        return TargetValidationResult.Allow(CurrentInstallation);
    }

    /// <summary>只读导出（从游戏目录读取并写入用户指定外部路径）：要求目录匹配且有可信快照，不因索引库只读或游戏目录不可写被误拦。</summary>
    public TargetValidationResult ValidateExport(string operationName)
    {
        return ValidateReadOnlyView(operationName);
    }

    /// <summary>向游戏目录写入（应用配置、撤销写入、覆盖补丁、预下载、导入安装、插件、退订清理）前的目标路径守卫。</summary>
    public TargetValidationResult ValidateGameMutation(
        string operationName,
        bool requireBaselineMatch = false,
        string? scopedArtifactInstallRoot = null,
        string? scopedArtifactLabel = null,
        bool requireScopedArtifactPresent = false)
    {
        if (AccountWriteBlocker?.Invoke() is { } blocked) return TargetValidationResult.Block(blocked);
        if (CurrentInstallation is null)
        {
            return TargetValidationResult.Block($"尚未定位 Left 4 Dead 2 游戏目录，无法{operationName}。");
        }

        if (!HasTrustedSnapshot || SnapshotInstallation is null)
        {
            return TargetValidationResult.Block(
                IsIndexReadOnly
                    ? $"{ReadOnlyMissingIndexMessage}，已阻止{operationName}。"
                    : $"当前游戏目录尚无可信 MOD 快照，已阻止{operationName}，请先刷新。");
        }

        if (!PathsEqual(CurrentInstallation.InstallRoot, SnapshotInstallation.InstallRoot))
        {
            return TargetValidationResult.Block($"当前界面快照与目标游戏目录不一致，已阻止{operationName}以防误写，请先刷新。");
        }

        if (requireBaselineMatch && !PathsEqual(BaselineDocumentPath, CurrentInstallation.AddonListPath))
        {
            return TargetValidationResult.Block($"当前 addonlist.txt 基线与目标游戏目录不一致，已阻止{operationName}，请先刷新。");
        }

        if (requireScopedArtifactPresent && string.IsNullOrWhiteSpace(scopedArtifactInstallRoot))
        {
            return TargetValidationResult.Block($"缺少{scopedArtifactLabel ?? "操作上下文"}的目录归属信息，已阻止{operationName}，请重新加载。");
        }

        if (!string.IsNullOrWhiteSpace(scopedArtifactInstallRoot)
            && !PathsEqual(scopedArtifactInstallRoot, CurrentInstallation.InstallRoot))
        {
            return TargetValidationResult.Block($"{scopedArtifactLabel ?? "当前操作项"}属于其他游戏目录，已阻止{operationName}，请重新加载。");
        }

        if (GameDirectoryWriteCapability == WriteCapability.ReadOnly)
        {
            var reason = string.IsNullOrWhiteSpace(GameDirectoryWriteProblem)
                ? "目录无写入权限"
                : GameDirectoryWriteProblem;
            return TargetValidationResult.Block($"当前游戏目录不可写（{reason}），已阻止{operationName}；只读查看与导出仍可正常使用。");
        }

        return TargetValidationResult.Allow(CurrentInstallation);
    }

    /// <summary>校验待读取/写入的 MOD 主文件路径确实隶属于当前目标安装目录。</summary>
    public static TargetValidationResult ValidateModPathForInstallation(
        GameInstallation installation,
        string? modPrimaryPath,
        string modDisplayName)
    {
        ArgumentNullException.ThrowIfNull(installation);

        if (string.IsNullOrWhiteSpace(modPrimaryPath))
        {
            return TargetValidationResult.Block($"无法定位「{modDisplayName}」的 VPK 路径。");
        }

        if (!IsPathInsideRoot(installation.InstallRoot, modPrimaryPath))
        {
            return TargetValidationResult.Block($"「{modDisplayName}」的文件路径不属于当前游戏目录，已阻止操作。");
        }

        return TargetValidationResult.Allow(installation);
    }
}
