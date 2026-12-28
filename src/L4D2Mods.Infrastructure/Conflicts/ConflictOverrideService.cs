using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
/// 绝不修改任何原版 Steam 或本地 VPK，随时可一键清除补丁 100% 复原。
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

    // 支持 Valve VMT 合法的有引号与无引号两种写法（实测 1,500+ 工坊 VMT 使用无引号 $basetexture / $bumpmap）
    private static readonly Regex VmtTextureRefRegex = new(
        @"(?:^|\s)""?\$(?:basetexture|basetexture2|bumpmap|bumpmap2|detail|selfillummask|envmapmask|phongexponenttexture|lightwarptexture|iris|corneatexture|envmap)""?\s+""?([^""\s\}]+)""?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex VmtIncludeRefRegex = new(
        @"(?:^|\s)""?include""?\s+""?([^""\s\}]+)""?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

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

    /// <summary>
    /// 按游戏安装实例隔离覆盖规则清单路径，防止多 L4D2 安装目录切换时规则串库。
    /// 若本目录已有专属清单则直接返回；否则若传统全局清单已存在且当前游戏目录已有补丁，兼容沿用或按安装哈希隔离。
    /// </summary>
    public static string ResolveManifestPathForInstallation(GameInstallation installation, string? workRoot = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var root = string.IsNullOrWhiteSpace(workRoot)
            ? L4D2Mods.Infrastructure.Persistence.AppDataPaths.RootDirectory
            : Path.GetFullPath(workRoot);

        var normalized = GameInstallation.NormalizeInstallRoot(installation.InstallRoot).ToLowerInvariant();
        var installHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        var scopedPath = Path.Combine(root, $"override_patch_manifest.{installHash}.json");
        var legacyPath = Path.Combine(root, "override_patch_manifest.json");

        if (File.Exists(scopedPath))
        {
            return scopedPath;
        }

        // 平滑兼容升级：若用户此前已在全局文件存有规则且对应此安装目录的补丁文件存在，直接迁移一份到专属清单
        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        if (File.Exists(legacyPath) && File.Exists(patchPath))
        {
            try
            {
                Directory.CreateDirectory(root);
                File.Copy(legacyPath, scopedPath, overwrite: false);
                return scopedPath;
            }
            catch
            {
                return legacyPath;
            }
        }

        return scopedPath;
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

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

            using var configLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist");
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var existingRules = ReadRulesForUpdate(patchPath);
            var reads = new PatchReads(MaxPatchBytes);
            var selection = VerifyPreview(preview, incomingPaths, reads);
            var incomingBytesByRule = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase);
            var incomingSet = new HashSet<string>(incomingPaths, StringComparer.OrdinalIgnoreCase);
            var nextRules = new List<OverrideRuleRecord>();
            var fallbackFromExistingPatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();

            foreach (var oldRule in existingRules)
            {
                var memberPaths = SplitConflictPaths(oldRule.ConflictPath);
                if (memberPaths.Count == 0) continue;

                var remaining = memberPaths.Where(p => !incomingSet.Contains(p)).ToList();
                if (remaining.Count == 0)
                {
                    // Completely superseded by the new selection.
                    continue;
                }

                if (memberPaths.Count == 1)
                {
                    var singlePath = remaining[0];
                    if (!string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath))
                    {
                        if (File.Exists(oldRule.WinnerVpkPath))
                        {
                            var refreshedDeps = ResolveDependencyPaths(oldRule.WinnerVpkPath, singlePath, ClassifyTier(singlePath), throwOnReadError: true);
                            nextRules.Add(oldRule with { ConflictPath = singlePath, BundledFiles = refreshedDeps });
                        }
                        else if (File.Exists(patchPath) && PatchContainsAllEntries(patchPath, oldRule.BundledFiles))
                        {
                            // G5：历史胜出方已被退订/删除，但现有补丁仍保留其完整提取文件，安全复用并发出可读提醒
                            nextRules.Add(oldRule with { ConflictPath = singlePath });
                            fallbackFromExistingPatch.Add(singlePath);
                            warnings.Add($"历史规则「{singlePath}」（胜出方：{oldRule.WinnerDisplayName}）的原 VPK 已不存在，已从现有补丁复用其文件；可随时单独移除该失效规则。");
                        }
                        else
                        {
                            throw new IOException(
                                $"历史规则「{singlePath}」（胜出方：{oldRule.WinnerDisplayName}）的原 VPK 已不存在（{oldRule.WinnerVpkPath}），且现有补丁缺少其文件；请先单独移除该失效规则或清除补丁后重试。");
                        }
                    }
                    else
                    {
                        nextRules.Add(oldRule with { ConflictPath = singlePath });
                        fallbackFromExistingPatch.Add(singlePath);
                    }
                }
                else if (remaining.Count == memberPaths.Count
                         && (string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) || !File.Exists(oldRule.WinnerVpkPath)))
                {
                    // 未受本次修改影响的旧版分组规则：原 VPK 缺失或未记录时从现有补丁安全复用
                    if (!File.Exists(patchPath) || !PatchContainsAllEntries(patchPath, oldRule.BundledFiles))
                    {
                        throw new IOException(
                            $"旧版分组规则「{oldRule.ConflictPath}」的原 VPK 已不存在且现有补丁缺少其文件，请先单独移除该规则或清除补丁后重试。");
                    }

                    nextRules.Add(oldRule);
                    fallbackFromExistingPatch.Add(oldRule.ConflictPath);
                    if (!string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath))
                    {
                        warnings.Add($"旧版分组规则「{oldRule.ConflictPath}」（胜出方：{oldRule.WinnerDisplayName}）的原 VPK 已不存在，已从现有补丁复用其文件；可随时单独移除该失效规则。");
                    }
                }
                else
                {
                    // Legacy grouped rule (either partial overlap, or no overlap with WinnerVpkPath available):
                    // expand remaining paths into clean per-path rules with recalculated dependencies.
                    if (string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) || !File.Exists(oldRule.WinnerVpkPath))
                    {
                        throw new IOException(
                            $"旧版分组规则「{oldRule.ConflictPath}」缺少可用的胜出方 VPK，无法安全拆分部分重叠的旧规则；已保留原有补丁和规则清单，请先清除旧补丁或补回原 VPK 后重试。");
                    }

                    foreach (var remPath in remaining)
                    {
                        var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, remPath, ClassifyTier(remPath), throwOnReadError: true);
                        nextRules.Add(new OverrideRuleRecord
                        {
                            ConflictPath = remPath,
                            WinnerStableKey = oldRule.WinnerStableKey,
                            WinnerVpkPath = oldRule.WinnerVpkPath,
                            WinnerDisplayName = oldRule.WinnerDisplayName,
                            LoserDisplayNames = oldRule.LoserDisplayNames,
                            BundledFiles = deps,
                            CreatedUtc = oldRule.CreatedUtc,
                        });
                    }
                }
            }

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
                faultInjector);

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

        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

            using var configLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "override-batch-addonlist");
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var existingRules = ReadRulesForUpdate(patchPath);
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
            var candidateOldRules = ExpandPreservedOldRules(existingRules, allIncomingPaths, patchPath, out var candidateFallback, warnings);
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
            var keptOldRules = ExpandPreservedOldRules(existingRules, acceptedIncomingSet, patchPath, out var fallbackFromExistingPatch, preservedOldWarnings);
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
                faultInjector: null);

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
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

            using var configLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist");
            if (!configLock.IsHeld)
            {
                throw new IOException($"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），本次未改动补丁或配置。");
            }

            var existingRules = ReadRulesForUpdate(patchPath);
            if (expectedRuleTime is { } reviewed)
            {
                // A later import or another window may have replaced a rule at the same path.
                var unchanged = existingRules.Where(rule => rule.CreatedUtc == reviewed)
                    .SelectMany(rule => SplitConflictPaths(rule.ConflictPath))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!targets.IsSubsetOf(unchanged))
                    return new OverrideApplyResult { Success = false, Error = "补丁规则已变化，请刷新后再撤销。" };
            }
            var remainingRules = new List<OverrideRuleRecord>();
            var fallbackFromExistingPatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var removedAny = false;

            foreach (var oldRule in existingRules)
            {
                var memberPaths = SplitConflictPaths(oldRule.ConflictPath);
                if (memberPaths.Count == 0)
                {
                    continue;
                }

                var remaining = memberPaths.Where(p => !targets.Contains(p)).ToList();
                if (remaining.Count == 0)
                {
                    removedAny = true;
                    continue;
                }

                if (remaining.Count < memberPaths.Count)
                {
                    removedAny = true;
                    if (string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) || !File.Exists(oldRule.WinnerVpkPath))
                    {
                        throw new IOException(
                            $"旧版分组规则「{oldRule.ConflictPath}」缺少可用的胜出方 VPK，无法仅移除其中部分路径；请移除该整组规则或清除全部补丁。");
                    }

                    foreach (var remPath in remaining)
                    {
                        var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, remPath, ClassifyTier(remPath), throwOnReadError: true);
                        remainingRules.Add(new OverrideRuleRecord
                        {
                            ConflictPath = remPath,
                            WinnerStableKey = oldRule.WinnerStableKey,
                            WinnerVpkPath = oldRule.WinnerVpkPath,
                            WinnerDisplayName = oldRule.WinnerDisplayName,
                            LoserDisplayNames = oldRule.LoserDisplayNames,
                            BundledFiles = deps,
                            CreatedUtc = oldRule.CreatedUtc,
                        });
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) && File.Exists(oldRule.WinnerVpkPath))
                    {
                        if (memberPaths.Count == 1)
                        {
                            var singlePath = memberPaths[0];
                            var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, singlePath, ClassifyTier(singlePath), throwOnReadError: true);
                            remainingRules.Add(oldRule with { ConflictPath = singlePath, BundledFiles = deps });
                        }
                        else
                        {
                            foreach (var remPath in remaining)
                            {
                                var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, remPath, ClassifyTier(remPath), throwOnReadError: true);
                                remainingRules.Add(new OverrideRuleRecord
                                {
                                    ConflictPath = remPath,
                                    WinnerStableKey = oldRule.WinnerStableKey,
                                    WinnerVpkPath = oldRule.WinnerVpkPath,
                                    WinnerDisplayName = oldRule.WinnerDisplayName,
                                    LoserDisplayNames = oldRule.LoserDisplayNames,
                                    BundledFiles = deps,
                                    CreatedUtc = oldRule.CreatedUtc,
                                });
                            }
                        }
                    }
                    else if (File.Exists(patchPath) && PatchContainsAllEntries(patchPath, oldRule.BundledFiles))
                    {
                        remainingRules.Add(oldRule);
                        fallbackFromExistingPatch.Add(oldRule.ConflictPath);
                        if (!string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath))
                        {
                            warnings.Add($"历史规则「{oldRule.ConflictPath}」（胜出方：{oldRule.WinnerDisplayName}）的原 VPK 已不存在，本次已从现有补丁保留其文件。");
                        }
                    }
                    else
                    {
                        throw new IOException($"保留规则「{oldRule.ConflictPath}」缺少可用的源 VPK 与现有补丁条目。");
                    }
                }
            }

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

            if (remainingRules.Count == 0)
            {
                var (clearOpId, clearJournalPath) = CommitPatchWithLocksHeld(
                    installation,
                    patchPath,
                    OverrideOperationKind.Clear,
                    Array.Empty<OverrideRuleRecord>(),
                    files: null,
                    requireGameStopped,
                    faultInjector);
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
                keepCurrentSwitch: true);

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
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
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

            using var configLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist");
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

    /// <summary>
    /// 按父操作日志执行幂等崩溃恢复（重新按规范锁序 Lock 1 → Lock 2 获取锁并实时核验磁盘三文件 SHA-256）。
    /// </summary>
    public OverrideRecoveryResult RecoverJournal(
        GameInstallation installation,
        string journalPath,
        bool requireGameStopped = true) =>
        RecoverJournalInternal(installation, journalPath, requireGameStopped, recoveryFaultInjector: null);

    internal OverrideRecoveryResult RecoverJournalInternal(
        GameInstallation installation,
        string journalPath,
        bool requireGameStopped,
        Action<RecoveryCheckpoint>? recoveryFaultInjector)
    {
        if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedGameRunning,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                Message = "L4D2 正在运行，请先退出游戏后再执行恢复。",
            };
        }

        using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override-recover");
        if (!manifestLock.IsHeld)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedLockHeld,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                LockOwner = manifestLock.OwnerInfo,
                Message = $"另一个进程正在操作覆盖补丁（{manifestLock.OwnerInfo}），请稍后重试。",
            };
        }

        using var configLock = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_workDir), "override-recover-addonlist");
        if (!configLock.IsHeld)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedLockHeld,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                LockOwner = configLock.OwnerInfo,
                Message = $"另一个进程正在写入 addonlist.txt（{configLock.OwnerInfo}），请稍后重试。",
            };
        }

        return RecoverJournalWithLocksHeld(installation, journalPath, recoveryFaultInjector);
    }

    public static OverridePatchJournal? ReadOverrideJournal(string journalPath)
    {
        try
        {
            if (!File.Exists(journalPath))
            {
                return null;
            }

            using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return JsonSerializer.Deserialize<OverridePatchJournal>(reader.ReadToEnd(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private (string OperationId, string JournalPath) CommitPatchWithLocksHeld(
        GameInstallation installation,
        string patchPath,
        OverrideOperationKind kind,
        IReadOnlyList<OverrideRuleRecord> rules,
        Dictionary<string, byte[]>? files,
        bool requireGameStopped,
        Action<CommitCheckpoint>? faultInjector,
        bool keepCurrentSwitch = false,
        LegacyPatchInfo? metadataRepair = null,
        OverrideTargetState? reviewedTargets = null)
    {
        var reader = new AddonListReader();
        var config = reader.Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            throw new IOException(config.Problem ?? "缺少 addonlist.txt，无法登记补丁。");
        }

        var operationId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24];
        Directory.CreateDirectory(OverrideJournalDirectory);
        var artifactsDir = Path.Combine(OverrideJournalDirectory, operationId);
        Directory.CreateDirectory(artifactsDir);

        var journalPath = Path.Combine(OverrideJournalDirectory, $"{operationId}.json");
        var normalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        var log = new List<string>();

        var patchBefore = CaptureFileState(patchPath);
        var manifestBefore = CaptureFileState(_manifestPath);
        var configBefore = CaptureFileState(installation.AddonListPath);
        var originalPatchIdentity = patchBefore.Exists ? LocalStagingService.IdentityOf(patchPath) : null;
        var originalManifestIdentity = manifestBefore.Exists ? LocalStagingService.IdentityOf(_manifestPath) : null;
        if (reviewedTargets is not null && reviewedTargets != ReadOverrideTargets(installation))
            throw new IOException("补丁清除前文件已变化，请刷新后重新核对。");
        if (configBefore.Sha256 != config.Sha256) throw new IOException("配置已有外部改动，请重新核对。");
        if (metadataRepair is not null && (patchBefore.Sha256 != metadataRepair.PatchDigest ||
            manifestBefore.Sha256 != metadataRepair.ManifestDigest || originalPatchIdentity != metadataRepair.PatchIdentity ||
            originalManifestIdentity != metadataRepair.ManifestIdentity))
            throw new IOException("旧版补丁或规则已变动，已停止修复。");

        // 1. 计算配置编辑计划与三文件目标摘要
        AddonEditResult? configEdit = null;
        var configChangePlanned = false;
        var configAfter = configBefore;

        if (!keepCurrentSwitch && (files is not null || config.Find(PatchFileName)?.Enabled == true))
        {
            // 新建覆盖补丁条目时强制置顶插入 addonlist.txt，确保其高于其他本地/工坊 MOD 优先级
            var computed = new AddonListEditor().Compute(
                config,
                new Dictionary<string, bool> { [PatchFileName] = files is not null },
                insertAtTop: files is not null);
            if (computed.Warnings.Count > 0)
            {
                throw new IOException("addonlist.txt 无法安全编辑：" + string.Join("；", computed.Warnings));
            }
            if (files is not null && config.Find(PatchFileName) is not null)
            {
                var enabled = AddonListReader.Parse(config.Path, computed.Bytes);
                var top = new AddonListEditor().ComputeReorder(enabled, [PatchFileName]);
                if (top.Warnings.Count > 0) throw new IOException("无法验证补丁加载顺序。");
                if (top.Changed)
                    computed = top with { BaselineSha256 = config.Sha256, Changes = computed.Changes };
            }

            if (computed.Changed)
            {
                configEdit = computed;
                configChangePlanned = true;
                configAfter = new FileStateDigest
                {
                    Exists = true,
                    Sha256 = computed.NewSha256,
                    Length = computed.Bytes.Length,
                };
            }
        }

        // 2. 在本地暂存补丁与清单并计算目标摘要（此时尚未修改任何目标文件）
        string? patchStagedPath = null;
        FileStateDigest patchAfter;
        if (files is not null)
        {
            Directory.CreateDirectory(installation.AddonsRoot);
            patchStagedPath = Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{operationId}.staged.tmp");
            // Keep metadata out of the rule/preview resource counts. It is generated locally.
            var packageFiles = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase)
            {
                { "addoninfo.txt", OverrideAddonInfo() },
            };
            VpkPatchWriter.WriteVpk1(patchStagedPath, packageFiles);
            var verify = new ValvePakVpkReader().Read(patchStagedPath);
            if (!verify.Succeeded || verify.EntryCount != packageFiles.Count || string.IsNullOrWhiteSpace(verify.AddonInfoRaw))
            {
                TryDeleteFile(patchStagedPath);
                throw new IOException($"补丁校验失败：{verify.Error}");
            }

            patchAfter = CaptureFileState(patchStagedPath);
            log.Add($"已暂存并校验补丁 VPK（{files.Count} 个条目，sha256={Short(patchAfter.Sha256)}）");
        }
        else
        {
            patchAfter = new FileStateDigest { Exists = false };
            log.Add("目标为清除覆盖补丁 VPK。");
        }

        var manifestBytes = metadataRepair is null
            ? new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(rules, JsonOptions))
            : File.ReadAllBytes(_manifestPath);
        var manifestStagedPath = Path.Combine(artifactsDir, "manifest.after.tmp");
        File.WriteAllBytes(manifestStagedPath, manifestBytes);
        var manifestAfter = CaptureFileState(manifestStagedPath);

        // 3. 写前保存受控前镜像备份并校验摘要
        string? patchBackupPath = null;
        if (patchBefore.Exists)
        {
            patchBackupPath = Path.Combine(artifactsDir, "patch.before.bak");
            File.Copy(patchPath, patchBackupPath, overwrite: true);
            if (!CaptureFileState(patchBackupPath).Matches(patchBefore))
            {
                throw new IOException("补丁前镜像备份写后校验不一致，已中止写入。");
            }
        }

        string? manifestBackupPath = null;
        if (manifestBefore.Exists)
        {
            manifestBackupPath = Path.Combine(artifactsDir, "manifest.before.bak");
            File.Copy(_manifestPath, manifestBackupPath, overwrite: true);
            if (!CaptureFileState(manifestBackupPath).Matches(manifestBefore))
            {
                throw new IOException("规则清单前镜像备份写后校验不一致，已中止写入。");
            }
        }

        // 若计划改写 addonlist.txt，在写 Prepared/Staged 父日志前预分配子操作 ID 与子日志路径，
        // 确保即使在 ApplyWithLockHeld 落盘后、父日志推进到 ConfigWritten 前被强杀，重启仍能准确合并父子并安全回滚。
        string? plannedChildOpId = null;
        string? plannedChildJournalPath = null;
        if (configChangePlanned)
        {
            plannedChildOpId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..22];
            plannedChildJournalPath = Path.Combine(_workDir, "journal", $"{plannedChildOpId}.json");
        }

        var journal = new OverridePatchJournal
        {
            SchemaVersion = 1,
            OperationId = operationId,
            Kind = kind,
            NormalizedInstallRoot = normalizedInstallRoot,
            InstallRoot = installation.InstallRoot,
            Stage = OverridePatchStage.Prepared,
            StartedUtc = DateTimeOffset.UtcNow,
            PatchBefore = patchBefore,
            PatchAfter = patchAfter,
            ManifestBefore = manifestBefore,
            ManifestAfter = manifestAfter,
            ConfigBefore = configBefore,
            ConfigAfter = configAfter,
            ConfigChangePlanned = configChangePlanned,
            PatchBackupPath = patchBackupPath,
            PatchStagedPath = patchStagedPath,
            ManifestBackupPath = manifestBackupPath,
            ManifestStagedPath = manifestStagedPath,
            PatchStagedIdentity = patchStagedPath is null ? null : LocalStagingService.IdentityOf(patchStagedPath),
            PatchBackupIdentity = patchBackupPath is null ? null : LocalStagingService.IdentityOf(patchBackupPath),
            ManifestStagedIdentity = LocalStagingService.IdentityOf(manifestStagedPath),
            ManifestBackupIdentity = manifestBackupPath is null ? null : LocalStagingService.IdentityOf(manifestBackupPath),
            ConfigChildOperationId = plannedChildOpId,
            ConfigChildJournalPath = plannedChildJournalPath,
            Log = log.ToArray(),
        };
        WriteOverrideJournalAtomic(journalPath, journal);
        faultInjector?.Invoke(CommitCheckpoint.AfterPreparedJournal);

        journal = journal with
        {
            Stage = OverridePatchStage.Staged,
            Log = log.ToArray(),
        };
        WriteOverrideJournalAtomic(journalPath, journal);
        faultInjector?.Invoke(CommitCheckpoint.AfterArtifactsStaged);

        var applier = new AddonListApplier(_workDir);

        void CheckInputs(bool configApplied)
        {
            if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
                throw new IOException("游戏已启动，已中止补丁写入。");
            if (LibraryStamp.Read(patchPath) != (patchBefore.Exists ? new LibraryStamp(patchBefore.Sha256!, originalPatchIdentity) : null)
                || LibraryStamp.Read(_manifestPath) != (manifestBefore.Exists ? new LibraryStamp(manifestBefore.Sha256!, originalManifestIdentity) : null)
                || !CaptureFileState(installation.AddonListPath).Matches(configApplied ? configAfter : configBefore)
                || patchStagedPath is not null && LibraryStamp.Read(patchStagedPath) != new LibraryStamp(patchAfter.Sha256!, journal.PatchStagedIdentity)
                || LibraryStamp.Read(manifestStagedPath) != new LibraryStamp(manifestAfter.Sha256!, journal.ManifestStagedIdentity))
                throw new IOException("补丁、清单或暂存文件已有外部改动，停止写入并保留现场。");
        }

        try
        {
            CheckInputs(configApplied: false);

            // 4. 改写 addonlist.txt（如需要）——使用锁已持有的内部路径避免同线程锁重入
            if (configChangePlanned && configEdit is not null)
            {
                var applyRes = applier.ApplyWithLockHeld(
                    installation,
                    configEdit,
                    requireGameStopped,
                    preAllocatedOperationId: plannedChildOpId);
                if (!applyRes.Success)
                {
                    throw new IOException(applyRes.Error ?? "写入 addonlist.txt 失败。");
                }

                if (reader.Read(installation.AddonListPath).Find(PatchFileName)?.Enabled != (files is not null))
                {
                    throw new IOException("无法确认补丁在 addonlist.txt 中的登记状态。");
                }

                faultInjector?.Invoke(CommitCheckpoint.AfterConfigAppliedBeforeParentJournal);

                log.Add($"已更新 addonlist.txt（子操作 {applyRes.OperationId}）");
                journal = journal with
                {
                    Stage = OverridePatchStage.ConfigWritten,
                    ConfigChildOperationId = applyRes.OperationId,
                    ConfigChildJournalPath = applyRes.JournalPath,
                    Log = log.ToArray(),
                };
                WriteOverrideJournalAtomic(journalPath, journal);
                faultInjector?.Invoke(CommitCheckpoint.AfterConfigWritten);
                CheckInputs(configApplied: true);
            }

            // 5. 替换或删除补丁 VPK（前镜像已安全备份在 override-journal\<opId>\patch.before.bak）
            if (files is null)
            {
                if (patchBefore.Exists)
                {
                    File.Delete(patchPath);
                }

                log.Add("已移除补丁 VPK。");
            }
            else
            {
                if (patchBefore.Exists)
                {
                    File.Replace(patchStagedPath!, patchPath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(patchStagedPath!, patchPath);
                }

                log.Add("已原子替换补丁 VPK。");
            }

            journal = journal with
            {
                Stage = OverridePatchStage.PatchApplied,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.AfterPatchReplaced);

            // 6. 原子写入规则清单
            if (requireGameStopped && SteamLocator.IsProcessRunning("left4dead2"))
                throw new IOException("游戏已启动，已停止更新补丁清单。");
            if (!CaptureFileState(patchPath).Matches(patchAfter) ||
                !CaptureFileState(installation.AddonListPath).Matches(configAfter))
                throw new IOException("替换补丁后文件发生外部变化，已停止更新规则。");
            if (metadataRepair is null)
                SaveRulesFromBytes(manifestBytes, manifestBefore.Exists ? new LibraryStamp(manifestBefore.Sha256!, originalManifestIdentity) : null);
            log.Add(metadataRepair is null ? $"已更新规则清单（{rules.Count} 条规则）。" : "已保留原规则清单和启停配置。");
            journal = journal with
            {
                Stage = OverridePatchStage.ManifestWritten,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.AfterManifestWritten);

            // 7. 最终三文件全部落盘 SHA-256 核验通过后，才标记完成并清理备份/暂存
            var finalPatch = CaptureFileState(patchPath);
            var finalManifest = CaptureFileState(_manifestPath);
            var finalConfig = CaptureFileState(installation.AddonListPath);
            if (!finalPatch.Matches(patchAfter) || !finalManifest.Matches(manifestAfter) || !finalConfig.Matches(configAfter))
            {
                throw new IOException("三文件写后一致性核验未通过，正在尝试回滚。");
            }

            log.Add("三文件最终 SHA-256 核验全部通过。");
            journal = journal with
            {
                Stage = OverridePatchStage.Completed,
                FinishedUtc = DateTimeOffset.UtcNow,
                Log = log.ToArray(),
            };
            WriteOverrideJournalAtomic(journalPath, journal);
            faultInjector?.Invoke(CommitCheckpoint.BeforeCleanup);

            CleanupOperationArtifacts(journal, installation);
            return (operationId, journalPath);
        }
        catch (SimulatedCrashException)
        {
            // 模拟进程强杀：跳过 catch/finally，原样留下磁盘半写现场与未收口日志供重启恢复验证
            throw;
        }
        catch (Exception ex)
        {
            var rollback = RecoverJournalWithLocksHeld(installation, journalPath, recoveryFaultInjector: null, preferRollbackOnFailure: true, failureReason: ex.Message);
            if (!rollback.Success)
            {
                throw new IOException($"补丁提交失败（{ex.Message}），自动回滚未完成：{rollback.Message}", ex);
            }

            throw;
        }
    }

    internal enum FileMatchRelation
    {
        MatchesBefore = 0,
        MatchesAfter = 1,
        MatchesBoth = 2,
        ExternalModified = 3,
    }

    internal sealed record OverrideJournalInspection
    {
        public required bool ParseSucceeded { get; init; }
        public OverridePatchJournal? Journal { get; init; }
        public required bool MatchesInstallation { get; init; }
        public required bool PathsConfined { get; init; }
        public string? ConfinementError { get; init; }
        public required bool HasLeftoverArtifacts { get; init; }
        public required bool BackupsVerifiedForRollback { get; init; }
        public string? BackupError { get; init; }
        public FileMatchRelation PatchRelation { get; init; }
        public FileMatchRelation ManifestRelation { get; init; }
        public FileMatchRelation ConfigRelation { get; init; }
        public IReadOnlyList<string> ExternalModifiedFiles { get; init; } = Array.Empty<string>();
    }

    internal OverrideJournalInspection InspectJournalCore(GameInstallation installation, string journalPath)
    {
        var journal = ReadOverrideJournal(journalPath);
        if (journal is null
            || journal.SchemaVersion != 1
            || string.IsNullOrWhiteSpace(journal.OperationId)
            || string.IsNullOrWhiteSpace(journal.NormalizedInstallRoot)
            || journal.PatchBefore is null
            || journal.PatchAfter is null
            || journal.ManifestBefore is null
            || journal.ManifestAfter is null
            || journal.ConfigBefore is null
            || journal.ConfigAfter is null)
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = false,
                MatchesInstallation = true,
                PathsConfined = false,
                ConfinementError = "父操作日志损坏或缺少必需字段。",
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var expectedRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        if (!string.Equals(journal.NormalizedInstallRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = true,
                Journal = journal,
                MatchesInstallation = false,
                PathsConfined = true,
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var confinementError = !string.Equals(Path.GetFullPath(journalPath),
            Path.Combine(OverrideJournalDirectory, journal.OperationId + ".json"), StringComparison.OrdinalIgnoreCase)
            ? "补丁日志与操作编号不匹配。" : ValidateJournalPathConfinement(journal, installation);
        if (confinementError is not null)
        {
            return new OverrideJournalInspection
            {
                ParseSucceeded = true,
                Journal = journal,
                MatchesInstallation = true,
                PathsConfined = false,
                ConfinementError = confinementError,
                HasLeftoverArtifacts = false,
                BackupsVerifiedForRollback = false,
            };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        var patchRel = ClassifyFileRelation(CaptureFileState(patchPath), journal.PatchBefore, journal.PatchAfter);
        var manifestRel = ClassifyFileRelation(CaptureFileState(_manifestPath), journal.ManifestBefore, journal.ManifestAfter);
        var configRel = ClassifyFileRelation(CaptureFileState(installation.AddonListPath), journal.ConfigBefore, journal.ConfigAfter);

        var external = new List<string>();
        if (patchRel == FileMatchRelation.ExternalModified) external.Add(PatchFileName);
        if (manifestRel == FileMatchRelation.ExternalModified) external.Add(Path.GetFileName(_manifestPath));
        if (configRel == FileMatchRelation.ExternalModified) external.Add("addonlist.txt");

        var hasLeftovers = HasConfinedLeftoverArtifacts(journal, installation);
        var backupError = ValidateRollbackBackups(journal, installation, patchRel, manifestRel, configRel);

        return new OverrideJournalInspection
        {
            ParseSucceeded = true,
            Journal = journal,
            MatchesInstallation = true,
            PathsConfined = true,
            HasLeftoverArtifacts = hasLeftovers,
            BackupsVerifiedForRollback = backupError is null,
            BackupError = backupError,
            PatchRelation = patchRel,
            ManifestRelation = manifestRel,
            ConfigRelation = configRel,
            ExternalModifiedFiles = external,
        };
    }

    internal OverrideRecoveryResult RecoverJournalWithLocksHeld(
        GameInstallation installation,
        string journalPath,
        Action<RecoveryCheckpoint>? recoveryFaultInjector,
        bool preferRollbackOnFailure = false,
        string? failureReason = null)
    {
        var log = new List<string>();
        var inspection = InspectJournalCore(installation, journalPath);

        if (!inspection.ParseSucceeded || inspection.Journal is null)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                Message = inspection.ConfinementError ?? "父操作日志无法解析，已保留现场未作改动。",
            };
        }

        var journal = inspection.Journal;
        if (!inspection.MatchesInstallation)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = "日志归属的游戏目录与当前安装不一致，拒绝跨目录操作。",
            };
        }

        if (!inspection.PathsConfined)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = inspection.ConfinementError ?? "日志包含越界路径，已拒绝恢复并保留现场。",
            };
        }

        // 正常终态且无残留临时/备份文件：严格幂等零操作
        if (journal.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack
            && !inspection.HasLeftoverArtifacts)
        {
            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.AlreadyClean,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = "该操作已完成收口，无需额外恢复。",
            };
        }

        // 任一文件被外部修改：拒绝自动覆写，保留现场
        if (inspection.ExternalModifiedFiles.Count > 0)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedExternalModification,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                ExternalModifiedFiles = inspection.ExternalModifiedFiles,
                Message = $"检测到外部改动（{string.Join("、", inspection.ExternalModifiedFiles)}），已停止自动恢复以保留现场。",
            };
        }

        var allAtAfter = IsAtAfter(inspection.PatchRelation)
                         && IsAtAfter(inspection.ManifestRelation)
                         && IsAtAfter(inspection.ConfigRelation);
        var allAtBefore = IsAtBefore(inspection.PatchRelation)
                          && IsAtBefore(inspection.ManifestRelation)
                          && IsAtBefore(inspection.ConfigRelation);

        // 情况 A：三文件均已处于本次写入的目标态（且并非由提交期异常强制回滚）→ 补齐收口 Completed + 清理残留
        if (allAtAfter && !preferRollbackOnFailure && journal.Stage != OverridePatchStage.RolledBack)
        {
            if (journal.ConfigChangePlanned && !string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath))
            {
                new AddonListApplier(_workDir).FinalizeVerifiedWithLockHeld(
                    journal.ConfigChildJournalPath,
                    installation.AddonListPath);
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            if (journal.Stage != OverridePatchStage.Completed)
            {
                log.Add("恢复核验确认三文件已全部匹配目标摘要，已补齐收口为 Completed。");
                WriteOverrideJournalAtomic(journalPath, journal with
                {
                    Stage = OverridePatchStage.Completed,
                    FinishedUtc = journal.FinishedUtc ?? DateTimeOffset.UtcNow,
                    Log = journal.Log.Concat(log).ToArray(),
                });
            }

            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.FinalizedCompleted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "已核验三文件均已完整生效，并清理残留临时文件。",
                Log = log,
            };
        }

        // 情况 B：三文件均仍处于写入前原态 → 仅清理残留并标记 RolledBack
        if (allAtBefore)
        {
            if (journal.ConfigChangePlanned
                && !string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath)
                && File.Exists(journal.ConfigChildJournalPath))
            {
                var child = AddonListApplier.ReadJournal(journal.ConfigChildJournalPath);
                if (child is not null && child.Stage is not (ApplyStage.Verified or ApplyStage.RolledBack))
                {
                    new AddonListApplier(_workDir).RevertWithLockHeld(
                        journal.ConfigChildJournalPath,
                        installation.AddonListPath);
                }
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            if (journal.Stage != OverridePatchStage.RolledBack)
            {
                log.Add("恢复核验确认目标文件均处于写入前原态，已清理残留并标记为已回滚。");
                WriteOverrideJournalAtomic(journalPath, journal with
                {
                    Stage = OverridePatchStage.RolledBack,
                    FinishedUtc = journal.FinishedUtc ?? DateTimeOffset.UtcNow,
                    Error = failureReason ?? journal.Error,
                    Log = journal.Log.Concat(log).ToArray(),
                });
            }

            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.CleanedUpBefore,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "磁盘文件保持在写入前原状态，已清理未完成操作的临时残留。",
                Log = log,
            };
        }

        // 情况 C：混合半写态 → 回滚至 Before 之前，必须先核验全部所需备份完整且哈希吻合
        if (!inspection.BackupsVerifiedForRollback)
        {
            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.BlockedIncompleteOrCorrupted,
                ChangedTargetFiles = false,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = inspection.BackupError ?? "恢复所需的前镜像备份缺失或摘要不符，已保留现场未做部分回滚。",
            };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, PatchFileName);
        var changedAnyTarget = false;

        try
        {
            // 1) 回滚清单（如当前为 After）
            if (inspection.ManifestRelation == FileMatchRelation.MatchesAfter)
            {
                RestoreFileFromBeforeBackup(_manifestPath, journal.ManifestBefore, journal.ManifestBackupPath);
                changedAnyTarget = true;
                log.Add("已按前镜像备份恢复规则清单。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterManifestRestored);
            }

            // 2) 回滚补丁 VPK（如当前为 After）
            if (inspection.PatchRelation == FileMatchRelation.MatchesAfter)
            {
                RestoreFileFromBeforeBackup(patchPath, journal.PatchBefore, journal.PatchBackupPath);
                changedAnyTarget = true;
                log.Add("已按前镜像备份恢复补丁 VPK。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterPatchRestored);
            }

            // 3) 回滚 addonlist.txt（如计划了配置改动且当前为 After）
            if (journal.ConfigChangePlanned && inspection.ConfigRelation == FileMatchRelation.MatchesAfter)
            {
                var applier = new AddonListApplier(_workDir);
                var revertRes = applier.RevertWithLockHeld(journal.ConfigChildJournalPath!, installation.AddonListPath);
                if (!revertRes.Success)
                {
                    throw new IOException($"addonlist.txt 子操作回滚失败：{revertRes.Error}");
                }

                changedAnyTarget = true;
                log.Add($"已通过子操作 {journal.ConfigChildOperationId} 恢复 addonlist.txt。");
                recoveryFaultInjector?.Invoke(RecoveryCheckpoint.AfterConfigRestored);
            }

            // 4) 回滚后再次三文件全量核验 SHA-256
            var verifyPatch = CaptureFileState(patchPath);
            var verifyManifest = CaptureFileState(_manifestPath);
            var verifyConfig = CaptureFileState(installation.AddonListPath);
            if (!verifyPatch.Matches(journal.PatchBefore)
                || !verifyManifest.Matches(journal.ManifestBefore)
                || !verifyConfig.Matches(journal.ConfigBefore))
            {
                throw new IOException("回滚后三文件摘要复核未全部匹配写入前状态。");
            }

            var cleaned = CleanupOperationArtifacts(journal, installation);
            log.Add("三文件已全部恢复到写入前摘要并清理临时备份。");

            WriteOverrideJournalAtomic(journalPath, journal with
            {
                Stage = OverridePatchStage.RolledBack,
                FinishedUtc = DateTimeOffset.UtcNow,
                Error = failureReason ?? journal.Error,
                Log = journal.Log.Concat(log).ToArray(),
            });

            return new OverrideRecoveryResult
            {
                Success = true,
                Action = OverrideRecoveryAction.RolledBackToBefore,
                ChangedTargetFiles = changedAnyTarget,
                CleanedUpArtifacts = cleaned,
                OperationId = journal.OperationId,
                Message = "已将未完成的补丁操作安全回滚到修改前状态，三文件摘要复核一致。",
                Log = log,
            };
        }
        catch (SimulatedCrashException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Add($"回滚异常：{ex.GetType().Name}: {ex.Message}");
            WriteOverrideJournalAtomic(journalPath, journal with
            {
                Stage = OverridePatchStage.Failed,
                Error = ex.Message,
                Log = journal.Log.Concat(log).ToArray(),
            });

            return new OverrideRecoveryResult
            {
                Success = false,
                Action = OverrideRecoveryAction.Failed,
                ChangedTargetFiles = changedAnyTarget,
                CleanedUpArtifacts = false,
                OperationId = journal.OperationId,
                Message = $"恢复执行失败：{ex.Message}",
                Log = log,
            };
        }
    }

    private string? ValidateJournalPathConfinement(OverridePatchJournal journal, GameInstallation installation)
    {
        if (string.IsNullOrWhiteSpace(journal.OperationId) || journal.OperationId.Length > 100
            || !journal.OperationId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            return $"操作 ID 非法或包含路径穿越字符：{journal.OperationId}";
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        if (!AddonListApplier.IsPathWithinDirectory(opArtifactsDir, OverrideJournalDirectory) ||
            Directory.Exists(opArtifactsDir) && File.GetAttributes(opArtifactsDir).HasFlag(FileAttributes.ReparsePoint))
        {
            return $"操作目录越界：{opArtifactsDir}";
        }

        var configJournalDir = Path.Combine(_workDir, "journal");

        if (!string.IsNullOrWhiteSpace(journal.PatchStagedPath))
        {
            if (!AddonListApplier.IsPathWithinDirectory(journal.PatchStagedPath, installation.AddonsRoot))
            {
                return $"暂存补丁路径越界：{journal.PatchStagedPath}";
            }

            var stagedName = Path.GetFileName(journal.PatchStagedPath);
            if (!string.Equals(journal.PatchStagedPath,
                Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{journal.OperationId}.staged.tmp"), StringComparison.OrdinalIgnoreCase))
            {
                return $"暂存补丁文件名不符合受控规范：{stagedName}";
            }
        }

        if (!string.IsNullOrWhiteSpace(journal.PatchBackupPath)
            && !string.Equals(journal.PatchBackupPath, Path.Combine(opArtifactsDir, "patch.before.bak"), StringComparison.OrdinalIgnoreCase))
        {
            return $"补丁备份路径越界：{journal.PatchBackupPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ManifestBackupPath)
            && !string.Equals(journal.ManifestBackupPath, Path.Combine(opArtifactsDir, "manifest.before.bak"), StringComparison.OrdinalIgnoreCase))
        {
            return $"清单备份路径越界：{journal.ManifestBackupPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ManifestStagedPath)
            && !string.Equals(journal.ManifestStagedPath, Path.Combine(opArtifactsDir, "manifest.after.tmp"), StringComparison.OrdinalIgnoreCase))
        {
            return $"暂存清单路径越界：{journal.ManifestStagedPath}";
        }

        if (!string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath))
        {
            if (string.IsNullOrWhiteSpace(journal.ConfigChildOperationId) ||
                !journal.ConfigChildOperationId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
                !string.Equals(journal.ConfigChildJournalPath, Path.Combine(configJournalDir, journal.ConfigChildOperationId + ".json"),
                    StringComparison.OrdinalIgnoreCase))
            {
                return $"配置子日志路径越界：{journal.ConfigChildJournalPath}";
            }
        }

        return null;
    }

    private string? ValidateRollbackBackups(
        OverridePatchJournal journal,
        GameInstallation installation,
        FileMatchRelation patchRel,
        FileMatchRelation manifestRel,
        FileMatchRelation configRel)
    {
        if (manifestRel == FileMatchRelation.MatchesAfter && journal.ManifestBefore.Exists)
        {
            if (string.IsNullOrWhiteSpace(journal.ManifestBackupPath) || !File.Exists(journal.ManifestBackupPath))
            {
                return "规则清单前镜像备份缺失，无法安全回滚。";
            }

            if (!CaptureFileState(journal.ManifestBackupPath).Matches(journal.ManifestBefore))
            {
                return "规则清单前镜像备份摘要校验失败，无法安全回滚。";
            }
        }

        if (patchRel == FileMatchRelation.MatchesAfter && journal.PatchBefore.Exists)
        {
            if (string.IsNullOrWhiteSpace(journal.PatchBackupPath) || !File.Exists(journal.PatchBackupPath))
            {
                return "补丁 VPK 前镜像备份缺失，无法安全回滚。";
            }

            if (!CaptureFileState(journal.PatchBackupPath).Matches(journal.PatchBefore))
            {
                return "补丁 VPK 前镜像备份摘要校验失败，无法安全回滚。";
            }
        }

        if (journal.ConfigChangePlanned && configRel == FileMatchRelation.MatchesAfter)
        {
            if (string.IsNullOrWhiteSpace(journal.ConfigChildJournalPath) || !File.Exists(journal.ConfigChildJournalPath))
            {
                return "配置子操作日志缺失，无法安全回滚 addonlist.txt。";
            }

            var child = AddonListApplier.ReadJournal(journal.ConfigChildJournalPath);
            if (child is null || string.IsNullOrWhiteSpace(child.TargetPath))
            {
                return "配置子操作日志损坏，无法安全回滚 addonlist.txt。";
            }

            if (!string.Equals(
                    GameInstallation.NormalizeInstallRoot(child.TargetPath),
                    GameInstallation.NormalizeInstallRoot(installation.AddonListPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                return "配置子操作日志目标路径与当前安装不匹配。";
            }

            if (child.BeforeExists)
            {
                var snapshotDir = Path.Combine(_workDir, "snapshots");
                if (string.IsNullOrWhiteSpace(child.SnapshotPath)
                    || !AddonListApplier.IsPathWithinDirectory(child.SnapshotPath, snapshotDir)
                    || !File.Exists(child.SnapshotPath))
                {
                    return "addonlist.txt 回滚快照缺失或路径越界，无法安全回滚。";
                }

                var snapSha = CaptureFileState(child.SnapshotPath).Sha256;
                if (!string.Equals(snapSha, child.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return "addonlist.txt 回滚快照摘要校验失败，无法安全回滚。";
                }
            }
        }

        return null;
    }

    private bool HasConfinedLeftoverArtifacts(OverridePatchJournal journal, GameInstallation installation)
    {
        if (!string.IsNullOrWhiteSpace(journal.PatchStagedPath)
            && AddonListApplier.IsPathWithinDirectory(journal.PatchStagedPath, installation.AddonsRoot)
            && File.Exists(journal.PatchStagedPath))
        {
            return true;
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        if (Directory.Exists(opArtifactsDir))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(journal.PatchBackupPath) && File.Exists(journal.PatchBackupPath)) return true;
        if (!string.IsNullOrWhiteSpace(journal.ManifestBackupPath) && File.Exists(journal.ManifestBackupPath)) return true;
        if (!string.IsNullOrWhiteSpace(journal.ManifestStagedPath) && File.Exists(journal.ManifestStagedPath)) return true;

        return false;
    }

    private bool CleanupOperationArtifacts(OverridePatchJournal journal, GameInstallation installation)
    {
        var cleaned = false;
        void RemoveOwned(string? path, string expectedPath, FileStateDigest expected, string? identity)
        {
            // Legacy records may lack identity. Retain those artifacts instead of deleting an
            // external replacement that happens to share the name or a matching digest.
            if (string.IsNullOrEmpty(path) || !string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(identity) || !expected.Exists || expected.Sha256 is not { Length: 64 }) return;
            try
            {
                if (LibraryStamp.Read(path) != new LibraryStamp(expected.Sha256, identity)) return;
                File.Delete(path);
                cleaned = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var opArtifactsDir = Path.Combine(OverrideJournalDirectory, journal.OperationId);
        RemoveOwned(journal.PatchStagedPath,
            Path.Combine(installation.AddonsRoot, $"{StagedPatchPrefix}{journal.OperationId}.staged.tmp"),
            journal.PatchAfter, journal.PatchStagedIdentity);
        try
        {
            if (!Directory.Exists(opArtifactsDir) || File.GetAttributes(opArtifactsDir).HasFlag(FileAttributes.ReparsePoint))
                return cleaned;
            RemoveOwned(journal.PatchBackupPath, Path.Combine(opArtifactsDir, "patch.before.bak"), journal.PatchBefore, journal.PatchBackupIdentity);
            RemoveOwned(journal.ManifestBackupPath, Path.Combine(opArtifactsDir, "manifest.before.bak"), journal.ManifestBefore, journal.ManifestBackupIdentity);
            RemoveOwned(journal.ManifestStagedPath, Path.Combine(opArtifactsDir, "manifest.after.tmp"), journal.ManifestAfter, journal.ManifestStagedIdentity);
            Directory.Delete(opArtifactsDir, recursive: false);
            cleaned = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return cleaned;
    }

    private static void RestoreFileFromBeforeBackup(string targetPath, FileStateDigest expectedBefore, string? backupPath)
    {
        if (!expectedBefore.Exists)
        {
            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
        {
            throw new IOException($"缺少前镜像备份：{backupPath}");
        }

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        var temp = targetPath + $".restore-{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(backupPath, temp, overwrite: false);
            if (!CaptureFileState(temp).Matches(expectedBefore))
            {
                throw new IOException("临时恢复副本摘要校验失败。");
            }

            if (File.Exists(targetPath))
            {
                File.Replace(temp, targetPath, null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, targetPath);
            }
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    internal static FileMatchRelation ClassifyFileRelation(
        FileStateDigest actual,
        FileStateDigest before,
        FileStateDigest after)
    {
        var matchesBefore = actual.Matches(before);
        var matchesAfter = actual.Matches(after);
        if (matchesBefore && matchesAfter) return FileMatchRelation.MatchesBoth;
        if (matchesAfter) return FileMatchRelation.MatchesAfter;
        if (matchesBefore) return FileMatchRelation.MatchesBefore;
        return FileMatchRelation.ExternalModified;
    }

    internal static bool IsAtAfter(FileMatchRelation relation) =>
        relation is FileMatchRelation.MatchesAfter or FileMatchRelation.MatchesBoth;

    internal static bool IsAtBefore(FileMatchRelation relation) =>
        relation is FileMatchRelation.MatchesBefore or FileMatchRelation.MatchesBoth;

    internal static FileStateDigest CaptureFileState(string path)
    {
        if (!File.Exists(path))
        {
            return new FileStateDigest { Exists = false };
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var sha = Convert.ToHexString(SHA256.HashData(stream));
        return new FileStateDigest
        {
            Exists = true,
            Sha256 = sha,
            Length = stream.Length,
        };
    }

    private static void WriteOverrideJournalAtomic(string path, OverridePatchJournal journal)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(journal, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    private static List<OverrideRuleRecord> DeduplicateAndOrderRules(IEnumerable<OverrideRuleRecord> rules)
    {
        var deduped = new Dictionary<string, OverrideRuleRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            deduped[r.ConflictPath] = r;
        }

        return deduped.Values
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.ConflictPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<OverrideRuleRecord> ExpandPreservedOldRules(
        IReadOnlyList<OverrideRuleRecord> existingRules,
        HashSet<string> supersededPaths,
        string patchPath,
        out HashSet<string> fallbackFromExistingPatch,
        List<string> warnings)
    {
        var preserved = new List<OverrideRuleRecord>();
        fallbackFromExistingPatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var oldRule in existingRules)
        {
            var oldPaths = SplitConflictPaths(oldRule.ConflictPath);
            if (oldPaths.Count == 0) continue;
            var remaining = oldPaths.Where(p => !supersededPaths.Contains(p)).ToList();
            if (remaining.Count == 0) continue;

            if (remaining.Count == oldPaths.Count && oldPaths.Count == 1)
            {
                var singlePath = remaining[0];
                if (string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) || !File.Exists(oldRule.WinnerVpkPath))
                {
                    fallbackFromExistingPatch.Add(singlePath);
                    warnings.Add($"历史规则（{oldRule.WinnerDisplayName}）源 VPK 已不存在，已沿用现有补丁副本。");
                    preserved.Add(oldRule with { ConflictPath = singlePath });
                }
                else
                {
                    var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, singlePath, ClassifyTier(singlePath), throwOnReadError: true);
                    preserved.Add(oldRule with { ConflictPath = singlePath, BundledFiles = deps });
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(oldRule.WinnerVpkPath) || !File.Exists(oldRule.WinnerVpkPath))
                {
                    if (remaining.Count != oldPaths.Count)
                    {
                        throw new IOException($"旧版分组规则「{oldRule.ConflictPath}」缺少可用的胜出方 VPK，无法安全拆分。请补回原 VPK 后重试。");
                    }

                    var remKey = string.Join("|", remaining);
                    fallbackFromExistingPatch.Add(remKey);
                    preserved.Add(oldRule with { ConflictPath = remKey });
                    continue;
                }

                foreach (var remPath in remaining)
                {
                    var deps = ResolveDependencyPaths(oldRule.WinnerVpkPath, remPath, ClassifyTier(remPath), throwOnReadError: true);
                    preserved.Add(new OverrideRuleRecord
                    {
                        ConflictPath = remPath,
                        WinnerStableKey = oldRule.WinnerStableKey,
                        WinnerVpkPath = oldRule.WinnerVpkPath,
                        WinnerDisplayName = oldRule.WinnerDisplayName,
                        LoserDisplayNames = oldRule.LoserDisplayNames,
                        BundledFiles = deps,
                        CreatedUtc = oldRule.CreatedUtc,
                    });
                }
            }
        }

        return preserved;
    }

    private static Dictionary<string, byte[]> ExtractRuleBytes(
        OverrideRuleRecord rule,
        string patchPath,
        HashSet<string>? fallbackFromExistingPatch,
        PatchReads reads)
    {
        var usePatchFallback = (fallbackFromExistingPatch is not null && fallbackFromExistingPatch.Contains(rule.ConflictPath))
                               || string.IsNullOrWhiteSpace(rule.WinnerVpkPath);
        var source = usePatchFallback ? patchPath : rule.WinnerVpkPath!;
        if (!File.Exists(source))
        {
            throw new IOException($"找不到规则所需的源 VPK：{source}");
        }

        if (rule.BundledFiles.Any(path => ClassifyTier(path) == OverrideTier.BlockedLogic))
        {
            throw new InvalidDataException($"历史规则包含禁止覆盖的资源，请先移除该规则：{rule.ConflictPath}");
        }

        var ruleFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var expectedDistinctCount = rule.BundledFiles
            .Select(NormalizeEntryPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (ExtractEntries(source, rule.BundledFiles, ruleFiles, reads) != expectedDistinctCount)
        {
            throw new IOException($"无法提取规则的全部文件：{rule.ConflictPath}");
        }

        return ruleFiles;
    }

    private Dictionary<string, byte[]> ExtractMergedFiles(
        IReadOnlyList<OverrideRuleRecord> finalRules,
        string patchPath,
        HashSet<string> fallbackFromExistingPatch,
        Dictionary<string, Dictionary<string, byte[]>>? verifiedIncoming = null,
        PatchReads? reads = null)
    {
        reads ??= new PatchReads(MaxPatchBytes);
        var mergedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var ownerByPath = new Dictionary<string, OverrideRuleRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in finalRules)
        {
            // 只合并刚才核对过的字节，避免校验完成后重新打开已被替换的来源。
            var ruleFiles = verifiedIncoming?.GetValueOrDefault(rule.ConflictPath)
                ?? ExtractRuleBytes(rule, patchPath, fallbackFromExistingPatch, reads);
            foreach (var (entryPath, data) in ruleFiles)
            {
                if (mergedFiles.TryGetValue(entryPath, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(data))
                    {
                        var prevOwner = ownerByPath[entryPath];
                        throw new InvalidOperationException(
                            $"共享依赖冲突：依赖文件「{entryPath}」在规则「{prevOwner.ConflictPath}」({prevOwner.WinnerDisplayName}) 与「{rule.ConflictPath}」({rule.WinnerDisplayName}) 中内容不一致，无法同时混盖；请统一胜出方或手动处理。");
                    }

                    continue;
                }

                mergedFiles[entryPath] = data;
                ownerByPath[entryPath] = rule;
            }
        }

        return mergedFiles;
    }

    private static bool PatchContainsAllEntries(string vpkPath, IReadOnlyList<string> expectedPaths)
    {
        var needed = expectedPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeEntryPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (needed.Count == 0)
        {
            return true;
        }

        try
        {
            using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
            if (pkg.Entries is null)
            {
                return false;
            }

            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, entries) in pkg.Entries)
            {
                foreach (var entry in entries)
                {
                    var p = (entry.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                    if (needed.Contains(p))
                    {
                        present.Add(p);
                    }
                }
            }

            return present.Count == needed.Count;
        }
        catch
        {
            return false;
        }
    }

    private List<OverrideRuleRecord> ReadRulesForUpdate(string patchPath)
    {
        if (!File.Exists(patchPath)) return new();
        if (!File.Exists(_manifestPath)) throw new IOException("已有同名补丁但缺少规则清单。");
        return JsonSerializer.Deserialize<List<OverrideRuleRecord>>(File.ReadAllText(_manifestPath), JsonOptions)
            ?? throw new InvalidDataException("无法读取已有补丁清单。");
    }

    public IReadOnlyList<OverrideRuleRecord> LoadRules()
    {
        if (!File.Exists(_manifestPath)) return Array.Empty<OverrideRuleRecord>();
        try
        {
            using var stream = new FileStream(_manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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

    private static List<string> ExtractNormalizedConflictPaths(OverridePreview preview)
    {
        if (preview.ConflictPaths is { Count: > 0 })
        {
            return preview.ConflictPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(NormalizeEntryPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return SplitConflictPaths(preview.ConflictPath);
    }

    private static List<string> SplitConflictPaths(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeEntryPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeEntryPath(string path) =>
        path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>
    /// 确定性依赖解析：
    /// - 若是 .vmt：解析其中的 $basetexture/$bumpmap 等引用，把同包 .vtf 一并纳入；
    /// - 若是 .vtf：若同路径存在同名 .vmt 也一并纳入；
    /// - 若是模型：把同前缀的 .mdl/.vvd/.dx90.vtx/.dx80.vtx/.sw.vtx/.phy 整套纳入。
    /// </summary>
    internal static IReadOnlyList<string> ResolveDependencyPaths(
        string vpkPath,
        string normalizedTarget,
        OverrideTier tier,
        bool throwOnReadError = false)
    {
        try
        {
            using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
            return ResolveDependencyPaths(pkg, IndexEntries(pkg), normalizedTarget, tier);
        }
        catch when (!throwOnReadError)
        {
            return [normalizedTarget];
        }
    }

    private sealed class PatchReads(long limit)
    {
        // 同路径资源可能属于不同来源。CRC 只用于缩小候选范围，必须完整读取、校验并逐字节比较才可复用。
        private readonly Dictionary<(string Path, uint Crc, long Length), List<byte[]>> _retained = new();
        private long _used;

        public byte[] Read(Package package, PackageEntry entry, string path, bool retain)
        {
            var length = CheckedLength(entry, path);
            var key = (path, entry.CRC32, length);
            _retained.TryGetValue(key, out var candidates);
            if (candidates is null) CheckCapacity(length);

            var data = ReadVerified(package, entry, path, length);
            if (candidates is not null)
            {
                foreach (var prior in candidates)
                {
                    if (data.AsSpan().SequenceEqual(prior)) return prior;
                }
                CheckCapacity(length);
            }

            _used += length;
            if (retain)
            {
                if (candidates is null) _retained.Add(key, [data]);
                else candidates.Add(data);
            }
            return data;
        }

        private void CheckCapacity(long length)
        {
            if (length > limit - _used)
                throw new InvalidDataException($"本次补丁资源超过内存预算（{limit / MiB} MiB）。请减少覆盖规则，或改为只保留一个冲突模组。");
        }

        // .vmt 会在发现依赖时先行解码为文本，限制必须在第一次 ReadEntry 前执行。
        public static byte[] ReadMaterial(Package package, PackageEntry entry, string path) =>
            ReadVerified(package, entry, path, CheckedLength(entry, path));

        private static long CheckedLength(PackageEntry entry, string path)
        {
            var length = (long)entry.Length + (entry.SmallData?.Length ?? 0);
            var maximum = path.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase) ? 4 * MiB : 512 * MiB;
            if (length > maximum)
                throw new InvalidDataException($"资源「{path}」超过单个文件的安全上限（{maximum / MiB} MiB）。请改为只保留一个冲突模组。");
            return length;
        }

        private static byte[] ReadVerified(Package package, PackageEntry entry, string path, long length)
        {
            package.ReadEntry(entry, out var bytes, validateCrc: true);
            if (bytes is null || bytes.LongLength != length)
                throw new InvalidDataException($"未能完整读取资源：{path}");
            return bytes;
        }
    }

    private sealed record Selection(
        Dictionary<string, IReadOnlyList<string>> Dependencies,
        List<string> Files,
        Dictionary<string, byte[]> Contents,
        string Digest)
    {
        public Dictionary<string, byte[]> BytesForRule(string path) =>
            Dependencies[path].ToDictionary(key => key, key => Contents[key], StringComparer.OrdinalIgnoreCase);
    }

    private static Selection VerifyPreview(OverridePreview preview, List<string> paths, PatchReads reads)
    {
        if (preview.SelectionDigest is null || paths.Count == 0
            || paths.Any(p => ClassifyTier(p) == OverrideTier.BlockedLogic)
            || paths.Max(ClassifyTier) != preview.Tier)
        {
            throw new InvalidDataException("该选择与安全预览不一致，请刷新模组库后重新预览。");
        }

        var selection = ReadSelection(preview.WinnerVpkPath, preview.WinnerStableKey, paths, reads, keepBytes: true);
        if (selection.Digest != preview.SelectionDigest)
        {
            throw new InvalidDataException($"「{preview.WinnerDisplayName}」的资源或依赖已变化，请刷新模组库后重新预览。");
        }

        return selection;
    }

    // 每组只打开一次包。仅核对实际将写入的资源，避免时间戳未变的替换或单纯正文损坏被漏掉。
    private static Selection ReadSelection(
        string path, string stableKey, List<string> targets, PatchReads reads, bool keepBytes = false)
    {
        using var guard = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pkg = Package.Open(path, StringComparison.OrdinalIgnoreCase);
        var entries = IndexEntries(pkg);
        var dependencies = targets.ToDictionary(p => p,
            p => ResolveDependencyPaths(pkg, entries, p, ClassifyTier(p)), StringComparer.OrdinalIgnoreCase);
        var files = dependencies.Values.SelectMany(group => group).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();

        var contents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { path, stableKey, dependencies }));
        foreach (var file in files)
        {
            if (ClassifyTier(file) == OverrideTier.BlockedLogic || !entries.TryGetValue(file, out var entry))
            {
                throw new InvalidDataException($"资源丢失或无法安全覆盖，请刷新后重新预览：{file}");
            }

            var bytes = reads.Read(pkg, entry, file, keepBytes);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
            if (keepBytes) contents.Add(file, bytes);
        }

        return new Selection(dependencies, files, contents, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static Dictionary<string, PackageEntry> IndexEntries(Package pkg)
    {
        var entries = new Dictionary<string, PackageEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in (pkg.Entries ?? throw new InvalidDataException("VPK 缺少目录索引")).Values)
        {
            foreach (var entry in group)
            {
                var path = NormalizeEntryPath(entry.GetFullPath() ?? string.Empty);
                if (path.Length > 0 && !entries.TryAdd(path, entry))
                    throw new InvalidDataException($"VPK 中存在同名资源，无法确定使用哪一份：{path}");
            }
        }

        return entries;
    }

    private static IReadOnlyList<string> ResolveDependencyPaths(
        Package pkg,
        Dictionary<string, PackageEntry> allEntries,
        string normalizedTarget,
        OverrideTier tier)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedTarget };
        if (tier == OverrideTier.ModelCaution)
        {
            var stem = StripModelExtensions(normalizedTarget);
            if (stem == normalizedTarget) return [normalizedTarget];
            foreach (var extension in ModelExtensions)
            {
                var path = stem + extension;
                if (allEntries.ContainsKey(path))
                {
                    result.Add(path);
                }
            }
        }
        else if (tier == OverrideTier.SafeCosmetic)
        {
            if (normalizedTarget.EndsWith(".vtf", StringComparison.Ordinal))
            {
                var twinVmt = normalizedTarget[..^4] + ".vmt";
                if (allEntries.ContainsKey(twinVmt)) result.Add(twinVmt);
            }

            var vmtQueue = new Queue<(string Path, int Depth)>();
            var visitedVmts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var vmtPath in result.Where(p => p.EndsWith(".vmt", StringComparison.Ordinal)).ToList())
            {
                if (visitedVmts.Add(vmtPath))
                {
                    vmtQueue.Enqueue((vmtPath, 0));
                }
            }

            while (vmtQueue.Count > 0)
            {
                var (vmtPath, depth) = vmtQueue.Dequeue();
                if (!allEntries.TryGetValue(vmtPath, out var entry)) continue;
                var bytes = PatchReads.ReadMaterial(pkg, entry, vmtPath);
                if (bytes.Length == 0) continue;

                var text = DecodeTextWithBom(bytes);
                foreach (Match m in VmtTextureRefRegex.Matches(text))
                {
                    var rel = m.Groups[1].Value.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                    if (string.IsNullOrEmpty(rel)) continue;
                    if (!rel.StartsWith("materials/", StringComparison.Ordinal))
                    {
                        rel = "materials/" + rel;
                    }

                    if (!rel.EndsWith(".vtf", StringComparison.Ordinal))
                    {
                        rel += ".vtf";
                    }

                    if (allEntries.ContainsKey(rel))
                    {
                        result.Add(rel);
                    }
                }

                if (depth < 4)
                {
                    foreach (Match inc in VmtIncludeRefRegex.Matches(text))
                    {
                        var relInc = inc.Groups[1].Value.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                        if (string.IsNullOrEmpty(relInc)) continue;
                        if (!relInc.StartsWith("materials/", StringComparison.Ordinal))
                        {
                            relInc = "materials/" + relInc;
                        }

                        if (!relInc.EndsWith(".vmt", StringComparison.Ordinal))
                        {
                            relInc += ".vmt";
                        }

                        if (allEntries.ContainsKey(relInc) && visitedVmts.Add(relInc))
                        {
                            result.Add(relInc);
                            vmtQueue.Enqueue((relInc, depth + 1));
                        }
                    }
                }
            }
        }

        return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string DecodeTextWithBom(byte[] bytes)
    {
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    // 先匹配复合扩展名，避免把 weapon.dx90.vtx 误识别成另一个模型 weapon.dx90。
    private static readonly string[] ModelExtensions =
        [".dx90.vtx", ".dx80.vtx", ".sw.vtx", ".vtx", ".mdl", ".vvd", ".phy", ".ani"];

    private static string StripModelExtensions(string path)
    {
        foreach (var suffix in ModelExtensions)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return path[..^suffix.Length];
            }
        }

        return path;
    }

    private static int ExtractEntries(string vpkPath, IReadOnlyList<string> paths, Dictionary<string, byte[]> target, PatchReads reads)
    {
        var wanted = new HashSet<string>(paths.Select(p => p.Replace('\\', '/').TrimStart('/').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var count = 0;

        using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
        foreach (var (_, entries) in pkg.Entries ?? throw new InvalidDataException("VPK 缺少目录索引"))
        {
            foreach (var entry in entries)
            {
                var p = (entry.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                if (!wanted.Contains(p)) continue;

                target[p] = reads.Read(pkg, entry, p, retain: true);
                count++;
            }
        }

        return count;
    }
}
