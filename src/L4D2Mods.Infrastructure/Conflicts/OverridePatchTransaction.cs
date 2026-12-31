namespace L4D2Mods.Infrastructure.Conflicts;

public enum OverrideOperationKind
{
    Create = 0,
    Update = 1,
    Clear = 2,
}

public static class OverridePatchStage
{
    public const string Prepared = "prepared";
    public const string Staged = "staged";
    public const string ConfigWritten = "config-written";
    public const string PatchApplied = "patch-applied";
    public const string ManifestWritten = "manifest-written";
    public const string Completed = "completed";
    public const string RolledBack = "rolled-back";
    public const string Failed = "failed";
}

public sealed record FileStateDigest
{
    public bool Exists { get; init; }
    public string? Sha256 { get; init; }
    public long Length { get; init; }

    internal bool IsValid => Exists
        ? Length >= 0 && Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit)
        : Length == 0 && Sha256 is null;

    public bool Matches(FileStateDigest other)
    {
        if (Exists != other.Exists)
        {
            return false;
        }

        if (!Exists)
        {
            return true;
        }

        return Length == other.Length
               && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 补丁/清单/配置三文件跨文件父操作日志，存放在 <c>&lt;workDir&gt;\override-journal\&lt;opId&gt;.json</c>。
/// 所有恢复判断以磁盘实际内容摘要为唯一依据，绝不单靠 Stage 字符串盲目覆盖。
/// </summary>
public sealed record OverridePatchJournal
{
    public int SchemaVersion { get; init; } = 1;
    public required string OperationId { get; init; }
    public required OverrideOperationKind Kind { get; init; }
    public required string NormalizedInstallRoot { get; init; }
    public required string InstallRoot { get; init; }
    public required string Stage { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? FinishedUtc { get; init; }

    public required FileStateDigest PatchBefore { get; init; }
    public required FileStateDigest PatchAfter { get; init; }
    public required FileStateDigest ManifestBefore { get; init; }
    public required FileStateDigest ManifestAfter { get; init; }
    public required FileStateDigest ConfigBefore { get; init; }
    public required FileStateDigest ConfigAfter { get; init; }
    public required bool ConfigChangePlanned { get; init; }

    public string? PatchBackupPath { get; init; }
    public string? PatchStagedPath { get; init; }
    // Absent on older records. Never use a journal value as a filesystem path.
    public string? ManifestFileName { get; init; }
    public string? ManifestBackupPath { get; init; }
    public string? ManifestStagedPath { get; init; }
    public string? PatchStagedIdentity { get; init; }
    public string? PatchBackupIdentity { get; init; }
    public string? ManifestStagedIdentity { get; init; }
    public string? ManifestBackupIdentity { get; init; }

    public string? ConfigChildOperationId { get; init; }
    public string? ConfigChildJournalPath { get; init; }

    public string? Error { get; init; }
    public IReadOnlyList<string> Log { get; init; } = Array.Empty<string>();
}

public enum OverrideRecoveryAction
{
    AlreadyClean = 0,
    FinalizedCompleted = 1,
    CleanedUpBefore = 2,
    RolledBackToBefore = 3,
    BlockedExternalModification = 4,
    BlockedIncompleteOrCorrupted = 5,
    BlockedLockHeld = 6,
    BlockedGameRunning = 7,
    Failed = 8,
}

public sealed record OverrideRecoveryResult
{
    public required bool Success { get; init; }
    public required OverrideRecoveryAction Action { get; init; }
    public required bool ChangedTargetFiles { get; init; }
    public required bool CleanedUpArtifacts { get; init; }
    public string? OperationId { get; init; }
    public string? Message { get; init; }
    public string? LockOwner { get; init; }
    public IReadOnlyList<string> ExternalModifiedFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Log { get; init; } = Array.Empty<string>();
}

internal enum CommitCheckpoint
{
    AfterPreparedJournal = 0,
    AfterArtifactsStaged = 1,
    AfterConfigAppliedBeforeParentJournal = 2,
    AfterConfigWritten = 3,
    AfterPatchReplaced = 4,
    AfterManifestWritten = 5,
    BeforeCleanup = 6,
    BeforeTargetVerification = 7,
}

internal enum RecoveryCheckpoint
{
    AfterManifestRestored = 0,
    AfterPatchRestored = 1,
    AfterConfigRestored = 2,
}

/// <summary>仅用于测试模拟进程强杀（跳过 catch/finally，直接保留磁盘半写现场与未收口日志）。</summary>
internal sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException(string message) : base(message)
    {
    }
}
