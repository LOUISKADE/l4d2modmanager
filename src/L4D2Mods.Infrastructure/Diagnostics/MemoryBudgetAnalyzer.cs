using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Diagnostics;

public enum MemoryRiskLevel
{
    Healthy = 0,
    Caution = 1,
    HighRisk = 2,
}

public sealed record HeavyAssetWarning
{
    public required string StableKey { get; init; }
    public required string DisplayName { get; init; }
    public required string EntryPath { get; init; }
    public required long Bytes { get; init; }
    public required string Kind { get; init; } // 4K VTF 贴图 / 高模网格 / 坏包占位
}

public sealed record MemoryBudgetReport
{
    public required MemoryRiskLevel RiskLevel { get; init; }
    public required int EnabledVpkCount { get; init; }
    public required long EnabledTotalBytes { get; init; }
    public required long EnabledTextureBytes { get; init; }
    public required long EnabledModelBytes { get; init; }
    public required int OversizedTextureCount { get; init; }
    public required int BrokenOrPlaceholderCount { get; init; }
    public required IReadOnlyList<string> BrokenModKeys { get; init; }
    public required IReadOnlyList<HeavyAssetWarning> HeavyAssets { get; init; }
    public required string Headline { get; init; }
    public required string Advice { get; init; }
}

/// <summary>
/// 目标 2 配套能力：L4D2 32 位引擎内存预算评估、超大贴图/高模膨胀预警与坏包/占位包识别。
/// 直接复用内存已缓存的 VPK 目录明细，零额外磁盘 I/O。
/// </summary>
public static class MemoryBudgetAnalyzer
{
    public const uint OversizedVtfThresholdBytes = 16U * 1024 * 1024;   // 单张 > 16 MB 的未压缩 4K VTF
    public const uint OversizedModelThresholdBytes = 15U * 1024 * 1024; // 单个 > 15 MB 的超高面数模型

    public static MemoryBudgetReport Analyze(
        IReadOnlyList<CachedMod> mods,
        IReadOnlyDictionary<string, IReadOnlyList<VpkEntryRef>>? entriesByKey,
        IReadOnlyDictionary<string, string>? titleByKey = null)
    {
        ArgumentNullException.ThrowIfNull(mods);
        var enabledCount = 0;
        long totalBytes = 0;
        long textureBytes = 0;
        long modelBytes = 0;
        var oversizedTextures = 0;
        var brokenKeys = new List<string>();
        var heavyAssets = new List<HeavyAssetWarning>();

        foreach (var mod in mods)
        {
            var displayName = titleByKey is not null && titleByKey.TryGetValue(mod.StableKey, out var t) && !string.IsNullOrWhiteSpace(t)
                ? t
                : mod.DisplayName;

            if (mod.Problem is not null || mod.TotalBytes == 0)
            {
                brokenKeys.Add(mod.StableKey);
                heavyAssets.Add(new HeavyAssetWarning
                {
                    StableKey = mod.StableKey,
                    DisplayName = displayName,
                    EntryPath = Path.GetFileName(mod.PrimaryPath ?? mod.StableKey),
                    Bytes = mod.TotalBytes,
                    Kind = ArchiveHeaderSniffer.IsPlainText(mod.Problem) ? "纯文本，无法挂载"
                        : mod.TotalBytes == 0 ? "空文件" : "未能解析为 VPK",
                });
            }

            if (mod.Enabled != true || mod.TotalBytes == 0 || ArchiveHeaderSniffer.IsPlainText(mod.Problem)) continue;
            enabledCount++;
            totalBytes += mod.TotalBytes;

            if (entriesByKey is null || !entriesByKey.TryGetValue(mod.StableKey, out var entries)) continue;

            foreach (var e in entries)
            {
                var lower = e.Path.ToLowerInvariant();
                if (lower.EndsWith(".vtf", StringComparison.Ordinal))
                {
                    textureBytes += e.Length;
                    if (e.Length >= OversizedVtfThresholdBytes)
                    {
                        oversizedTextures++;
                        heavyAssets.Add(new HeavyAssetWarning
                        {
                            StableKey = mod.StableKey,
                            DisplayName = displayName,
                            EntryPath = e.Path,
                            Bytes = e.Length,
                            Kind = "超大 VTF 贴图 (>=16 MB)",
                        });
                    }
                }
                else if (lower.EndsWith(".mdl", StringComparison.Ordinal) || lower.EndsWith(".vvd", StringComparison.Ordinal))
                {
                    modelBytes += e.Length;
                    if (e.Length >= OversizedModelThresholdBytes)
                    {
                        heavyAssets.Add(new HeavyAssetWarning
                        {
                            StableKey = mod.StableKey,
                            DisplayName = displayName,
                            EntryPath = e.Path,
                            Bytes = e.Length,
                            Kind = "超高面数模型 (>=15 MB)",
                        });
                    }
                }
            }
        }

        // 综合评估 L4D2 32 位进程内存风险与挂载链压力
        var totalGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
        var texMb = textureBytes / (1024.0 * 1024.0);

        MemoryRiskLevel risk;
        string headline;
        string advice;

        if (totalGb >= 8.0 || texMb >= 2400 || oversizedTextures >= 12 || enabledCount >= 140)
        {
            risk = MemoryRiskLevel.HighRisk;
            headline = $"32 位内存高风险：{enabledCount} 个启用包 · {totalGb:F2} GB（贴图 {texMb:F0} MB，超大 VTF {oversizedTextures} 张）";
            advice = "极易在换图或尸潮时触发 32 位 OOM 闪退！建议开启「VPK 智能合包」减少挂载数、停用部分 4K 贴图/高模，并在游戏视频设置将「页池内存」设为「低」。";
        }
        else if (totalGb >= 4.0 || texMb >= 1200 || oversizedTextures >= 4 || enabledCount >= 65)
        {
            risk = MemoryRiskLevel.Caution;
            headline = $"负载偏高：{enabledCount} 个启用包 · {totalGb:F2} GB（超大贴图 {oversizedTextures} 张，需核对文件 {brokenKeys.Count} 个）";
            advice = enabledCount >= 65
                ? "启用 VPK 数量较多会拖慢主菜单与进图挂载，建议启用「VPK 合包加速」并清理无效占位包。"
                : "整体可运行，若联机换图偶发闪退建议把游戏内「页池内存」调低并清理损坏/占位包。";
        }
        else
        {
            risk = MemoryRiskLevel.Healthy;
            headline = $"健康可控：{enabledCount} 个启用包 · {totalGb:F2} GB（32 位内存压力较低）";
            advice = "当前启用包的估算负载较低。实际占用随场景变化。";
        }
        if (brokenKeys.Count > 0) advice += $" 库内另有 {brokenKeys.Count} 项需核对文件格式。";

        return new MemoryBudgetReport
        {
            RiskLevel = risk,
            EnabledVpkCount = enabledCount,
            EnabledTotalBytes = totalBytes,
            EnabledTextureBytes = textureBytes,
            EnabledModelBytes = modelBytes,
            OversizedTextureCount = oversizedTextures,
            BrokenOrPlaceholderCount = brokenKeys.Count,
            BrokenModKeys = brokenKeys,
            HeavyAssets = heavyAssets.OrderByDescending(a => a.Bytes).Take(12).ToList(),
            Headline = headline,
            Advice = advice,
        };
    }
}
