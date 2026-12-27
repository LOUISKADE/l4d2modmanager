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

            var root = item.ConfigKey is { } key
                ? Path.GetDirectoryName(Path.Combine(installation.AddonsRoot, key))!
                : def.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase)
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
        DiskSpaceEstimate? spaceEstimate,
        bool english = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        string Pick(string zh, string en) => english ? en : zh;
        var missing = plan.NeedDownloadCount;
        var blocked = plan.BlockedCount;
        var different = plan.VersionDiffersCount;
        var unresolved = missing + blocked + different;
        var unverified = plan.Manifest?.Items.Any(i => i.Members.Count == 0 ||
            i.Members.Any(m => string.IsNullOrWhiteSpace(m.Sha256))) == true;
        var summary = Pick(
            $"共 {plan.Items.Count} 项 · 拟修改 {plan.PlannedConfigChanges} 项启停设置",
            $"{plan.Items.Count} items · {plan.PlannedConfigChanges} settings to update");
        if (unresolved > 0)
            summary += Pick($" · 缺件 {missing} / 版本不同 {different} / 已阻止 {blocked}",
                            $" · Missing {missing} / Different {different} / Blocked {blocked}");

        var insufficient = spaceEstimate is { HasSufficientSpace: false };
        var space = insufficient ? $"空间不足：{spaceEstimate!.InsufficientSpaceMessage ?? spaceEstimate.Summary}"
            : spaceEstimate?.Summary ?? string.Empty;
        if (english && spaceEstimate is not null)
        {
            var volumes = spaceEstimate.Volumes.Select(v =>
                $"{v.VolumeRoot} {v.TotalRequiredBytes / 1048576d:F1} MiB required" +
                (v.AvailableFreeBytes is long free ? $", {free / 1048576d:F1} MiB available" : ", free space unknown"));
            space = (insufficient ? "Not enough space. " : "") + string.Join(" · ", volumes);
        }

        ImportPreviewFeedback Feedback(string message, string severity) => new()
        {
            SummaryText = summary, SpaceSummaryText = space,
            HasInsufficientSpace = insufficient, ToastMessage = message, ToastSeverity = severity,
        };

        if (insufficient)
            return Feedback(english ? space : spaceEstimate!.InsufficientSpaceMessage ?? space, "warning");
        if (unresolved > 0)
        {
            var note = Pick($"有 {unresolved} 项无法直接应用，请核对缺件、版本差异和受阻项。",
                $"{unresolved} items need review. Check for missing, different or blocked files.");
            if (missingWorkshopCount > 0)
                note += Pick($"可向工坊请求 {missingWorkshopCount} 项缺件。", $" You can request {missingWorkshopCount} Workshop items.");
            return Feedback(note, "warning");
        }
        if (unverified)
            return Feedback(Pick("部分文件按名称匹配，版本未验证。请核对后再应用。",
                "Some files were matched by name. Verify their versions before applying."), "warning");
        if (plan.HasEffectiveChanges)
            return Feedback(Pick("预检完成。请核对文件和启停变更后再应用。",
                "Preview ready. Check files and settings before applying."), "success");

        return Feedback(Pick("文件与启停设置无变化。", "Files and enabled states are unchanged."), "info");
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
