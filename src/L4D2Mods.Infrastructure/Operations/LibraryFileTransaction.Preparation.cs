using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;

namespace L4D2Mods.Infrastructure.Operations;

/// <summary>
/// The commit plan only exists after all payloads are ready. This small, append-only
/// record covers earlier exits. It never authorizes changing live files or config.
/// A writer holds its file exclusively until a full plan exists or preparation ends.
/// </summary>
internal sealed partial class LibraryFileTransaction
{
    private sealed record PreparationHeader(string Id, string Root, LibraryOperation Kind, DateTimeOffset Started);
    private sealed record StagedEntry(string Key, LibraryStamp? Stamp, string? WritingIdentity = null);
    private string PreparationPath => Path.ChangeExtension(PathOfJournal, ".prepare");
    private FileStream? _preparing;
    private readonly Dictionary<string, LibraryStamp?> _staged = new(StringComparer.OrdinalIgnoreCase);

    private void RecordStaging(string key, LibraryStamp? stamp, string? writingIdentity = null)
    {
        if (_preparing is null)
        {
            Directory.CreateDirectory(JournalDirectory(_work, _game));
            _preparing = new FileStream(PreparationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(_preparing, new PreparationHeader(_id, Root, _kind, DateTimeOffset.UtcNow));
            _preparing.WriteByte((byte)'\n');
        }
        JsonSerializer.Serialize(_preparing, new StagedEntry(key, stamp, writingIdentity));
        _preparing.WriteByte((byte)'\n');
        _preparing.Flush(flushToDisk: writingIdentity is not null);
    }

    private void RemoveSupersededPreparation()
    {
        if (!File.Exists(PreparationPath)) return;
        if (File.GetAttributes(PreparationPath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("暂存记录已被替换。");
        using var stream = new FileStream(PreparationPath, FileMode.Open, FileAccess.Read, FileShare.Delete);
        using var reader = new StreamReader(stream);
        var header = JsonSerializer.Deserialize<PreparationHeader>(reader.ReadLine() ?? "");
        if (header is null || header.Id != _id || header.Root != Root || header.Kind != _kind)
            throw new InvalidDataException("暂存记录与正式计划不符。");
        File.Delete(PreparationPath);
    }

    private void EndPreparation(bool discardRecord)
    {
        var output = Interlocked.Exchange(ref _preparing, null);
        if (output is null) return;
        output.Dispose();
        if (!discardRecord) return;
        try { File.Delete(PreparationPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CleanupWarning = "暂存记录尚未清理，请在插件与诊断中复查。";
        }
    }

    private static void DeleteStagedIfUnchanged(string path, LibraryStamp? expected)
    {
        var actual = LibraryStamp.Read(path);
        if (actual is null) return;
        if (expected != actual) throw new IOException("暂存文件已改变，请先人工核对。");
        File.Delete(path);
    }

    private void DiscardPreparation()
    {
        var discard = true;
        foreach (var pair in _staged)
        {
            try { DeleteStagedIfUnchanged(pair.Key, pair.Value); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { discard = false; }
        }
        EndPreparation(discard);
    }

    private LibraryFileTransaction(GameInstallation game, string work, PreparationHeader header)
        : this(game, work, header.Kind, false)
    {
        _id = header.Id;
        // Inspection must NEVER run the original writer's disposal logic.
        _planned = true;
    }

    private static RecoveryCandidate CheckPreparation(string work, GameInstallation game, string path,
        RecoveryCandidate? approved = null)
    {
        var id = Path.GetFileNameWithoutExtension(path);
        var item = new RecoveryCandidate
        {
            OperationId = id, JournalPath = path, Kind = RecoveryItemKind.LibraryPreparation,
            Status = RecoveryItemStatus.IncompleteOrCorrupted, Stage = "Preparing",
            Summary = "文件准备中断，游戏配置尚未提交",
        };

        try
        {
            if (!Guid.TryParseExact(id, "N", out var parsed) || parsed.ToString("N") != id ||
                !string.Equals(Path.GetFullPath(path), Path.Combine(JournalDirectory(work, game), id + ".prepare"),
                    StringComparison.OrdinalIgnoreCase) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("暂存记录路径无效。");

            // A completed plan supersedes preparation, including an exit between
            // writing that plan and releasing the preparation file.
            if (File.Exists(Path.ChangeExtension(path, ".json")))
                throw new InvalidDataException("正式恢复记录已存在，请重新检查。");

            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (input.Length > 64L * 1024 * 1024) throw new InvalidDataException("暂存记录过大。");
                var fingerprint = Convert.ToHexString(SHA256.HashData(input));
                input.Position = 0;
                using var reader = new StreamReader(input, new UTF8Encoding(false, true));
                var header = JsonSerializer.Deserialize<PreparationHeader>(reader.ReadLine() ?? "");
                if (header is null || header.Id != id ||
                    !string.Equals(header.Root, GameInstallation.NormalizeInstallRoot(game.InstallRoot), StringComparison.OrdinalIgnoreCase)
                    || header.Kind is not (LibraryOperation.Import or LibraryOperation.Bundle or LibraryOperation.Staging or LibraryOperation.VmtFix or LibraryOperation.Prefetch))
                    throw new InvalidDataException("暂存记录与游戏目录不匹配。");
                item = item with { StartedUtc = header.Started, ReviewFingerprint = fingerprint };
                using var tx = new LibraryFileTransaction(game, work, header);
                var pending = new Dictionary<string, StagedEntry>(StringComparer.OrdinalIgnoreCase);
                while (reader.ReadLine() is { } line)
                {
                    var entry = JsonSerializer.Deserialize<StagedEntry>(line);
                    if (entry is null || string.IsNullOrEmpty(entry.Key))
                        throw new InvalidDataException("暂存记录缺少文件信息。");
                    // Derive the path from the installed library, never from a supplied directory.
                    var temp = tx.SidePath(entry.Key, "new");
                    if ((entry.Stamp is not null || entry.WritingIdentity is not null) &&
                        (!pending.TryGetValue(temp, out var previous) || previous.Stamp is not null))
                        throw new InvalidDataException("暂存事件顺序有误。");
                    pending[temp] = entry;
                }

                var verified = new List<KeyValuePair<string, LibraryStamp?>>();
                foreach (var pair in pending)
                {
                    var current = LibraryStamp.Read(pair.Key);
                    if (current is null) continue;
                    var entry = pair.Value;
                    var owned = entry.Stamp is not null
                        ? current == entry.Stamp
                        : entry.WritingIdentity is not null && entry.WritingIdentity == current.Identity;
                    if (!owned)
                        return item with
                        {
                            Status = RecoveryItemStatus.ExternalModified, ReviewFile = pair.Key,
                            Detail = $"写入未完成或文件已改变。已保留 {Path.GetFileName(pair.Key)}。请先核对或移走该临时文件，再次检查。",
                        };
                    verified.Add(new(pair.Key, current));
                }
                item = item with
                {
                    Status = RecoveryItemStatus.CleanupOnly,
                    // An interrupted stream has no final digest in the log.
                    // Bind approval to its verified identity and current bytes.
                    ReviewFingerprint = Convert.ToHexString(SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(new { fingerprint, verified }))),
                    Detail = $"确认后仅清理 {verified.Count} 个已核对的临时文件及暂存记录。不会修改游戏配置或原始 MOD。",
                };
                if (approved is null) return item;
                if (!item.MatchesReview(approved) || !approved.CanAutoRecover)
                    throw new InvalidDataException("暂存记录变化，请重新检查。");
                foreach (var pair in verified) DeleteStagedIfUnchanged(pair.Key, pair.Value);
            }
            File.Delete(path);
            return item with { Status = RecoveryItemStatus.Completed, Detail = "已清理未提交的暂存文件。" };
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return item with { Status = RecoveryItemStatus.ActiveInOtherProcess, Detail = "暂存操作仍在进行中，稍后再试。" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return item with { Status = RecoveryItemStatus.IncompleteOrCorrupted, Detail = ex.Message };
        }
    }
}
