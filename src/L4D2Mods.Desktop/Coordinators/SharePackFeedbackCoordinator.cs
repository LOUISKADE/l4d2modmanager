using System.IO;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record ImportPreviewFeedback
{
    public required string SummaryText { get; init; }
    public required string SpaceSummaryText { get; init; }
    public required bool HasInsufficientSpace { get; init; }
    public required string ToastMessage { get; init; }
    public required string ToastSeverity { get; init; }
}

public sealed record ActionFeedback(string Message, string Severity);

/// <summary>
/// Batch D1 联机包导出、导入预览/落地与预下载反馈协调器（零 WPF 依赖，可直接单测）。
/// 职责：
/// - 复用已校验的 <see cref="ImportPlan"/> 与 <see cref="DiskSpaceEstimator"/> 估算导入多卷空间（不重复对大包重算 SHA-256）；
/// - 清晰呈现目标卷 / 暂存卷 / 备份卷空间估算与不足明细；
/// - 诚实标注缺摘要预下载项为「版本未验证」，绝不把结构可读等同于来源内容已验证。
/// </summary>
public static class SharePackFeedbackCoordinator
{
    /// <summary>
    /// 基于已完成比对的 <see cref="ImportPlan"/> 估算落地所需目标卷、暂存卷与备份卷空间。
    /// </summary>
    public static DiskSpaceEstimate EstimateImportPlanSpace(
        ImportPlan plan,
        GameInstallation installation,
        string workDirectory,
        IDiskSpaceProbe? diskSpaceProbe = null,
        long? safetyMarginBytes = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(installation);

        var estimator = new DiskSpaceEstimator(
            diskSpaceProbe,
            safetyMarginBytes ?? DiskSpaceEstimator.DefaultSafetyMarginBytes);

        if (plan.Manifest is null)
        {
            return estimator.Evaluate(Array.Empty<DiskSpaceDemand>());
        }

        var demands = new List<DiskSpaceDemand>();
        var manifestByKey = plan.Manifest.Items.ToDictionary(m => m.Key, StringComparer.Ordinal);
        long maxSingleStagingBytes = 0;
        string? stagingSamplePath = null;
        var targetCount = 0;

        foreach (var item in plan.Items)
        {
            if (item.Action != ImportAction.ImportFile)
            {
                continue;
            }

            if (!manifestByKey.TryGetValue(item.Key, out var def))
            {
                continue;
            }

            var root = def.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase)
                ? installation.WorkshopAddonsRoot
                : installation.AddonsRoot;

            foreach (var member in def.Members)
            {
                var target = Path.GetFullPath(Path.Combine(root, member.Name));
                targetCount++;
                var bytes = Math.Max(0L, member.Bytes);
                demands.Add(new DiskSpaceDemand
                {
                    Path = target,
                    Role = DiskSpaceRole.Target,
                    Bytes = bytes,
                    Label = member.Name,
                });

                if (bytes > maxSingleStagingBytes)
                {
                    maxSingleStagingBytes = bytes;
                    stagingSamplePath = target;
                }
            }
        }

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

