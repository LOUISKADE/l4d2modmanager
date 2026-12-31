using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Infrastructure.Packing;

/// <summary>落地过程里的一个动作。</summary>
public sealed record InstallStep
{
    /// <summary>copy / skip / config / verify。</summary>
    public required string Kind { get; init; }

    public required string Target { get; init; }

    public string? Source { get; init; }

    public bool Success { get; init; }

    public string? Note { get; init; }
}

public sealed record InstallResult
{
    public required bool Success { get; init; }

    public required string Stage { get; init; }

    public string? Error { get; init; }

    public int FilesCopied { get; init; }
    public int ItemsReused { get; init; }
    public IReadOnlyDictionary<string, string> AppliedAddonKeys { get; init; } = new Dictionary<string, string>();

    public long BytesCopied { get; init; }

    public int ConfigChanges { get; init; }

    /// <summary>
    /// 清单里本次没有处理、但不算失败的项目（缺件需下载 / 版本不同 / 超限/无法校验被阻止）。
    /// 调用方应保留这些本地现状，而不是因为存在未决项就回滚已成功导入的其它项目。
    /// </summary>
    public int UnresolvedCount { get; init; }

    public bool RolledBack { get; init; }
    public string? TransactionId { get; init; }
    public string? CleanupWarning { get; init; }

    public string? JournalPath { get; init; }

    public DiskSpaceEstimate? DiskSpaceEstimate { get; init; }

    public required IReadOnlyList<InstallStep> Steps { get; init; }

    public required IReadOnlyList<string> Log { get; init; }
}

/// <summary>
/// 把导入计划落地（规格 7.3 第 6 步）。
///
/// 顺序刻意是「先放文件，再写配置」：
/// 在目标卷暂存并校验文件。提交前核对预览、复用项目和配置，异常时按记录复原。
/// 已由外部修改的文件保留现场，供用户核对。
/// 配置写入复用 <see cref="AddonListApplier"/> 的快照 + 原子替换 + 回滚。
/// </summary>
public sealed class ModPackInstaller
{
    private readonly ModPackImporter _importer = new();
    private readonly AddonListApplier _applier;
    private readonly DiskSpaceEstimator _diskSpaceEstimator;
    internal Action<long>? AfterPayloadWrite { get; init; }

    public ModPackInstaller(string workDirectory)
        : this(workDirectory, diskSpaceProbe: null, safetyMarginBytes: null)
    {
    }

    public ModPackInstaller(string workDirectory, IDiskSpaceProbe? diskSpaceProbe, long? safetyMarginBytes = null)
    {
        _applier = new AddonListApplier(workDirectory);
        _diskSpaceEstimator = new DiskSpaceEstimator(
            diskSpaceProbe,
            safetyMarginBytes ?? DiskSpaceEstimator.DefaultSafetyMarginBytes);
    }

