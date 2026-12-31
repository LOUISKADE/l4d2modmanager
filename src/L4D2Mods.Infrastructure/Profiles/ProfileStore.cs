using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Persistence;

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

    public static string DefaultFilePath => AppDataPaths.FilePath("profiles.json");

    public BackupLoadResult<IReadOnlyList<ModProfile>> LoadAllWithStatus() =>
        AppDataPaths.LoadJsonWithBackupFallback<IReadOnlyList<ModProfile>>(_filePath, ParseProfiles);

    private static List<ModProfile>? ParseProfiles(string json)
    {
        var list = JsonSerializer.Deserialize<List<ModProfile>>(json, JsonOptions);
        return list is not null && AreValidProfiles(list) ? list : null;
    }

    private static bool AreValidProfiles(List<ModProfile> profiles)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return profiles.All(p => p is not null && !string.IsNullOrWhiteSpace(p.Id) && ids.Add(p.Id)
            && !string.IsNullOrWhiteSpace(p.Name) && p.States is not null && !p.States.Keys.Any(string.IsNullOrWhiteSpace));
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
        if (!AreValidProfiles(list)) throw new InvalidDataException("方案数据无效，已保留原文件。");
        var json = JsonSerializer.Serialize(list, JsonOptions);
        AppDataPaths.AtomicWriteWithBackup(_filePath, json, validateExisting: text => ParseProfiles(text) is not null);
    }

    private WriteLock AcquireLock(string operation)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var writeLock = WriteLock.TryAcquire(_filePath, operation);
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
