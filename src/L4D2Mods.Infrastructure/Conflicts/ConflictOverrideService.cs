using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;

namespace L4D2Mods.Infrastructure.Conflicts;

public enum OverrideTier
{
    /// <summary>第一档：纯贴图/材质/音效/图标，可安全一键生成无损覆盖补丁。</summary>
    SafeCosmetic = 0,

    /// <summary>第二档：3D 模型，需整套模型文件一并纳入并强提示风险。</summary>
    ModelCaution = 1,

    /// <summary>第三档：脚本/地图/逻辑文件，禁止强行混盖，只能二选一。</summary>
    BlockedLogic = 2,
}

public sealed record OverridePreview
{
    public required OverrideTier Tier { get; init; }
    public required bool Allowed { get; init; }
    public required string ConflictPath { get; init; }
    public IReadOnlyList<string> ConflictPaths { get; init; } = Array.Empty<string>();
    public required string WinnerStableKey { get; init; }
    public required string WinnerVpkPath { get; init; }
    public required string WinnerDisplayName { get; init; }
    public required IReadOnlyList<string> LoserDisplayNames { get; init; }
    public required IReadOnlyList<string> FilesToBundle { get; init; }
    public required string RiskBadgeText { get; init; }
    public required string FinalEffectHeadline { get; init; }
    public required string CoveredDetail { get; init; }
    public required string RiskWarning { get; init; }
    public string? BlockReason { get; init; }
    // 仅当前确认会话可用。不得从共享包或历史规则反序列化为已确认的预览。
    internal string? SelectionDigest { get; init; }
}

public sealed record OverrideRuleRecord
{
    public required string ConflictPath { get; init; }
    public required string WinnerStableKey { get; init; }
    public string? WinnerVpkPath { get; init; }
    public required string WinnerDisplayName { get; init; }
    public required IReadOnlyList<string> LoserDisplayNames { get; init; }
    public required IReadOnlyList<string> BundledFiles { get; init; }
    public required DateTimeOffset CreatedUtc { get; init; }
}

