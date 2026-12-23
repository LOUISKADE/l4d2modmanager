using System.Text.Json.Serialization;

namespace L4D2Mods.Core.Packing;

/// <summary>
/// 联机包清单，对应规格 7.2 的 v1 交换契约。
/// 纯清单存为 <c>*.l4d2mods.json</c>；带文件时是 ZIP，根目录放 <c>manifest.json</c>。
/// </summary>
public sealed record ModPackManifest
{
    public const string FormatId = "l4d2-modpack";

    public string Format { get; init; } = FormatId;

    public int SchemaVersion { get; init; } = 1;

    public int AppId { get; init; } = 550;

    /// <summary>包的稳定标识。同一包的新修订沿用同一个 packId。</summary>
    public string PackId { get; init; } = Guid.NewGuid().ToString();

    /// <summary>从 1 起。</summary>
    public int Revision { get; init; } = 1;

    public string Name { get; init; } = "未命名";

    public string CreatedUtc { get; init; } = DateTimeOffset.UtcNow.ToString("O");

    /// <summary>coop / personal。</summary>
    public string Purpose { get; init; } = "coop";

    /// <summary>可选：适用模式，例如 coop / versus / survival。</summary>
    public string? Mode { get; init; }

    public IReadOnlyList<ModPackItem> Items { get; init; } = Array.Empty<ModPackItem>();

    /// <summary>v2 扩展：结构化冲突混搭覆盖规则（好友端按需重建 _00_l4d2mods_override.vpk，不再直接打包本机补丁二进制）。</summary>
    public IReadOnlyList<ModPackOverrideRule>? OverrideRules { get; init; }

    /// <summary>v2 扩展：建议的 addonlist.txt 加载顺序（高优先级在前，使用 ModPackItem.Key）。</summary>
    public IReadOnlyList<string>? LoadOrder { get; init; }
}

/// <summary>清单 v2 携带的一条结构化冲突覆盖规则。</summary>
public sealed record ModPackOverrideRule
{
    public required IReadOnlyList<string> ConflictPaths { get; init; }
    public required string WinnerKey { get; init; }
    public string? WinnerTitle { get; init; }
}

/// <summary>清单里的一条 MOD。</summary>
public sealed record ModPackItem
{
    /// <summary>清单内唯一。工坊为 <c>workshop:&lt;id&gt;</c>，本地为 <c>local:&lt;uuid&gt;</c>。</summary>
    public string Key { get; init; } = string.Empty;

    public string? WorkshopId { get; init; }

    /// <summary>workshop / local。</summary>
    public string Source { get; init; } = "local";

    public string Title { get; init; } = string.Empty;

    public bool Enabled { get; init; } = true;

    /// <summary>all / host / personal / review。</summary>
    public string Scope { get; init; } = "review";

    /// <summary>给玩家看的一句话理由。</summary>
    public string? Reason { get; init; }

    /// <summary>author / host / verified / heuristic / unknown。</summary>
    public string Evidence { get; init; } = "unknown";

    /// <summary>known / unknown。未知时不能判为文件一致。</summary>
    public string VersionState { get; init; } = "unknown";

    /// <summary>清单内其它条目的 key。</summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>可选建议顺序，只输出已确认的约束。</summary>
    public IReadOnlyList<string>? PriorityBefore { get; init; }

    public IReadOnlyList<ModPackMember> Members { get; init; } = Array.Empty<ModPackMember>();
}

/// <summary>条目携带的物理文件。</summary>
public sealed record ModPackMember
{
    /// <summary>安全的相对文件名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>vpk / directory / archive。</summary>
    public string Role { get; init; } = "vpk";

    /// <summary>小写十六进制 SHA-256。</summary>
    public string Sha256 { get; init; } = string.Empty;

    public long Bytes { get; init; }

    /// <summary>ZIP 内的载荷路径，例如 <c>payload/&lt;sha256&gt;.vpk</c>。纯清单为 null。</summary>
    public string? Payload { get; init; }
}

/// <summary>校验清单时发现的问题。</summary>
public sealed record ManifestIssue
{
    public required string Severity { get; init; }   // error / warning

    public required string Code { get; init; }

    public required string Message { get; init; }

    public string? ItemKey { get; init; }

    public override string ToString() => $"[{Severity}] {Code}: {Message}";
}

/// <summary>一份清单的检查结果。</summary>
public sealed record ManifestCheckResult
{
    public required bool Ok { get; init; }

    public required ModPackManifest? Manifest { get; init; }

    public required IReadOnlyList<ManifestIssue> Issues { get; init; }

    public int ErrorCount => Issues.Count(i => i.Severity == "error");

    public int WarningCount => Issues.Count(i => i.Severity == "warning");
}
