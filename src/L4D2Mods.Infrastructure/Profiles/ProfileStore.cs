using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace L4D2Mods.Infrastructure.Profiles;

/// <summary>一个保存下来的 MOD 配装方案（F07）。</summary>
public sealed record ModProfile
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>coop / personal / host。</summary>
    public string Role { get; init; } = "personal";

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>AddonListKey（标准化或原始键）→ 期望启停状态。</summary>
    public IReadOnlyDictionary<string, bool> States { get; init; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public int EnabledCount => States.Values.Count(v => v);

    public int TotalCount => States.Count;
}

/// <summary>
/// F07 方案本地持久化（存放在 %LocalAppData%\L4D2ModManager\profiles.json）。
/// 采用临时文件写入 + 原子替换，与派生索引库 catalog.db 分离，重建索引不丢方案。
/// </summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _filePath;

    public ProfileStore(string? filePath = null)
    {
        _filePath = filePath ?? DefaultFilePath;
    }

    public static string DefaultFilePath =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("profiles.json");

    public L4D2Mods.Infrastructure.Persistence.BackupLoadResult<IReadOnlyList<ModProfile>> LoadAllWithStatus()
    {
        return L4D2Mods.Infrastructure.Persistence.AppDataPaths.LoadJsonWithBackupFallback<IReadOnlyList<ModProfile>>(
            _filePath,
            json =>
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
                var list = JsonSerializer.Deserialize<List<ModProfile>>(json, JsonOptions);
                if (list is null) return null;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                if (list.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id) || !ids.Add(p.Id)
                    || string.IsNullOrWhiteSpace(p.Name) || p.States is null || p.States.Keys.Any(string.IsNullOrWhiteSpace)))
                {
                    return null;
                }

                return list;
            });
    }

    public IReadOnlyList<ModProfile> LoadAll()
    {
        return LoadAllWithStatus().Value ?? Array.Empty<ModProfile>();
    }

    public void SaveAll(IEnumerable<ModProfile> profiles)
    {
        using var writeLock = AcquireLock("profiles-save");
        SaveAllCore(profiles);
    }

    private static readonly TimeSpan LockRetryWindow = TimeSpan.FromMilliseconds(250);

    public ModProfile Upsert(ModProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        using var writeLock = AcquireLock("profiles-upsert");
        var load = LoadAllWithStatus();
        if (load.IsAllCorrupted)
        {
            throw new IOException($"方案主文件与所有备份均已损坏（{load.ErrorMessage}），已拒绝覆盖以保护原数据。");
        }

        var all = (load.Value ?? Array.Empty<ModProfile>()).ToList();
        var index = all.FindIndex(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
        var updated = profile with { UpdatedUtc = DateTimeOffset.UtcNow };
        if (index >= 0)
        {
            all[index] = updated;
        }
        else
        {
            all.Insert(0, updated);
        }

        SaveAllCore(all);
        return updated;
    }

    public bool Delete(string id)
    {
        using var writeLock = AcquireLock("profiles-delete");
        var load = LoadAllWithStatus();
        if (load.IsAllCorrupted)
        {
            throw new IOException($"方案主文件与所有备份均已损坏（{load.ErrorMessage}），已拒绝覆盖以保护原数据。");
        }

        var all = (load.Value ?? Array.Empty<ModProfile>()).ToList();
        var removed = all.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal)) > 0;
        if (removed)
        {
            SaveAllCore(all);
        }

        return removed;
    }

    private void SaveAllCore(IEnumerable<ModProfile> profiles)
    {
        var list = profiles.ToList();
        var json = JsonSerializer.Serialize(list, JsonOptions);
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.AtomicWriteWithBackup(_filePath, json, maxRollingBackups: 5);
    }

    private L4D2Mods.Infrastructure.Indexing.WriteLock AcquireLock(string operation)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var writeLock = L4D2Mods.Infrastructure.Indexing.WriteLock.TryAcquire(_filePath, operation);
            if (writeLock.IsHeld)
            {
                return writeLock;
            }

            var owner = writeLock.OwnerInfo;
            writeLock.Dispose();

            if (sw.Elapsed >= LockRetryWindow)
            {
                throw new IOException($"另一个进程正在修改方案文件（{owner}），请稍后重试。");
            }

            Thread.Sleep(15);
        }
    }
}
