using System.Security.Cryptography;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Vpk;

namespace L4D2Mods.Infrastructure.Prefetch;

/// <summary>
/// 单个工坊条目在本机的实际落地状态。这是 P 实验的只读一侧：
/// 它回答「这个 ID 在本地到底有没有完整文件」，不回答「怎么从网上取得」。
/// </summary>
public sealed record LocalItemState
{
    public required string WorkshopId { get; init; }

    /// <summary>present / missing / corrupt。</summary>
    public required string Status { get; init; }

    public string? PrimaryPath { get; init; }

    public string? PackageShape { get; init; }

    public long? Bytes { get; init; }

    public DateTimeOffset? LastWriteUtc { get; init; }

    /// <summary>全量 SHA-256；文件超过上限或读取失败为 null。</summary>
    public string? Sha256 { get; init; }

    public int? VpkEntryCount { get; init; }

    public string? VpkError { get; init; }

    /// <summary>addonlist.txt 中该条目的启停值；未出现为 null。</summary>
    public bool? Enabled { get; init; }

    public string? AddonListKey { get; init; }

    public IReadOnlyList<string> Members { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// P 实验的本地判定。只读；不联网、不启动 Steam、不调用 SteamCMD。
/// 真正的下载通道必须另行验证并通过能力表标注，这里不会假装成功。
/// </summary>
public sealed class PrefetchInspector
{
    /// <summary>与 AddonWatcher 一致的摘要上限，避免读几百 MB 的包。</summary>
    public const long MaxHashBytes = 128L * 1024 * 1024;

    private readonly IVpkReader _vpkReader;
    private readonly AddonListReader _addonListReader;

    public PrefetchInspector(IVpkReader? vpkReader = null, AddonListReader? addonListReader = null)
    {
        _vpkReader = vpkReader ?? new ValvePakVpkReader();
        _addonListReader = addonListReader ?? new AddonListReader();
    }

    public LocalItemState Inspect(GameInstallation installation, string workshopId)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(workshopId);
        var notes = new List<string>();
        var normalized = workshopId.Trim();

        if (normalized.Length == 0 || !normalized.All(char.IsAsciiDigit))
        {
            return new LocalItemState
            {
                WorkshopId = workshopId,
                Status = "missing",
                Notes = new[] { "工坊 ID 必须是十进制数字字符串。" },
            };
        }

        var workshopRoot = installation.WorkshopAddonsRoot;
        if (!Directory.Exists(workshopRoot))
        {
            return new LocalItemState
            {
                WorkshopId = normalized,
                Status = "missing",
                Notes = new[] { $"工坊目录不存在: {workshopRoot}" },
            };
        }

        // 文件名只用于筛选候选项，数字后缀可能是独立单包。
        var candidates = Directory.EnumerateFiles(workshopRoot, $"{normalized}*.vpk", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
        })
            .Select(p => new FileInfo(p))
            .Where(f => IsExactWorkshopVpkFileName(f.Name, normalized))
            .ToArray();
        var group = ModScanner.GroupFiles(candidates, ModSource.Workshop, installation)
            .Where(g => ModScanner.ResolveWorkshopId(g) == normalized)
            .OrderByDescending(g => g.IndexFile is not null)
            .ThenByDescending(g => g.SingleFile is not null)
            .FirstOrDefault();

        if (group is null)
        {
            return new LocalItemState
            {
                WorkshopId = normalized,
                Status = "missing",
                Notes = new[] { $"本地没有任何 {normalized}*.vpk；需要先由 Steam 订阅下载，或走未验证的 P 通道。" },
            };
        }

        var primary = group.Primary;
        var members = group.Volumes.Select(v => v.File).ToList();
        if (group.HasIndex) members.Add(primary);
        var shape = group.IndexFile is not null ? "SplitVolume" :
            group.SingleFile is not null ? "SingleFile" : "SplitVolumeNoIndex";

        if (!group.HasIndex)
        {
            notes.Add("只找到分卷文件，缺少 _dir.vpk 索引，包不可加载。");
        }

        var addonList = _addonListReader.Read(installation.AddonListPath);
        var relativeKey = Path.GetRelativePath(installation.AddonsRoot, primary.FullName);
        var listed = addonList.Find(relativeKey);

        VpkSummary? summary = null;
        string? problem = null;
        string status = "present";

        if (!group.HasIndex)
        {
            status = "corrupt";
        }
        else
        {
            summary = _vpkReader.Read(primary.FullName);
            if (!summary.Succeeded)
            {
                status = "corrupt";
                problem = summary.Error;
                notes.Add($"VPK 读取失败: {problem}");
            }
            else if (group.MissingVolumeProblem(summary) is { } missing)
            {
                status = "corrupt";
                problem = missing;
                notes.Add(missing);
            }
        }

        string? sha = null;
        if (primary.Length <= MaxHashBytes)
        {
            sha = TryHash(primary, out var hashError);
            if (hashError is not null)
            {
                notes.Add($"摘要计算失败: {hashError}");
            }
        }
        else
        {
            notes.Add($"主文件 {primary.Length / 1024 / 1024} MB 超过摘要上限 {MaxHashBytes / 1024 / 1024} MB，未算全量 SHA-256。");
        }

        if (listed is null)
        {
            notes.Add("addonlist.txt 中没有该条目，游戏可能不会加载它。");
        }

        return new LocalItemState
        {
            WorkshopId = normalized,
            Status = status,
            PrimaryPath = primary.FullName,
            PackageShape = shape,
            Bytes = members.Sum(m => m.Length),
            LastWriteUtc = primary.LastWriteTimeUtc,
            Sha256 = sha,
            VpkEntryCount = summary?.EntryCount,
            VpkError = problem,
            Enabled = listed?.Enabled,
            AddonListKey = listed?.Key,
            Members = members.Select(m => m.Name).ToArray(),
            Notes = notes,
        };
    }

    /// <summary>
    /// 仅检查指定工坊 ID 的候选文件名，不足以证明文件归属。接受 &lt;id&gt;.vpk、&lt;id&gt;_dir.vpk 或 &lt;id&gt;_NNN.vpk（3 位十进制分卷）。
    /// </summary>
    public static bool IsExactWorkshopVpkFileName(string fileName, string canonicalWorkshopId)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(canonicalWorkshopId))
        {
            return false;
        }

        if (fileName.Equals($"{canonicalWorkshopId}.vpk", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals($"{canonicalWorkshopId}_dir.vpk", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // <id>_NNN.vpk => length = id.Length + 1 ('_') + 3 (digits) + 4 (".vpk")
        var expectedLen = canonicalWorkshopId.Length + 8;
        if (fileName.Length != expectedLen
            || !fileName.StartsWith(canonicalWorkshopId, StringComparison.OrdinalIgnoreCase)
            || fileName[canonicalWorkshopId.Length] != '_'
            || !fileName.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var seqStart = canonicalWorkshopId.Length + 1;
        return char.IsAsciiDigit(fileName[seqStart])
               && char.IsAsciiDigit(fileName[seqStart + 1])
               && char.IsAsciiDigit(fileName[seqStart + 2]);
    }

    private static string? TryHash(FileInfo file, out string? error)
    {
        error = null;
        try
        {
            using var stream = File.OpenRead(file.FullName);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}