public sealed record OverrideApplyResult
{
    public required bool Success { get; init; }
    public string? PatchVpkPath { get; init; }
    public int TotalBundledFiles { get; init; }
    public int ActiveRuleCount { get; init; }
    /// <summary>本次实际应用的预览组数，不包含既有规则或被跳过的预览。</summary>
    public int AppliedPreviewCount { get; init; }
    public DateTimeOffset? AppliedRuleTime { get; init; }
    public string? Error { get; init; }
    public string? OperationId { get; init; }
    public string? JournalPath { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 纯本地、零 AI 依赖的无损冲突覆盖补丁引擎。
/// 严格执行三档安全边界：
/// - 贴图/材质/音效：自动解析 .vmt 依赖贴图并提取到 _00_l4d2mods_override.vpk；
/// - 3D 模型：自动拉齐同前缀 .mdl/.vvd/.vtx/.phy 整套文件，但必须向用户强警告；
/// - 脚本/地图/任务：硬拦截，禁止强行混盖。
/// 不修改原版 Steam 或本地 VPK，清理前校验补丁和用户配置。
///
/// 跨文件事务不变量（B1）：
/// - 固定锁序：始终先取清单锁（Lock 1: _manifestPath），再取配置锁（Lock 2: addonlist）；
/// - 写前保存三文件前后摘要与已校验前镜像备份，并写父操作 journal；
/// - 三文件落盘后全部复核 SHA-256 才标记 completed；
/// - 崩溃恢复严格基于磁盘实际内容摘要与路径白名单，幂等且不覆盖第三方外部修改。
/// </summary>
public sealed partial class ConflictOverrideService
{
    public const string PatchFileName = "_00_l4d2mods_override.vpk";
    internal const string StagedPatchPrefix = "._l4d2mods_override_";
    internal const string OverrideJournalFolderName = "override-journal";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _manifestPath;
    private readonly string _workDir;

    // 预算按一次操作实际保留的资源计算。保留空间给游戏库索引、图像及写盘时的临时缓冲。
    private const long MiB = 1024L * 1024;
    internal long MaxPatchBytes { get; init; } =
        Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 512 * MiB, 1536 * MiB);

    public ConflictOverrideService(string? manifestPath = null, string? workDirectory = null)
    {
        _manifestPath = Path.GetFullPath(manifestPath ?? DefaultManifestPath);
        _workDir = Path.GetFullPath(
            workDirectory
            ?? Path.GetDirectoryName(_manifestPath)
            ?? AddonListApplier.DefaultWorkDirectory);
    }

    public static string DefaultManifestPath =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("override_patch_manifest.json");

    // Loading the library must never copy or overwrite rules. If an old installation
    // has a patch, read its legacy rules until the first successful scoped commit.
    private sealed record LegacySource(string Path, LibraryStamp Rules, string PatchPath, string PatchFingerprint);
    private LegacySource? _legacy;

    private string ResolveReadPath(string? patchFingerprint = null)
    {
        if (_legacy is not { } legacy || File.Exists(_manifestPath)) return _manifestPath;
        // Reuse the transaction's observed patch. A later rename or edit revokes
        // the fallback even if the user has kept this window open.
        patchFingerprint ??= LibraryStamp.Read(legacy.PatchPath)?.Fingerprint;
        return patchFingerprint == legacy.PatchFingerprint && LibraryStamp.Read(legacy.Path) == legacy.Rules
            ? legacy.Path : _manifestPath;
    }

    public static ConflictOverrideService ForInstallation(GameInstallation installation, string workRoot)
    {
        var scoped = ResolveManifestPathForInstallation(installation, workRoot);
        var legacy = Path.Combine(Path.GetDirectoryName(scoped)!, "override_patch_manifest.json");
        var service = new ConflictOverrideService(scoped, workRoot);
        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        if (File.Exists(scoped) || !File.Exists(legacy) || !File.Exists(patchPath)) return service;

        // A copied VPK is not evidence that this installation owns global rules.
        // Reuse the completed receipt and never migrate anything on a read.
        try
        {
            if (LibraryStamp.Read(legacy) is { } rules && LibraryStamp.Read(patchPath) is { } patch &&
                service.HasPatchReceipt(installation, legacy, patch.Digest, rules.Digest))
                service._legacy = new LegacySource(legacy, rules, patchPath, patch.Fingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the patch protected as unowned until the next successful scan.
        }
        return service;
    }

    public static string ResolveManifestPathForInstallation(GameInstallation installation, string? workRoot = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var root = string.IsNullOrWhiteSpace(workRoot)
            ? L4D2Mods.Infrastructure.Persistence.AppDataPaths.RootDirectory
            : Path.GetFullPath(workRoot);

        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var installHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return Path.Combine(root, $"override_patch_manifest.{installHash}.json");
    }

    public string ManifestPath => _manifestPath;

    public string WorkDirectory => _workDir;

    public string OverrideJournalDirectory => Path.Combine(_workDir, OverrideJournalFolderName);

    public static OverrideTier ClassifyTier(string entryPath)
    {
        ArgumentNullException.ThrowIfNull(entryPath);
        var lower = entryPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        // 分组清单以 | 分隔资源。拒绝可被重新解释为其他路径的条目。
        if (lower.IndexOfAny(['|', ':', '\0']) >= 0
            || lower.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
        {
            return OverrideTier.BlockedLogic;
        }

        var ext = Path.GetExtension(lower);

        // 第三档：脚本、地图、任务、配置 —— 硬拦截
        if (lower.StartsWith("scripts/", StringComparison.Ordinal)
            || lower.StartsWith("maps/", StringComparison.Ordinal)
            || lower.StartsWith("missions/", StringComparison.Ordinal)
            || lower.StartsWith("cfg/", StringComparison.Ordinal)
            || lower.StartsWith("console/", StringComparison.Ordinal)
            || ext is ".nut" or ".bsp" or ".nav" or ".cfg")
        {
            return OverrideTier.BlockedLogic;
        }

        // 第二档：3D 模型 —— 允许但必须强警告
        if (lower.StartsWith("models/", StringComparison.Ordinal)
            || ext is ".mdl" or ".vvd" or ".vtx" or ".phy" or ".ani")
        {
            return OverrideTier.ModelCaution;
        }

        // 第一档：贴图、材质、音效、音乐、粒子、UI
        if (lower.StartsWith("materials/", StringComparison.Ordinal)
            || lower.StartsWith("sound/", StringComparison.Ordinal)
            || lower.StartsWith("particles/", StringComparison.Ordinal)
            || ext is ".vtf" or ".vmt" or ".wav" or ".mp3" or ".tga" or ".dds")
        {
            return OverrideTier.SafeCosmetic;
        }

        return OverrideTier.BlockedLogic;
    }

    /// <summary>生成单个冲突路径的后果预览（兼容旧调用）。</summary>
    public OverridePreview BuildPreview(
        string conflictPath,
        string winnerStableKey,
        string winnerVpkPath,
        string winnerDisplayName,
        IReadOnlyList<string> loserDisplayNames) =>
        BuildGroupPreview(new[] { conflictPath }, winnerStableKey, winnerVpkPath, winnerDisplayName, loserDisplayNames);

    /// <summary>生成同一冲突组内多个关联文件（如 .vmt + .vtf 或同枪多条开火音效）的一揽子覆盖补丁预览。</summary>
    public OverridePreview BuildGroupPreview(
        IReadOnlyList<string> conflictPaths,
        string winnerStableKey,
        string winnerVpkPath,
        string winnerDisplayName,
        IReadOnlyList<string> loserDisplayNames)
    {
        var normalizedPaths = conflictPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('\\', '/').TrimStart('/').ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var groupKey = string.Join("|", normalizedPaths);
        var tier = normalizedPaths.Select(ClassifyTier).DefaultIfEmpty(OverrideTier.BlockedLogic).Max();
        var losersText = string.Join("、", loserDisplayNames);

        if (tier == OverrideTier.BlockedLogic)
        {
            return new OverridePreview
            {
                Tier = tier,
                Allowed = false,
                ConflictPath = groupKey,
                ConflictPaths = normalizedPaths,
                WinnerStableKey = winnerStableKey,
                WinnerVpkPath = winnerVpkPath,
                WinnerDisplayName = winnerDisplayName,
                LoserDisplayNames = loserDisplayNames,
                FilesToBundle = Array.Empty<string>(),
                RiskBadgeText = "禁止强行混盖（逻辑/地图文件）",
                FinalEffectHeadline = "无法安全兼容共存，请二选一",
                CoveredDetail = $"无法安全覆盖 {normalizedPaths.FirstOrDefault(p => ClassifyTier(p) == OverrideTier.BlockedLogic)}。",
                RiskWarning = "强行用外部脚本或地图文件覆盖另一方，极易导致地图机关卡死、剧情不触发或联机失败。请直接点击「保留这个（停用其他冲突 MOD）」。",
                BlockReason = "为防止破坏地图或脚本逻辑，已拦截对该类文件生成覆盖补丁。",
            };
        }

        Selection selection;
        try
        {
            selection = ReadSelection(winnerVpkPath, winnerStableKey, normalizedPaths, new PatchReads(MaxPatchBytes));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new OverridePreview
            {
                Tier = tier,
                Allowed = false,
                ConflictPath = groupKey,
                ConflictPaths = normalizedPaths,
                WinnerStableKey = winnerStableKey,
                WinnerVpkPath = winnerVpkPath,
                WinnerDisplayName = winnerDisplayName,
                LoserDisplayNames = loserDisplayNames,
                FilesToBundle = Array.Empty<string>(),
                RiskBadgeText = "无法预览",
                FinalEffectHeadline = $"无法读取「{winnerDisplayName}」的覆盖资源",
                CoveredDetail = ex.Message,
                RiskWarning = "请检查文件是否仍在下载或已损坏，刷新模组库后再试。",
                BlockReason = $"无法完整读取「{winnerDisplayName}」的资源，请刷新模组库后重新预览。{ex.Message}",
            };
        }

        var filesToBundle = selection.Files;
        if (tier == OverrideTier.ModelCaution)
        {
            return new OverridePreview
            {
                Tier = tier,
                Allowed = true,
                ConflictPath = groupKey,
                ConflictPaths = normalizedPaths,
                WinnerStableKey = winnerStableKey,
                WinnerVpkPath = winnerVpkPath,
                WinnerDisplayName = winnerDisplayName,
                LoserDisplayNames = loserDisplayNames,
                FilesToBundle = filesToBundle,
                SelectionDigest = selection.Digest,
                RiskBadgeText = "中等风险 · 3D 模型整套覆盖",
                FinalEffectHeadline = $"两个 MOD 同时保留；该模型位置将强行显示「{winnerDisplayName}」的模型",
                CoveredDetail = $"「{losersText}」中的同名 3D 模型会被盖住（其地图与其余非冲突内容保留）；已自动打包整套 {filesToBundle.Count} 个模型文件防错乱。",
                RiskWarning = "注意：1) 若该模型依赖自定义动作骨骼或脚本，单独抽模型可能出现动作错位或紫黑贴图；2) 若联机房开启严格一致性校验（sv_consistency 1），可能被服务器提示模型不一致。随时可点击「清除覆盖补丁」一键还原，绝不修改原 VPK。",
            };
        }

        return new OverridePreview
        {
            Tier = tier,
            Allowed = true,
            ConflictPath = groupKey,
            ConflictPaths = normalizedPaths,
            WinnerStableKey = winnerStableKey,
            WinnerVpkPath = winnerVpkPath,
            WinnerDisplayName = winnerDisplayName,
            LoserDisplayNames = loserDisplayNames,
            FilesToBundle = filesToBundle,
            SelectionDigest = selection.Digest,
            RiskBadgeText = "低风险 · 贴图/音效无损优先补丁",
            FinalEffectHeadline = $"两个 MOD 同时保留；这组 {normalizedPaths.Count} 个冲突资源将一并强行生效「{winnerDisplayName}」的版本",
            CoveredDetail = $"「{losersText}」的同名贴图/音效会被盖住，但它的地图关卡及其他内容完全不受影响。已自动识别并一揽子打包 {filesToBundle.Count} 个关联文件（含 .vmt 引用贴图防紫黑格）。",
            RiskWarning = "提示：1) 如果被盖住的地图原本在该贴图上画了剧情彩蛋或过关文字，将会被新贴图遮挡；2) 补丁存放在独立的 addons\\_00_l4d2mods_override.vpk，绝不改动原 MOD 文件，随时可一键清除复原。",
        };
    }

    public OverrideApplyResult ApplyOverride(
        GameInstallation installation,
        OverridePreview preview,
        bool requireGameStopped = true) =>
        ApplyOverrideInternal(installation, preview, requireGameStopped, faultInjector: null);

    internal OverrideApplyResult ApplyOverrideInternal(
        GameInstallation installation,
        OverridePreview preview,
        bool requireGameStopped,
        Action<CommitCheckpoint>? faultInjector)
    {
        if (!preview.Allowed)
        {
            return new OverrideApplyResult { Success = false, Error = preview.BlockReason ?? "该类型冲突禁止生成覆盖补丁。" };
        }

        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new OverrideApplyResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再生成覆盖补丁。" };
        }

        if (!File.Exists(preview.WinnerVpkPath))
        {
            return new OverrideApplyResult { Success = false, Error = $"找不到胜出方 VPK：{preview.WinnerVpkPath}" };
        }

        var incomingPaths = ExtractNormalizedConflictPaths(preview);
        if (incomingPaths.Count == 0)
        {
            return new OverrideApplyResult { Success = false, Error = "未指定任何有效的冲突资源路径。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);

        try
        {
            // 固定锁序：Lock 1（补丁清单锁）→ Lock 2（addonlist 配置锁），全事务持锁防中间窗口与不可重入自锁
            using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override");
            if (!manifestLock.IsHeld)
            {
                throw new IOException($"另一个补丁操作正在进行（{manifestLock.OwnerInfo}）。");
            }

            using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist", installation.AddonListPath);
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var beforeSelection = ReadOverrideTargets(installation);
            var existingRules = ReadRulesForUpdate(patchPath, beforeSelection.Patch);
            var reads = new PatchReads(MaxPatchBytes);
            var selection = VerifyPreview(preview, incomingPaths, reads);
            var incomingBytesByRule = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase);
            var incomingSet = new HashSet<string>(incomingPaths, StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var nextRules = PreserveRules(existingRules, incomingSet, out var fallbackFromExistingPatch, warnings);

            // Add per-path records for every path in the new selection with freshly resolved dependencies.
            var now = DateTimeOffset.UtcNow;
            foreach (var targetPath in incomingPaths)
            {
                var deps = selection.Dependencies[targetPath];
                incomingBytesByRule[targetPath] = selection.BytesForRule(targetPath);
                nextRules.Add(new OverrideRuleRecord
                {
                    ConflictPath = targetPath,
                    WinnerStableKey = preview.WinnerStableKey,
                    WinnerVpkPath = preview.WinnerVpkPath,
                    WinnerDisplayName = preview.WinnerDisplayName,
                    LoserDisplayNames = preview.LoserDisplayNames,
                    BundledFiles = deps,
                    CreatedUtc = now,
                });
            }

            var finalRules = DeduplicateAndOrderRules(nextRules);
            var mergedFiles = ExtractMergedFiles(finalRules, patchPath, fallbackFromExistingPatch, incomingBytesByRule, reads);

            var kind = File.Exists(patchPath) ? OverrideOperationKind.Update : OverrideOperationKind.Create;
            var (opId, journalPath) = CommitPatchWithLocksHeld(
                installation,
                patchPath,
                kind,
                finalRules,
                mergedFiles,
                requireGameStopped,
                faultInjector, reviewedTargets: beforeSelection);

            return new OverrideApplyResult
            {
                Success = true,
                PatchVpkPath = patchPath,
                TotalBundledFiles = mergedFiles.Count,
                ActiveRuleCount = finalRules.Count,
                AppliedPreviewCount = 1,
                AppliedRuleTime = now,
                OperationId = opId,
                JournalPath = journalPath,
                Warnings = warnings,
            };
        }
        catch (SimulatedCrashException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OverrideApplyResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    /// <summary>
    /// 批量应用多组冲突覆盖预览（一键自动解决全部安全冲突 / 好友联机包 v2 重建混搭补丁）：
    /// 仅取一次双锁、打包一次 _00_l4d2mods_override.vpk、提交一次三文件原子事务。
    /// </summary>
    public OverrideApplyResult ApplyOverridesBatch(
        GameInstallation installation,
        IReadOnlyList<OverridePreview> previews,
        bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (previews is null || previews.Count == 0)
        {
            return new OverrideApplyResult { Success = false, Error = "没有需要应用的覆盖预览。" };
        }

        if (previews.Any(p => !p.Allowed))
        {
            return new OverrideApplyResult { Success = false, Error = "所选资源中包含无法应用的预览，请刷新后重新选择。" };
        }

        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new OverrideApplyResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再批量生成覆盖补丁。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);

        try
        {
            using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override-batch");
            if (!manifestLock.IsHeld)
            {
                throw new IOException($"另一个补丁操作正在进行（{manifestLock.OwnerInfo}）。");
            }

            using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-batch-addonlist", installation.AddonListPath);
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var beforeSelection = ReadOverrideTargets(installation);
            var existingRules = ReadRulesForUpdate(patchPath, beforeSelection.Patch);
            var warnings = new List<string>();
            var allIncomingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            var rawIncomingRules = new List<OverrideRuleRecord>();
            var reads = new PatchReads(MaxPatchBytes);
            var incomingBytesByRule = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase);
            var lastPreviewByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // Last choice wins. Skip a superseded group in full, never split a model set.
            var pathsByGroup = previews.Select(ExtractNormalizedConflictPaths).ToArray();
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var superseded = new HashSet<int>();
            for (var index = previews.Count - 1; index >= 0; index--)
            {
                var group = pathsByGroup[index];
                if (group.Any(claimed.Contains)) superseded.Add(index);
                else claimed.UnionWith(group);
            }
            if (superseded.Count > 0)
                warnings.Add($"有 {superseded.Count} 组混搭规则与后面的选择重复，已整组跳过。");

            for (var index = 0; index < previews.Count; index++)
            {
                if (superseded.Contains(index)) continue;
                var preview = previews[index];
                var paths = pathsByGroup[index];
                var selection = VerifyPreview(preview, paths, reads);
                foreach (var targetPath in paths)
                {
                    allIncomingPaths.Add(targetPath);
                    lastPreviewByPath[targetPath] = index;
                    incomingBytesByRule[targetPath] = selection.BytesForRule(targetPath);
                    var deps = selection.Dependencies[targetPath];
                    rawIncomingRules.Add(new OverrideRuleRecord
                    {
                        ConflictPath = targetPath,
                        WinnerStableKey = preview.WinnerStableKey,
                        WinnerVpkPath = preview.WinnerVpkPath,
                        WinnerDisplayName = preview.WinnerDisplayName,
                        LoserDisplayNames = preview.LoserDisplayNames,
                        BundledFiles = deps,
                        CreatedUtc = now,
                    });
                }
            }

            // 同路径多条预览以最后一条为准，再做共享依赖字节级冲突检测（R-04）
            var incomingRules = DeduplicateAndOrderRules(rawIncomingRules);

            // 预提取所有未被覆盖的既有历史规则，检测新规则是否与历史规则产生共享依赖冲突
            var candidateOldRules = PreserveRules(existingRules, allIncomingPaths, out var candidateFallback, warnings);
            var oldBytesByPath = new Dictionary<string, (OverrideRuleRecord Owner, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);
            foreach (var oldRule in candidateOldRules)
            {
                var extractedOld = ExtractRuleBytes(oldRule, patchPath, candidateFallback, reads);
                foreach (var (p, data) in extractedOld)
                {
                    oldBytesByPath.TryAdd(p, (oldRule, data));
                }
            }

            var depConflictWarnings = new List<string>();
            var rejectedIncomingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var incomingOwnersByBundledPath = new Dictionary<string, List<(OverrideRuleRecord Rule, byte[] Bytes)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in incomingRules)
            {
                foreach (var (p, data) in incomingBytesByRule[rule.ConflictPath])
                {
                    if (!incomingOwnersByBundledPath.TryGetValue(p, out var list))
                    {
                        list = new List<(OverrideRuleRecord, byte[])>();
                        incomingOwnersByBundledPath[p] = list;
                    }

                    list.Add((rule, data));
                }
            }

            foreach (var (bundledPath, claimants) in incomingOwnersByBundledPath.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                // 1) 检查新批次内部：同一依赖路径是否被多条规则提取出不同字节内容
                var baseline = claimants[0].Bytes;
                var hasInternalDiff = false;
                for (var i = 1; i < claimants.Count; i++)
                {
                    if (!baseline.AsSpan().SequenceEqual(claimants[i].Bytes))
                    {
                        hasInternalDiff = true;
                        break;
                    }
                }

                if (hasInternalDiff)
                {
                    var labels = claimants
                        .Select(c => $"{c.Rule.ConflictPath}({c.Rule.WinnerDisplayName})")
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var (r, _) in claimants)
                    {
                        rejectedIncomingPaths.Add(r.ConflictPath);
                    }

                    depConflictWarnings.Add(
                        $"共享依赖冲突：依赖文件「{bundledPath}」在多条规则（{string.Join(" / ", labels)}）中内容不一致，已跳过该冲突组；请统一胜出方或手动处理。");
                    continue;
                }

                // 2) 检查新规则是否与既有未覆盖规则在共享依赖上内容不一致
                if (oldBytesByPath.TryGetValue(bundledPath, out var existingEntry)
                    && !existingEntry.Bytes.AsSpan().SequenceEqual(baseline))
                {
                    var labels = claimants
                        .Select(c => $"{c.Rule.ConflictPath}({c.Rule.WinnerDisplayName})")
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var (r, _) in claimants)
                    {
                        rejectedIncomingPaths.Add(r.ConflictPath);
                    }

                    depConflictWarnings.Add(
                        $"共享依赖冲突：依赖文件「{bundledPath}」在既有规则「{existingEntry.Owner.ConflictPath}」({existingEntry.Owner.WinnerDisplayName}) 与新规则（{string.Join(" / ", labels)}）中内容不一致，已跳过冲突项；请统一胜出方或手动处理。");
                }
            }

            warnings.AddRange(depConflictWarnings);

            // 组内某一依赖冲突时，不能把用户作为整体选择的模型或材质只装一半。
            var rejectedGroups = rejectedIncomingPaths.Select(path => lastPreviewByPath[path]).ToHashSet();
            foreach (var (path, group) in lastPreviewByPath)
            {
                if (rejectedGroups.Contains(group))
                {
                    rejectedIncomingPaths.Add(path);
                    incomingBytesByRule.Remove(path); // 不可用新内容覆盖待保留的旧规则。
                }
            }

            var survivingIncoming = incomingRules
                .Where(r => !rejectedIncomingPaths.Contains(r.ConflictPath))
                .ToList();

            if (survivingIncoming.Count == 0)
            {
                return new OverrideApplyResult
                {
                    Success = false,
                    Error = depConflictWarnings.Count > 0
                        ? string.Join("；", depConflictWarnings)
                        : "无可安全应用的覆盖规则。",
                    Warnings = warnings,
                };
            }

            // 仅让最终存活的新规则取代对应历史规则（被跳过的冲突规则不误删既有规则）
            var acceptedIncomingSet = survivingIncoming
                .Select(r => r.ConflictPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var preservedOldWarnings = new List<string>();
            var keptOldRules = PreserveRules(existingRules, acceptedIncomingSet, out var fallbackFromExistingPatch, preservedOldWarnings);
            warnings.AddRange(preservedOldWarnings.Except(warnings).ToList());
            var nextRules = new List<OverrideRuleRecord>(keptOldRules.Count + survivingIncoming.Count);
            nextRules.AddRange(keptOldRules);
            nextRules.AddRange(survivingIncoming);

            var finalRules = DeduplicateAndOrderRules(nextRules);
            var mergedFiles = ExtractMergedFiles(finalRules, patchPath, fallbackFromExistingPatch, incomingBytesByRule, reads);
            var kind = File.Exists(patchPath) ? OverrideOperationKind.Update : OverrideOperationKind.Create;
            var (opId, journalPath) = CommitPatchWithLocksHeld(
                installation,
                patchPath,
                kind,
                finalRules,
                mergedFiles,
                requireGameStopped,
                faultInjector: null, reviewedTargets: beforeSelection);

            return new OverrideApplyResult
            {
                Success = true,
                PatchVpkPath = patchPath,
                TotalBundledFiles = mergedFiles.Count,
                ActiveRuleCount = finalRules.Count,
                AppliedPreviewCount = acceptedIncomingSet.Select(path => lastPreviewByPath[path]).Distinct().Count(),
                OperationId = opId,
                JournalPath = journalPath,
                Warnings = warnings,
            };
        }
        catch (Exception ex)
        {
            return new OverrideApplyResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    /// <summary>强制把管理器托管补丁（_00_l4d2mods_override.vpk 与 _01_l4d2mods_vmt_fix.vpk）置顶至 addonlist.txt 首部。</summary>
    public bool PromoteManagedPatchesToTop(GameInstallation installation, out string? error, bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        error = null;
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            error = "L4D2 正在运行，请先退出游戏后再调整加载顺序。";
            return false;
        }

        try
        {
            var reader = new AddonListReader();
            var doc = reader.Read(installation.AddonListPath);
            if (!doc.Exists || doc.Problem is not null)
            {
                error = doc.Problem ?? "缺少 addonlist.txt。";
                return false;
            }

            var topKeys = new[] { PatchFileName, Optimization.SafehousePluginService.VmtFixPatchFileName };
            var reorder = new AddonListEditor().ComputeReorder(doc, topKeys);
            if (!reorder.Changed)
            {
                return true;
            }

            var res = new AddonListApplier(_workDir).Apply(installation, reorder, requireGameStopped);
            if (!res.Success)
            {
                error = res.Error;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 安全移除指定的单条或多条覆盖规则（含历史胜出方 VPK 已退订删除的失效规则）。
    /// 若剩余规则为空则自动执行事务性清除；否则重建补丁并保留其余未受影响规则。
    /// </summary>
    public OverrideApplyResult RemoveRules(
        GameInstallation installation,
        IEnumerable<string> conflictPathsToRemove,
        bool requireGameStopped = true,
        DateTimeOffset? expectedRuleTime = null) =>
        RemoveRulesInternal(installation, conflictPathsToRemove, requireGameStopped, faultInjector: null, expectedRuleTime);

    internal OverrideApplyResult RemoveRulesInternal(
        GameInstallation installation,
        IEnumerable<string> conflictPathsToRemove,
        bool requireGameStopped,
        Action<CommitCheckpoint>? faultInjector,
        DateTimeOffset? expectedRuleTime = null)
    {
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new OverrideApplyResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再修改覆盖补丁。" };
        }

        var targets = new HashSet<string>(
            conflictPathsToRemove
                .SelectMany(SplitConflictPaths)
                .Where(p => !string.IsNullOrWhiteSpace(p)),
            StringComparer.OrdinalIgnoreCase);

        if (targets.Count == 0)
        {
            return new OverrideApplyResult { Success = false, Error = "未指定需要移除的覆盖规则路径。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);

        try
        {
            using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override-remove");
            if (!manifestLock.IsHeld)
            {
                throw new IOException($"另一个补丁操作正在进行（{manifestLock.OwnerInfo}）。");
            }

            using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist", installation.AddonListPath);
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var beforeSelection = ReadOverrideTargets(installation);
            var existingRules = ReadRulesForUpdate(patchPath, beforeSelection.Patch);
            if (expectedRuleTime is { } reviewed)
            {
                // A later import or another window may have replaced a rule at the same path.
                var unchanged = existingRules.Where(rule => rule.CreatedUtc == reviewed)
                    .SelectMany(rule => SplitConflictPaths(rule.ConflictPath))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!targets.IsSubsetOf(unchanged))
                    return new OverrideApplyResult { Success = false, Error = "补丁规则已变化，请刷新后再撤销。" };
            }
            var removedAny = existingRules.Any(rule => SplitConflictPaths(rule.ConflictPath).Any(targets.Contains));
            if (!removedAny)
            {
                return new OverrideApplyResult
                {
                    Success = true,
                    PatchVpkPath = File.Exists(patchPath) ? patchPath : null,
                    ActiveRuleCount = existingRules.Count,
                    Warnings = new[] { "未找到匹配的覆盖规则，无需修改补丁。" },
                };
            }

            var warnings = new List<string>();
            var remainingRules = PreserveRules(existingRules, targets, out var fallbackFromExistingPatch, warnings);
            if (remainingRules.Count == 0)
            {
                var (clearOpId, clearJournalPath) = CommitPatchWithLocksHeld(
                    installation,
                    patchPath,
                    OverrideOperationKind.Clear,
                    Array.Empty<OverrideRuleRecord>(),
                    files: null,
                    requireGameStopped,
                    faultInjector, reviewedTargets: beforeSelection);
                return new OverrideApplyResult
                {
                    Success = true,
                    ActiveRuleCount = 0,
                    TotalBundledFiles = 0,
                    OperationId = clearOpId,
                    JournalPath = clearJournalPath,
                    Warnings = warnings,
                };
            }

            var finalRules = DeduplicateAndOrderRules(remainingRules);
            var mergedFiles = ExtractMergedFiles(finalRules, patchPath, fallbackFromExistingPatch);
            var (opId, journalPath) = CommitPatchWithLocksHeld(
                installation,
                patchPath,
                OverrideOperationKind.Update,
                finalRules,
                mergedFiles,
                requireGameStopped,
                faultInjector,
                keepCurrentSwitch: true, reviewedTargets: beforeSelection);

            return new OverrideApplyResult
            {
                Success = true,
                PatchVpkPath = patchPath,
                TotalBundledFiles = mergedFiles.Count,
                ActiveRuleCount = finalRules.Count,
                OperationId = opId,
                JournalPath = journalPath,
                Warnings = warnings,
            };
        }
        catch (SimulatedCrashException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OverrideApplyResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    /// <summary>一键清除管理器生成的覆盖补丁，100% 还原无补丁状态。</summary>
    public OverrideApplyResult ClearAllOverrides(GameInstallation installation, bool requireGameStopped = true,
        OverrideTargetState? reviewed = null) =>
        ClearAllOverridesInternal(installation, requireGameStopped, faultInjector: null, reviewed);

    internal OverrideApplyResult ClearAllOverridesInternal(
        GameInstallation installation,
        bool requireGameStopped,
        Action<CommitCheckpoint>? faultInjector,
        OverrideTargetState? reviewed = null)
    {
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new OverrideApplyResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再清除补丁。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        try
        {
            using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override");
            if (!manifestLock.IsHeld)
            {
                throw new IOException($"另一个补丁操作正在进行（{manifestLock.OwnerInfo}）。");
            }

            using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist", installation.AddonListPath);
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var targets = ReadOverrideTargets(installation);
            if (reviewed is not null && targets != reviewed)
                throw new IOException("清除确认期间补丁、规则或游戏配置已改变，已保留文件。");
            if (targets.Patch is not null && LoadRules().Count == 0)
                SavePatchCopy(patchPath, LibraryStamp.Read(patchPath) ?? throw new IOException("原补丁已不存在。"));
            var (opId, journalPath) = CommitPatchWithLocksHeld(
                installation,
                patchPath,
                OverrideOperationKind.Clear,
                Array.Empty<OverrideRuleRecord>(),
                files: null,
                requireGameStopped,
                faultInjector, reviewedTargets: targets);

            return new OverrideApplyResult
            {
                Success = true,
                ActiveRuleCount = 0,
                TotalBundledFiles = 0,
                OperationId = opId,
                JournalPath = journalPath,
            };
        }
        catch (SimulatedCrashException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OverrideApplyResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    /// <summary>只读扫描清单中记录的胜出方 VPK 已在磁盘上消失的历史规则。</summary>
    public IReadOnlyList<OverrideRuleRecord> FindRulesWithMissingSource()
    {
        return LoadRules()
            .Where(r => !string.IsNullOrWhiteSpace(r.WinnerVpkPath) && !File.Exists(r.WinnerVpkPath))
            .ToList();
    }

    private List<OverrideRuleRecord> ReadRulesForUpdate(string patchPath, string? patchFingerprint)
    {
        var hasPatch = File.Exists(patchPath);
        var rulesPath = ResolveReadPath(patchFingerprint);
        if (!File.Exists(rulesPath))
        {
            if (hasPatch) throw new IOException("已有同名补丁但缺少规则清单。");
            return [];
        }
        var rules = JsonSerializer.Deserialize<List<OverrideRuleRecord>>(File.ReadAllText(rulesPath), JsonOptions)
            ?? throw new InvalidDataException("无法读取已有补丁清单。");
        if (!hasPatch && rules.Count != 0)
            throw new IOException("补丁文件已丢失，原规则仍在。请先恢复补丁，或确认清除旧规则。");
        if (hasPatch && rules.Count == 0)
            throw new IOException("已有同名补丁但规则清单为空，请先核对该文件。");
        return rules;
    }

    public IReadOnlyList<OverrideRuleRecord> LoadRules()
    {
        try
        {
            var rulesPath = ResolveReadPath();
            if (!File.Exists(rulesPath)) return Array.Empty<OverrideRuleRecord>();
            using var stream = new FileStream(rulesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return JsonSerializer.Deserialize<List<OverrideRuleRecord>>(reader.ReadToEnd(), JsonOptions)
                   ?? (IReadOnlyList<OverrideRuleRecord>)Array.Empty<OverrideRuleRecord>();
        }
        catch
        {
            return Array.Empty<OverrideRuleRecord>();
        }
    }

    private void SaveRulesFromBytes(byte[] manifestBytes, LibraryStamp? expected)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_manifestPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _manifestPath + $".{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                writer.Write(manifestBytes);
                writer.Flush(flushToDisk: true);
            }
            if (LibraryStamp.Read(_manifestPath) != expected) throw new IOException("规则清单被外部改动，已停止写入。");
            File.Move(temp, _manifestPath, overwrite: expected is not null);
            created = false;
        }
        finally { if (created) TryDeleteFile(temp); }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string Short(string? sha) =>
        string.IsNullOrEmpty(sha) ? "-" : sha.Length <= 12 ? sha : sha[..12];
}