    public InstallResult Install(
        string packPath,
        GameInstallation installation,
        bool commit,
        long maxBytes = 0,
        bool requireGameStopped = true,
        CancellationToken cancellationToken = default,
        string? expectedPackSha256 = null,
        bool installWorkshopAsLocalProxy = false,
        ImportPlan? expectedPlan = null)
    {
        var log = new List<string>();
        var steps = new List<InstallStep>();

        // 落地前先过第一道安全与格式校验；commit=true 时由后续 ExtractAndHashStream 边解压边逐字节校验 SHA-256，
        // 避免对数 GB 联机包重复全量解压 2~3 次（dry-run 预览仍完整校验）。
        var inspection = new ModPackInspector().Inspect(packPath, maxBytes, verifyPayloadStreams: !commit);
        var fatalInspectErrors = inspection.Issues
            .Where(i => i.Severity == "error")
            .ToList();
        if (fatalInspectErrors.Count > 0 || inspection.Manifest is null)
        {
            foreach (var issue in fatalInspectErrors.Where(i => i.Code is "payload-size" or "payload-hash"))
                steps.Add(new InstallStep { Kind = "copy", Target = issue.ItemKey ?? packPath, Success = false, Note = issue.Message });
            return Fail("inspect", string.Join("; ", fatalInspectErrors.Select(i => i.Message)), steps, log);
        }

        if (!string.IsNullOrWhiteSpace(expectedPackSha256)
            && !string.Equals(inspection.PackFileSha256, expectedPackSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("inspect", "联机包文件在预览后发生了变化（SHA-256 不一致），请重新加载并校验后再导入。", steps, log);
        }

        var plan = _importer.BuildPlan(packPath, installation, inspection.Manifest, maxBytes, installWorkshopAsLocalProxy);
        if (plan.Manifest is null)
        {
            return Fail("plan", string.Join("; ", plan.Diagnostics), steps, log);
        }

        if (commit && expectedPlan is not null &&
            (expectedPlan.ConfigSnapshot?.MatchesSnapshot(plan.ConfigSnapshot) != true
                || !string.Equals(plan.GameDataRoot, expectedPlan.GameDataRoot, StringComparison.OrdinalIgnoreCase)
                || !plan.Items.SequenceEqual(expectedPlan.Items)))
            return Fail("plan", "预览后本机配置或匹配结果已变化，请重新加载联机包核对。", steps, log);

        var toImport = plan.Items.Where(i => i.Action == ImportAction.ImportFile).ToList();
        var unresolvedCount = plan.Items.Count(i => i.Action is ImportAction.NeedDownload
            or ImportAction.VersionDiffers
            or ImportAction.Blocked);

        if (toImport.Count == 0)
        {
            log.Add("没有需要复制文件的条目。");
        }

        var isZip = string.Equals(Path.GetExtension(packPath), ".l4d2pack", StringComparison.OrdinalIgnoreCase);
        if (isZip is false && toImport.Count > 0)
        {
            return Fail("plan", "纯清单没有携带文件，无法导入文件。", steps, log);
        }

        // 按条目归集待复制目标与目标配置键（只有全部成员就位后才写入 desired，防止半拆卷/冲突项误写 addonlist.txt）
        var importWorkItems = new List<InstallItemWork>();
        var definitions = plan.Manifest.Items.ToDictionary(item => item.Key, StringComparer.Ordinal);
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        var reusedFiles = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var reused = 0;
        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Items)
        {
            var definition = definitions[item.Key];
            if (item.Action == ImportAction.Reuse && item.LocalPath is not null)
            {
                var key = item.ConfigKey!;
                if (ModPackInspector.IsManagedName(key) || ModPackInspector.IsManagedName(item.LocalPath))
                    return Fail("plan", "不能通过复用联机包成员更改托管配置。", steps, log);
                // A single file may have matched a differently named but identical local copy.
                if (definition.Members.Count > 1)
                {
                    foreach (var member in definition.Members)
                        reusedFiles[ModPackImporter.Destination(installation, definition, member, installWorkshopAsLocalProxy)] = member.Sha256;
                }
                else reusedFiles[item.LocalPath] = item.PackSha256;
                accepted[item.Key] = key;
                reused++;
                desired[key] = item.DesiredEnabled!.Value;
                continue;
            }
            if (item.Action != ImportAction.ImportFile) continue;
            var isWorkshop = definition.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase);
            var useLocalProxy = isWorkshop && installWorkshopAsLocalProxy;
            var rawRoot = (isWorkshop && !useLocalProxy)
                ? installation.WorkshopAddonsRoot
                : installation.AddonsRoot;
            var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
            var memberTargets = new List<(ModPackMember Member, string TargetPath)>(definition.Members.Count);
            foreach (var member in definition.Members)
            {
                var target = ModPackImporter.Destination(installation, definition, member, installWorkshopAsLocalProxy);
                var targetDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(target) ?? string.Empty);
                if (!string.Equals(targetDir, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    return Fail("plan", $"无效的目标文件：{member.Name}", steps, log);
                memberTargets.Add((member, target));
            }

            importWorkItems.Add(new InstallItemWork(item.Key, item.ConfigKey!, item.DesiredEnabled!.Value, memberTargets));
        }

        var allTargets = importWorkItems.SelectMany(w => w.Members).ToList();
        var mayModifyConfig = desired.Count > 0 || importWorkItems.Count > 0;
        var spaceEstimate = EstimateInstallDiskSpace(installation, allTargets, mayModifyConfig);
        log.Add(spaceEstimate.Summary);

        // 不需要复制文件的条目也要留痕：复用、需下载、版本差异、超限
        foreach (var item in plan.Items.Where(i => i.Action != ImportAction.ImportFile))
        {
            steps.Add(new InstallStep
            {
                Kind = "skip",
                Target = item.Key,
                Success = item.Action is ImportAction.Reuse && accepted.ContainsKey(item.Key),
                Note = $"{item.Action}：{item.Reason}",
            });
        }

        // dry-run：只报告会做什么（含多卷磁盘空间估算与不足提醒）
        if (!commit)
        {
            foreach (var (member, target) in allTargets)
            {
                var exists = File.Exists(target);
                steps.Add(new InstallStep
                {
                    Kind = "copy",
                    Target = target,
                    Source = member.Payload,
                    Success = true,
                    Note = exists ? "目标已存在（已存在同内容会被复用；不同内容会被拒绝）" : "将新建",
                });
                log.Add($"将写入 {target}（{member.Bytes / 1024} KB）");
            }

            if (!spaceEstimate.HasSufficientSpace && !string.IsNullOrWhiteSpace(spaceEstimate.InsufficientSpaceMessage))
            {
                log.Add($"警告：{spaceEstimate.InsufficientSpaceMessage}");
            }

            log.Add("本次是预览，没有写任何文件。加 --commit 才真正落地。");

            return new InstallResult
            {
                Success = true,
                Stage = "preview",
                FilesCopied = 0,
                BytesCopied = 0,
                ConfigChanges = 0,
                UnresolvedCount = unresolvedCount,
                DiskSpaceEstimate = spaceEstimate,
                Steps = steps,
                Log = log,
            };
        }

        if (requireGameStopped && !Steam.SteamLocator.IsGameConfirmedStopped())
        {
            return Fail("preflight", "游戏正在运行；先退出再导入。", steps, log, spaceEstimate);
        }

        if (!spaceEstimate.HasSufficientSpace)
        {
            return Fail("preflight", spaceEstimate.InsufficientSpaceMessage ?? "磁盘空间不足，已中止导入。", steps, log, spaceEstimate);
        }

        var stagedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var transaction = new LibraryFileTransaction(installation, _applier.WorkDirectory,
            LibraryOperation.Import, requireGameStopped);
        var reusedHandles = new List<FileStream>();
        var copiedBytes = 0L;

        try
        {
            using var zip = isZip ? ZipFile.OpenRead(packPath) : null;
            var effectiveTotalMax = maxBytes > 0 ? maxBytes : ModPackInspector.DefaultMaxTotalBytes;
            var cumulativeExtractedBytes = 0L;

            foreach (var workItem in importWorkItems)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var itemCreatedFiles = new List<string>();
                var itemCopiedBytes = 0L;
                var itemConflict = false;
                var itemCopyFailed = false;

                foreach (var (member, target) in workItem.Members)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Earlier items in this pack are staged, so File.Exists alone misses a duplicate target.
                    if (stagedFiles.TryGetValue(target, out var stagedDigest) || File.Exists(target))
                    {
                        var existing = stagedDigest ?? ComputeFileSha256(target);
                        if (string.Equals(existing, member.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            steps.Add(new InstallStep
                            {
                                Kind = "skip",
                                Target = target,
                                Success = true,
                                Note = "已存在同内容，复用。",
                            });
                            continue;
                        }

                        steps.Add(new InstallStep
                        {
                            Kind = "skip",
                            Target = target,
                            Success = false,
                            Note = "已存在不同内容的同名文件，拒绝覆盖。请先手动处理。",
                        });
                        itemConflict = true;
                        break;
                    }

                    var entry = member.Payload is null ? null : zip?.GetEntry(member.Payload);
                    if (entry is null)
                    {
                        steps.Add(new InstallStep { Kind = "copy", Target = target, Success = false, Note = "ZIP 里找不到载荷" });
                        itemCopyFailed = true;
                        break;
                    }

                    try
                    {
                        var remainingTotal = Math.Max(0L, effectiveTotalMax - cumulativeExtractedBytes);
                        var memberCap = member.Bytes > 0 ? member.Bytes : remainingTotal;
                        var hardLimit = Math.Min(memberCap, remainingTotal);
                        long written = 0;
                        transaction.StagePayload(target, output =>
                        {
                            var payload = ExtractAndHashStream(entry, output, hardLimit, cancellationToken);
                            written = payload.Bytes;
                            cumulativeExtractedBytes = checked(cumulativeExtractedBytes + written);
                            if (payload.Exceeded || written != member.Bytes)
                                throw new InvalidDataException($"载荷大小不符或超过上限：{written} / {member.Bytes}");
                            if (!string.Equals(payload.Sha256, member.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("载荷摘要不符。");
                        });
                        stagedFiles.Add(target, member.Sha256);
                        itemCreatedFiles.Add(target);
                        itemCopiedBytes += written;

                        steps.Add(new InstallStep
                        {
                            Kind = "copy",
                            Target = target,
                            Source = member.Payload,
                            Success = true,
                            Note = $"暂存 {written / 1024} KB，摘要校验通过",
                        });
                        log.Add($"已暂存 {Path.GetFileName(target)}");
                    }
                    catch (IOException ex) when ((ex.HResult & 0xffff) is 39 or 112)
                    {
                        var reason = $"写入 {Path.GetFileName(target)} 时磁盘空间不足，请检查游戏库和备份所在的磁盘。";
                        steps.Add(new InstallStep { Kind = "copy", Target = target, Success = false, Note = reason });
                        throw new IOException(reason, ex);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        steps.Add(new InstallStep { Kind = "copy", Target = target, Success = false, Note = $"{ex.GetType().Name}: {ex.Message}" });
                        itemCopyFailed = true;
                        break;
                    }
                }

                if (itemConflict || itemCopyFailed)
                {
                    foreach (var partial in itemCreatedFiles)
                    {
                        transaction.DropStaged(partial);
                        stagedFiles.Remove(partial);
                    }
                    if (itemConflict) unresolvedCount++;
                    continue;
                }

                foreach (var (member, target) in workItem.Members)
                    if (!stagedFiles.ContainsKey(target)) reusedFiles[target] = member.Sha256;
                copiedBytes += itemCopiedBytes;
                accepted[workItem.ItemKey] = workItem.ConfigRelKey;
                desired[workItem.ConfigRelKey] = workItem.DesiredEnabled;
            }

            // 未决项（缺件/版本不同/被阻止）在 Steps 里以 skip 保留，不应让已成功复制的文件被整体回滚。
            // 只有真正的复制失败（copy 步骤失败）才使整次导入失败。
            if (steps.Any(step => step.Kind == "copy" && !step.Success))
                throw new InvalidDataException("导入未完成：至少一个文件复制失败，请核对逐项结果。");

            if (desired.Count == 0)
            {
                return new InstallResult
                {
                    Success = true,
                    Stage = "files-placed",
                    ItemsReused = reused,
                    FilesCopied = stagedFiles.Count,
                    BytesCopied = copiedBytes,
                    ConfigChanges = 0,
                    UnresolvedCount = unresolvedCount,
                    DiskSpaceEstimate = spaceEstimate,
                    Steps = steps,
                    Log = log,
                };
            }

            // Extraction can take minutes. Recheck all reused volumes and keep a read
            // handle on each until the configuration commit finishes on Windows.
            foreach (var (target, expected) in reusedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var handle = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 1, options: FileOptions.SequentialScan);
                reusedHandles.Add(handle);
                if (!string.IsNullOrEmpty(expected) &&
                    !string.Equals(Convert.ToHexString(SHA256.HashData(handle)), expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"复用文件在预检后发生变化：{Path.GetFileName(target)}。请重新加载联机包。");
            }
            var current = new AddonListReader().Read(installation.AddonListPath);
            if (!current.Exists || current.Problem is not null) throw new IOException(current.Problem ?? "配置文件缺失。");
            if (plan.ConfigSnapshot?.MatchesSnapshot(current) != true)
                throw new IOException("配置在预检后发生变化，请重新加载联机包。");
            var merge = new AddonListMerger().Compute(null, current, desired);
            if (merge.ChangeCount > plan.PlannedConfigChanges)
                throw new IOException("实际启停变更超出预检范围，请重新核对联机包。");
            var edit = new AddonListEditor().Compute(current, merge.Effective);

            if (edit.Warnings.Count > 0) throw new IOException(string.Join("；", edit.Warnings));
            var applied = transaction.Commit(edit, cancellationToken);
            log.Add($"操作 {transaction.Id} 已提交，共 {stagedFiles.Count} 份文件。");
            if (transaction.CleanupWarning is { } warning) log.Add(warning);

            steps.Add(new InstallStep
            {
                Kind = "config",
                Target = installation.AddonListPath,
                Success = applied.Success,
                Note = applied.Success
                    ? $"写入 {merge.ChangeCount} 项变更（{applied.Stage}）"
                    : applied.Error,
            });

            return new InstallResult
            {
                Success = true,
                Stage = "verified",
                AppliedAddonKeys = accepted,
                TransactionId = transaction.Id,
                CleanupWarning = transaction.CleanupWarning,
                ItemsReused = reused,
                FilesCopied = stagedFiles.Count,
                BytesCopied = copiedBytes,
                ConfigChanges = merge.ChangeCount,
                UnresolvedCount = unresolvedCount,
                JournalPath = applied.JournalPath,
                DiskSpaceEstimate = spaceEstimate,
                Steps = steps,
                Log = log,
            };
        }
        catch (Exception ex)
        {
            return Fail("install", $"{ex.GetType().Name}: {ex.Message}", steps, log, spaceEstimate)
                with { TransactionId = transaction.Id, RolledBack = transaction.WasRolledBack };
        }
        finally
        {
            foreach (var handle in reusedHandles) handle.Dispose();
        }
    }

    /// <summary>复用导入计划的落地方式。预览与提交都按实际缺失的分卷估算，不重复计算文件摘要。</summary>
    public DiskSpaceEstimate EstimateImportPlanSpace(ImportPlan plan, GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(installation);
        if (plan.Manifest is null) return _diskSpaceEstimator.Evaluate([]);

        var definitions = plan.Manifest.Items.ToDictionary(item => item.Key, StringComparer.Ordinal);
        var targets = new List<(ModPackMember, string)>();
        foreach (var item in plan.Items)
        {
            if (item.Action != ImportAction.ImportFile) continue;
            var definition = definitions[item.Key];
            foreach (var member in definition.Members)
                targets.Add((member, ModPackImporter.Destination(installation, definition, member, plan.InstallWorkshopAsLocalProxy)));
        }

        return EstimateInstallDiskSpace(installation, targets, plan.HasEffectiveChanges || plan.ReuseCount > 0);
    }

    private DiskSpaceEstimate EstimateInstallDiskSpace(
        GameInstallation installation,
        IReadOnlyList<(ModPackMember Member, string TargetPath)> targets,
        bool mayModifyConfig)
    {
        var demands = new List<DiskSpaceDemand>();
        long maxSingleStagingBytes = 0;
        string? stagingSamplePath = null;

        foreach (var (member, target) in targets)
        {
            if (member.Bytes <= 0 || File.Exists(target))
            {
                continue;
            }

            demands.Add(new DiskSpaceDemand
            {
                Path = target,
                Role = DiskSpaceRole.Target,
                Bytes = member.Bytes,
                Label = member.Name,
            });

            if (member.Bytes > maxSingleStagingBytes)
            {
                maxSingleStagingBytes = member.Bytes;
                stagingSamplePath = target;
            }
        }

        // 解包暂存：按单文件临时文件替换峰值保留 1 份最小开销（文件移动为同卷原位重命名，避免双倍误报）
        if (stagingSamplePath is not null)
        {
            demands.Add(new DiskSpaceDemand
            {
                Path = stagingSamplePath,
                Role = DiskSpaceRole.Staging,
                Bytes = Math.Min(maxSingleStagingBytes, 64L * 1024),
                Label = "解包临时文件元数据开销",
            });
        }

        if (mayModifyConfig)
        {
            long addonListBytes = 4096;
            try
            {
                if (File.Exists(installation.AddonListPath))
                {
                    addonListBytes = Math.Max(4096, new FileInfo(installation.AddonListPath).Length);
                }
            }
            catch
            {
            }

            var configGrowth = Math.Max(1024L, (long)targets.Count * 96);
            demands.Add(new DiskSpaceDemand
            {
                Path = installation.AddonListPath,
                Role = DiskSpaceRole.Staging,
                Bytes = DiskSpaceEstimator.SaturatingAdd(addonListBytes, configGrowth),
                Label = "addonlist.txt 原子暂存文件",
            });
            demands.Add(new DiskSpaceDemand
            {
                Path = _applier.WorkDirectory,
                Role = DiskSpaceRole.Backup,
                Bytes = DiskSpaceEstimator.SaturatingAdd(addonListBytes, 16L * 1024),
                Label = "addonlist.txt 快照与操作日志备份",
            });
        }

        return _diskSpaceEstimator.Evaluate(demands);
    }

    private sealed record InstallItemWork(
        string ItemKey,
        string ConfigRelKey,
        bool DesiredEnabled,
        IReadOnlyList<(ModPackMember Member, string TargetPath)> Members);

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private (long Bytes, string Sha256, bool Exceeded) ExtractAndHashStream(
        ZipArchiveEntry entry,
        Stream target,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var source = entry.Open();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            total = checked(total + read);
            if (total > maxBytes)
            {
                return (total, string.Empty, true);
            }

            hasher.AppendData(buffer, 0, read);
            target.Write(buffer, 0, read);
            AfterPayloadWrite?.Invoke(total);
        }

        return (total, Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), false);
    }

    private static InstallResult Fail(
        string stage,
        string error,
        List<InstallStep> steps,
        List<string> log,
        DiskSpaceEstimate? diskSpaceEstimate = null)
    {
        log.Add($"失败：{error}");
        return new InstallResult
        {
            Success = false,
            Stage = stage,
            Error = error,
            DiskSpaceEstimate = diskSpaceEstimate,
            Steps = steps,
            Log = log,
        };
    }
}