        var mayModifyConfig = plan.HasEffectiveChanges || plan.PlannedConfigChanges > 0 || targetCount > 0;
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
                // 保持默认 4 KiB 估算基线
            }

            var configGrowth = Math.Max(1024L, (long)targetCount * 96);
            demands.Add(new DiskSpaceDemand
            {
                Path = installation.AddonListPath,
                Role = DiskSpaceRole.Staging,
                Bytes = SaturatingAdd(addonListBytes, configGrowth),
                Label = "addonlist.txt 原子暂存文件",
            });
            demands.Add(new DiskSpaceDemand
            {
                Path = workDirectory,
                Role = DiskSpaceRole.Backup,
                Bytes = SaturatingAdd(addonListBytes, 16L * 1024),
                Label = "addonlist.txt 快照与操作日志备份",
            });
        }

        return estimator.Evaluate(demands);
    }

    public static ImportPreviewFeedback BuildImportPreviewFeedback(
        ImportPlan plan,
        int missingWorkshopCount,
        DiskSpaceEstimate? spaceEstimate)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var packName = plan.Manifest?.Name ?? "未命名方案";

        var summary =
            $"「{packName}」共 {plan.Items.Count} 项 · " +
            $"计划复制 {plan.ImportCount} / 本地复用 {plan.ReuseCount} / 拟改配置 {plan.PlannedConfigChanges} / 缺工坊 {missingWorkshopCount}" +
            (plan.VersionDiffersCount > 0 ? $" / 版本差异 {plan.VersionDiffersCount}" : string.Empty);

        var hasInsufficientSpace = spaceEstimate is { HasSufficientSpace: false };
        var spaceSummaryText = hasInsufficientSpace
            ? $"空间不足：{spaceEstimate!.InsufficientSpaceMessage ?? spaceEstimate.Summary}"
            : (spaceEstimate?.Summary ?? string.Empty);

        if (hasInsufficientSpace)
        {
            return new ImportPreviewFeedback
            {
                SummaryText = summary,
                SpaceSummaryText = spaceSummaryText,
                HasInsufficientSpace = true,
                ToastMessage = spaceEstimate!.InsufficientSpaceMessage ?? "磁盘空间预计不足，清理空间后再执行导入。",
                ToastSeverity = "warning",
            };
        }

        if (plan.HasEffectiveChanges)
        {
            var toast = plan.ImportCount > 0
                ? $"联机包校验通过！点击右侧按钮即可安装随包 MOD 并应用启停配置（{spaceEstimate?.Summary ?? "空间核验正常"}）。"
                : $"本机已拥有全部所需文件（0 需复制），有 {plan.PlannedConfigChanges} 项启停状态不同，点击按钮即可直接应用方案。";
            return new ImportPreviewFeedback
            {
                SummaryText = summary,
                SpaceSummaryText = spaceSummaryText,
                HasInsufficientSpace = false,
                ToastMessage = toast,
                ToastSeverity = "success",
            };
        }

        if (missingWorkshopCount > 0)
        {
            return new ImportPreviewFeedback
            {
                SummaryText = summary,
                SpaceSummaryText = spaceSummaryText,
                HasInsufficientSpace = false,
                ToastMessage = $"清单校验通过！可直接点「一键云端下载缺失的 {missingWorkshopCount} 个工坊 MOD」。",
                ToastSeverity = "success",
            };
        }

        if (plan.VersionDiffersCount > 0)
        {
            return new ImportPreviewFeedback
            {
                SummaryText = summary,
                SpaceSummaryText = spaceSummaryText,
                HasInsufficientSpace = false,
                ToastMessage = $"存在 {plan.VersionDiffersCount} 项本地版本差异，请先核对后再决定。",
                ToastSeverity = "warning",
            };
        }

        return new ImportPreviewFeedback
        {
            SummaryText = summary + "（本机文件与启停配置已与该方案完全一致）",
            SpaceSummaryText = spaceSummaryText,
            HasInsufficientSpace = false,
            ToastMessage = "本机文件与启停配置已与该方案完全一致，无需重复应用。",
            ToastSeverity = "info",
        };
    }

    public static ActionFeedback BuildExportFeedback(ExportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Success)
        {
            return new ActionFeedback(
                $"导出成功：{result.ItemCount} 个 MOD → {Path.GetFileName(result.OutputPath)}",
                "success");
        }

        if (result.DiskSpaceEstimate is { HasSufficientSpace: false } est)
        {
            return new ActionFeedback(
                est.InsufficientSpaceMessage ?? $"导出失败：{result.Error}",
                "error");
        }

        return new ActionFeedback($"导出失败：{result.Error}", "error");
    }

    public static ActionFeedback BuildCommitImportFeedback(InstallResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Success)
        {
            var msg = result.UnresolvedCount > 0
                ? $"方案已应用：复制 {result.FilesCopied} 个文件，修改 {result.ConfigChanges} 项启停配置；另有 {result.UnresolvedCount} 项未处理（缺件/版本不同/已阻止），已保留本机现状。"
                : $"方案已应用：复制 {result.FilesCopied} 个文件，修改 {result.ConfigChanges} 项启停配置。";
            return new ActionFeedback(msg, result.UnresolvedCount > 0 ? "warning" : "success");
        }

        if (result.DiskSpaceEstimate is { HasSufficientSpace: false } est)
        {
            return new ActionFeedback(
                est.InsufficientSpaceMessage ?? $"导入失败：{result.Error}",
                "error");
        }

        var rollbackSuffix = result.RolledBack ? "（已自动回滚本轮新增文件，未留残缺状态）" : string.Empty;
        return new ActionFeedback($"导入失败：{result.Error}{rollbackSuffix}", "error");
    }

    /// <summary>
    /// 首页/模组库「预下载待同步工坊项」结果文案：
    /// 远端公开接口不提供 SHA-256 时诚实展示「版本未验证」，绝不把 VPK 结构可读误称成来源内容已验证。
    /// </summary>
    public static ActionFeedback BuildPendingPrefetchFeedback(
        int succeeded,
        int unverified,
        IReadOnlyList<string> failedDetails)
    {
        ArgumentNullException.ThrowIfNull(failedDetails);

        var unverifiedNote = unverified > 0
            ? $"（其中 {unverified} 项因缺少可信摘要标记为「版本未验证」，仅通过 VPK 结构检查）"
            : string.Empty;

        if (failedDetails.Count == 0)
        {
            var msg = unverified > 0
                ? $"预下载完成：{succeeded} 个 MOD 已安装{unverifiedNote}，更新保留原启停状态。"
                : $"预下载完成！{succeeded} 个 MOD 已完成校验与安装，更新保留原启停状态。";
            return new ActionFeedback(msg, unverified > 0 ? "info" : "success");
        }

        return new ActionFeedback(
            $"预下载完成 {succeeded} 项{unverifiedNote}，{failedDetails.Count} 项失败：{string.Join("；", failedDetails)}",
            "warning");
    }

    /// <summary>
    /// 联机包缺失工坊 MOD 云端预下载结果文案（同时体现版本未验证、版本差异拒收与空间不足/下载失败明细）。
    /// </summary>
    public static ActionFeedback BuildPackPrefetchFeedback(
        int ok,
        int configApplied,
        int unverified,
        int mismatched,
        int fail,
        IReadOnlyList<string> failedDetails)
    {
        ArgumentNullException.ThrowIfNull(failedDetails);

        var parts = new List<string> { $"下载成功 {ok} 项", $"应用方案启停 {configApplied} 项" };
        if (unverified > 0)
        {
            parts.Add($"其中 {unverified} 项因清单缺摘要标记为「版本未验证」");
        }

        if (mismatched > 0)
        {
            parts.Add($"版本差异拒收 {mismatched} 项（保留现有文件与配置）");
        }

        if (fail > 0)
        {
            parts.Add($"失败 {fail} 项");
        }

        if (failedDetails.Count > 0)
        {
            parts.Add($"详情：{string.Join("；", failedDetails.Take(2))}");
        }

        var severity = (fail == 0 && mismatched == 0)
            ? (unverified > 0 ? "info" : "success")
            : "warning";

        return new ActionFeedback(string.Join(" · ", parts), severity);
    }

    private static long SaturatingAdd(long a, long b)
    {
        if (a <= 0) return Math.Max(0, b);
        if (b <= 0) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }
}
