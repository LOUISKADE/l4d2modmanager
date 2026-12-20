using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Packing;

namespace L4D2Mods.Infrastructure.Verification;

/// <summary>能力状态。刻意从「没证据」开始，而不是从「应该能行」开始。</summary>
public static class CapabilityState
{
    /// <summary>缺少实验记录。</summary>
    public const string NotTested = "not-tested";

    /// <summary>有记录，但观察窗口内没看到预期现象。</summary>
    public const string NotObserved = "not-observed";

    /// <summary>观察到预期现象，但只有一次实验。</summary>
    public const string Verified = "verified";

    /// <summary>做了实验但结论互相矛盾，或证据不全。</summary>
    public const string Inconclusive = "inconclusive";

    /// <summary>只有本地判定，没有通道能力。</summary>
    public const string LocalOnly = "local-only";

    /// <summary>明确不可行（实验证明走不通）。</summary>
    public const string NotFeasible = "not-feasible";
}

public sealed record CapabilityStatus
{
    /// <summary>D / P / R。</summary>
    public required string Code { get; init; }

    public required string Name { get; init; }

    /// <summary>见 <see cref="CapabilityState"/>。</summary>
    public required string State { get; init; }

    /// <summary>证据文件（相对路径）或说明。</summary>
    public required string Evidence { get; init; }

    public string? Detail { get; init; }

    /// <summary>这一项到底能不能在 UI 上给玩家看「可用」。</summary>
    public bool Promotable => State == CapabilityState.Verified;
}

public sealed record MilestoneStatus
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required bool HasReport { get; init; }

    /// <summary>该里程碑里「已实现」与「未做」的要点。</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed record StatusReport
{
    public required string VerificationDirectory { get; init; }

    public required DateTimeOffset GeneratedUtc { get; init; }

    public required IReadOnlyList<CapabilityStatus> Capabilities { get; init; }

    public required IReadOnlyList<MilestoneStatus> Milestones { get; init; }

    public required IReadOnlyList<string> EvidenceFiles { get; init; }

    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// 从 <c>docs/verification</c> 里的证据文件反推能力状态。
///
/// 设计原则：**没有证据就是 unknown，不因为「代码写了」就标可用**。
/// 这是规格第 12 节 `verify-run` 的落地，也是防止把未验证能力说成可用的一道闸门。
/// </summary>
public sealed class StatusReporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly (string Id, string Title)[] MilestoneDefs =
    {
        ("T00", "建项与依赖锁"),
        ("T01", "只读定位与扫描"),
        ("T02", "订阅发现 D / 前置下载 P"),
        ("T03", "客户端复用 R"),
        ("T04", "增量索引"),
        ("T05", "方案与恢复"),
        ("T06", "冲突解释与启动入口"),
        ("T07", "清单与带文件交换"),
        ("T08", "联机策略与差异页"),
        ("T09", "双机、分发与收尾"),
    };

    private string _directory = string.Empty;

    public StatusReport Build(string verificationDirectory)
    {
        _directory = verificationDirectory;
        var warnings = new List<string>();

        if (!Directory.Exists(verificationDirectory))
        {
            warnings.Add($"证据目录不存在：{verificationDirectory}");
            return new StatusReport
            {
                VerificationDirectory = verificationDirectory,
                GeneratedUtc = DateTimeOffset.UtcNow,
                Capabilities = BuildCapabilities(Array.Empty<string>(), warnings),
                Milestones = BuildMilestones(Array.Empty<string>()),
                EvidenceFiles = Array.Empty<string>(),
                Warnings = warnings,
            };
        }

        var files = Directory.GetFiles(verificationDirectory)
            .Select(f => Path.GetFileName(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new StatusReport
        {
            VerificationDirectory = Path.GetFullPath(verificationDirectory),
            GeneratedUtc = DateTimeOffset.UtcNow,
            Capabilities = BuildCapabilities(files, warnings),
            Milestones = BuildMilestones(files),
            EvidenceFiles = files,
            Warnings = warnings,
        };
    }

    private IReadOnlyList<CapabilityStatus> BuildCapabilities(IReadOnlyList<string> files, List<string> warnings)
    {
        return new[]
        {
            BuildDiscovery(files, warnings),
            BuildPrefetch(files, warnings),
            BuildReuse(files, warnings),
        };
    }

    /// <summary>D：只看 dtrial 的结论文件。</summary>
    private CapabilityStatus BuildDiscovery(IReadOnlyList<string> files, List<string> warnings)
    {
        var candidates = files.Where(f => f.StartsWith("dtrial-", StringComparison.OrdinalIgnoreCase)).ToList();

        if (candidates.Count == 0)
        {
            return new CapabilityStatus
            {
                Code = "D",
                Name = "发现订阅",
                State = CapabilityState.NotTested,
                Evidence = "无 dtrial-* 记录",
                Detail = "工具已就绪（probe dtrial），但从未在真实订阅动作下运行过。",
            };
        }

        // 取最新一份的判定（文件名带时间戳，按名字排序即按时间）
        var latest = candidates[^1];
        var verdict = ReadJsonField(latest, "verdict");
        var note = ReadJsonField(latest, "verdictNote");

        var state = verdict switch
        {
            "d-confirmed" => CapabilityState.Verified,
            "d-list-only" => CapabilityState.NotObserved,
            "d-file-only" => CapabilityState.Inconclusive,
            "d-not-observed" => CapabilityState.NotObserved,
            "d-inconclusive" => CapabilityState.Inconclusive,
            _ => CapabilityState.Inconclusive,
        };

        if (state == CapabilityState.Verified)
        {
            warnings.Add($"D 标为 verified，但只有 {candidates.Count} 次实验记录；单次成功不足以声称稳定可用。");
        }

        return new CapabilityStatus
        {
            Code = "D",
            Name = "发现订阅",
            State = state,
            Evidence = latest,
            Detail = note,
        };
    }

    /// <summary>P：只到本地判定，没有任何下载通道。</summary>
    private CapabilityStatus BuildPrefetch(IReadOnlyList<string> files, List<string> warnings)
    {
        var hasPrefetchEvidence = files.Any(f =>
            f.StartsWith("prefetch-", StringComparison.OrdinalIgnoreCase) ||
            f.StartsWith("logfeed-", StringComparison.OrdinalIgnoreCase));

        _ = warnings;

        return new CapabilityStatus
        {
            Code = "P",
            Name = "取得正文",
            State = CapabilityState.LocalOnly,
            Evidence = hasPrefetchEvidence ? "有 logfeed / prefetch 记录" : "无专项记录",
            Detail = "只实现了本地判定（文件是否已在本机）；没有任何下载通道经过验证。",
        };
    }

    /// <summary>R：只看 rtrial 的对照结果。</summary>
    private CapabilityStatus BuildReuse(IReadOnlyList<string> files, List<string> warnings)
    {
        // 基线文件（before）不算证据；需要有结论的对照记录
        var baseline = files.Where(f => f.StartsWith("rtrial-baseline", StringComparison.OrdinalIgnoreCase)).ToList();
        var results = files.Where(f =>
            f.StartsWith("rtrial-", StringComparison.OrdinalIgnoreCase) &&
            !f.StartsWith("rtrial-baseline", StringComparison.OrdinalIgnoreCase)).ToList();

        if (results.Count == 0)
        {
            return new CapabilityStatus
            {
                Code = "R",
                Name = "游戏复用",
                State = CapabilityState.NotTested,
                Evidence = baseline.Count > 0
                    ? $"有基线 {baseline[^1]}，但没有对照结果"
                    : "无 rtrial-* 记录",
                Detail = "工具已就绪（probe rtrial --phase before/after），但从未在真实启动前后对照过。",
            };
        }

        var latest = results[^1];
        var verdict = ReadJsonField(latest, "verdict");

        var state = verdict switch
        {
            "r-reused" => CapabilityState.Verified,
            "r-content-changed" => CapabilityState.Inconclusive,
            "r-rewritten" => CapabilityState.Inconclusive,
            "r-steam-download" => CapabilityState.Inconclusive,
            _ => CapabilityState.Inconclusive,
        };

        if (state == CapabilityState.Verified)
        {
            warnings.Add("R 标为 verified：单次启动对照仍不足以排除「特定条件下会重写」。");
        }

        return new CapabilityStatus
        {
            Code = "R",
            Name = "游戏复用",
            State = state,
            Evidence = latest,
            Detail = verdict,
        };
    }

    private IReadOnlyList<MilestoneStatus> BuildMilestones(IReadOnlyList<string> files)
    {
        var reports = files
            .Where(f => f.EndsWith("-report.md", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var notes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["T00"] = new[] { "解决方案与依赖锁已交付" },
            ["T01"] = new[] { "环境定位与资产扫描已交付" },
            ["T02"] = new[] { "watch / logfeed / dtrial 已交付", "D 未实测" },
            ["T03"] = new[] { "rtrial 已交付", "R 未实测" },
            ["T04"] = new[] { "SQLite 增量索引已交付", "桌面端读库" },
            ["T05"] = new[] { "dry-run + 真写 + 回滚（临时库）", "真机写入未做" },
            ["T06"] = new[] { "冲突引擎已交付", "启动入口与 UI 未做" },
            ["T07"] = new[] { "导出 / 校验 / 规划 / 落地", "真机导入未做" },
            ["T08"] = new[] { "联机分类（不含 host）", "双机验证未做" },
            ["T09"] = new[] { "未开始" },
        };

        return MilestoneDefs.Select(def => new MilestoneStatus
        {
            Id = def.Id,
            Title = def.Title,
            // 一个回执文件可能覆盖多个里程碑（例如 T00-T01-report.md），所以用「包含」而不是「前缀」
            HasReport = reports.Any(r => r.Contains(def.Id, StringComparison.OrdinalIgnoreCase)),
            Notes = notes.TryGetValue(def.Id, out var n) ? n : Array.Empty<string>(),
        }).ToList();
    }

    /// <summary>从 JSON 文件里取一个顶层字符串字段；失败返回 null。</summary>
    private string? ReadJsonField(string fileName, string field)
    {
        try
        {
            var path = Path.IsPathRooted(fileName) ? fileName : Path.Combine(_directory, fileName);

            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Null => null,
                        _ => property.Value.GetRawText(),
                    };
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string Serialize(StatusReport report) => JsonSerializer.Serialize(report, JsonOptions);
}
