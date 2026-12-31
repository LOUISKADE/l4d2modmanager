using System.Security.Cryptography;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Infrastructure.Operations;

// Stable identifiers and content digests serve different purposes. A user can replace a
// file with an identical copy or edit it in place. Neither case authorizes removing it.
internal sealed record LibraryStamp(string Digest, string? Identity)
{
    internal string Fingerprint => Digest + ":" + Identity;
    internal static LibraryStamp? Read(string path)
    {
        if (Directory.Exists(path)) throw new IOException($"目标被目录占用：{Path.GetFileName(path)}");
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"不自动修改链接文件：{Path.GetFileName(path)}");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.SequentialScan);
            return new LibraryStamp(Convert.ToHexString(SHA256.HashData(stream)), LocalStagingService.IdentityOf(stream.SafeFileHandle));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

internal enum LibraryOperation { Import, Bundle, Staging, WorkshopCleanup, VmtFix, Prefetch }
internal enum LibraryStep { Prepared, FilesPlaced, ConfigApplied, ManifestApplied, Committed }
internal sealed record LibraryChange(string Key, LibraryStamp? Before, LibraryStamp? After);
internal sealed record LibraryJournal(
    string Id, string Root, DateTimeOffset Started, LibraryOperation Kind,
    LibraryStep Step, string BeforeConfig, string AfterConfig, List<LibraryChange> Changes);

/// <summary>
/// Stage on the destination volume. Only the commit routine mutates live files. Before
/// the first move, publish a flushed plan including the id of the child config operation.
/// On restart never reuse paths supplied by a log: derive them from the current installation.
/// </summary>
internal sealed partial class LibraryFileTransaction : IDisposable
{
    private readonly GameInstallation _game;
    private readonly string _work;
    private readonly bool _requireStopped;
    private readonly List<LibraryChange> _changes = [];
    private readonly HashSet<string> _plannedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly LibraryOperation _kind;
    private bool _planned;
    private bool _disposed;
    private string? _journalFingerprint;

    private void EnsurePreparing()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_planned) throw new InvalidOperationException("该操作已进入提交阶段，如需重试请重新准备文件。");
    }

    private const string Manifest = "@manifest";
    private string PathOfJournal => Path.Combine(JournalDirectory(_work, _game), _id + ".json");
    private string ChildId => "library-" + _id;
    private string ChildPath => Path.Combine(_work, "journal", ChildId + ".json");
    private string LockTarget => AddonListApplier.ConfigLockTargetPath(_work);
    private string Root => GameInstallation.NormalizeInstallRoot(_game.InstallRoot);
    internal string Id => _id;
    internal bool HasPendingRecovery => _planned && !WasRolledBack && File.Exists(PathOfJournal);
    internal bool WasRolledBack { get; private set; }
    internal string? CleanupWarning { get; private set; }
    private static string JournalDirectory(string work, GameInstallation game) => JournalDirectory(work, game.InstallRoot);
    private static string JournalDirectory(string work, string installRoot)
    {
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            GameInstallation.NormalizeInstallRoot(installRoot))));
        return Path.Combine(work, "library-journal", key);
    }

    internal LibraryFileTransaction(GameInstallation game, string work, LibraryOperation kind, bool requireStopped)
    {
        _game = game;
        _work = Path.GetFullPath(work);
        _kind = kind;
        _requireStopped = requireStopped;
    }

    private LibraryFileTransaction(GameInstallation game, string work, LibraryJournal journal, bool requireStopped)
        : this(game, work, journal.Kind, requireStopped)
    {
        _id = journal.Id;
        _changes = journal.Changes;
        _planned = true;
    }

    // Validate journal semantics without touching live files. A structurally valid
    // Committed record does not own later changes to the game or its backups.
    private static (bool Workshop, string Name) ValidateKey(LibraryOperation kind, string key)
    {
        if (key == Manifest)
        {
            if (kind is not (LibraryOperation.Bundle or LibraryOperation.Staging or LibraryOperation.VmtFix))
                throw new InvalidDataException("该操作不能指定管理清单。");
            return (false, Manifest);
        }

        var segments = key.Split('/');
        var name = segments[^1];
        if (segments.Length > 2 || (segments.Length == 2 && (segments[0] != "workshop" || kind is not (LibraryOperation.Import or LibraryOperation.WorkshopCleanup or LibraryOperation.Prefetch)))
            || name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("文件记录超出当前游戏库。");
        bool vpk = name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);
        bool valid = kind switch
        {
            LibraryOperation.Prefetch => vpk && IsPrefetchName(name, segments.Length == 2),
            LibraryOperation.WorkshopCleanup => segments.Length == 2 && IsWorkshopPayload(name),
            LibraryOperation.VmtFix => name.Equals(SafehousePluginService.VmtFixPatchFileName, StringComparison.OrdinalIgnoreCase),
            LibraryOperation.Import => vpk && !Packing.ModPackInspector.IsManagedName(name),
            LibraryOperation.Staging => (vpk || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                && LocalStagingService.TryExtractWorkshopId(Path.ChangeExtension(name, ".vpk")) is not null,
            LibraryOperation.Bundle => vpk && name.StartsWith(SafehousePluginService.VpkBundlePrefix, StringComparison.OrdinalIgnoreCase)
                && name.Length > SafehousePluginService.VpkBundlePrefix.Length + 4
                && name[SafehousePluginService.VpkBundlePrefix.Length..^4].All(char.IsAsciiDigit),
            _ => false,
        };
        if (!valid) throw new InvalidDataException($"文件不属于当前操作：{name}");
        return (segments.Length == 2, name);
    }

    private string Resolve(string key)
    {
        var (workshop, name) = ValidateKey(_kind, key);
        if (name == Manifest)
            return _kind switch
            {
                LibraryOperation.Bundle => new VpkBundleService(_work).ResolveManifestPath(_game),
                LibraryOperation.Staging => new LocalStagingService(_work).ResolveManifestPath(_game),
                LibraryOperation.VmtFix => new SafehousePluginService(_work).ResolveVmtManifestPath(_game),
                _ => throw new InvalidDataException("该操作不能指定管理清单。"),
            };
        var dir = workshop ? _game.WorkshopAddonsRoot : _game.AddonsRoot;
        foreach (var parent in new[] { _game.AddonsRoot, dir })
            if (Directory.Exists(parent) && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("不自动改动重定向的 addons 或 workshop 目录。");
        return Path.Combine(dir, name);
    }

    private static bool IsPrefetchName(string name, bool workshop)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var prefix = workshop ? "" : Prefetch.WorkshopPrefetcher.SharedLocalPrefix;
        return stem.StartsWith(prefix, StringComparison.Ordinal) &&
            ulong.TryParse(stem[prefix.Length..], out var id) && id != 0 &&
            stem == prefix + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsWorkshopPayload(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var id = stem.Split('_')[0];
        if (!ulong.TryParse(id, out var value) || value == 0 ||
            value.ToString(System.Globalization.CultureInfo.InvariantCulture) != id) return false;
        return Prefetch.PrefetchInspector.IsExactWorkshopVpkFileName(name, id)
            || name.Equals(id + ".jpg", StringComparison.OrdinalIgnoreCase)
            || name.Equals(id + "_dir.jpg", StringComparison.OrdinalIgnoreCase);
    }

    private string SidePath(string key, string role) =>
        _kind == LibraryOperation.Prefetch && role == "old" ? Resolve(key) + $".{_id}.bak" :
        Path.Combine(Path.GetDirectoryName(Resolve(key))!, $".l4d2mods-{_id}-{Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16]}-{role}.tmp");

    private string KeyFor(string target)
    {
        EnsurePreparing();
        string key = _kind is LibraryOperation.Bundle or LibraryOperation.Staging or LibraryOperation.VmtFix &&
            string.Equals(Path.GetFullPath(target), Resolve(Manifest), StringComparison.OrdinalIgnoreCase)
            ? Manifest : Path.GetRelativePath(_game.AddonsRoot, target).Replace('\\', '/');
        if (!string.Equals(Path.GetFullPath(target), Resolve(key), StringComparison.OrdinalIgnoreCase)
            || _plannedKeys.Contains(key))
            throw new IOException($"目标文件重复或位置无效：{Path.GetFileName(target)}");
        return key;
    }

    internal void StagePayload(string target, Action<Stream> write)
    {
        Stage(target, path =>
        {
            string? identity = null;
            try
            {
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                identity = LocalStagingService.IdentityOf(output.SafeFileHandle);
                if (identity is not null) RecordStaging(KeyFor(target), null, identity);
                write(output);
                output.Flush(flushToDisk: true);
            }
            catch
            {
                // A partial payload is removable only while its original file is still in place.
                if (identity is not null && LocalStagingService.IdentityOf(path) == identity)
                {
                    try { File.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
        });
    }

    internal LibraryStamp Stage(string target, Action<string> write, LibraryStamp? expected = null)
    {
        var key = KeyFor(target);
        var staged = SidePath(key, "new");
        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
        if (File.Exists(staged) || File.Exists(SidePath(key, "old")))
            throw new IOException("暂存路径已存在，已中止。");
        RecordStaging(key, null);
        _staged[staged] = null;
        // A failing producer may no longer own this name. Leave unverified
        // bytes under the preparation record rather than deleting by path.
        write(staged);
        var after = LibraryStamp.Read(staged) ?? throw new IOException("未创建暂存文件。");
        _staged[staged] = after;
        RecordStaging(key, after);
        _plannedKeys.Add(key);
        _changes.Add(new LibraryChange(key, expected, after));
        return after;
    }

    internal void Remove(string target, LibraryStamp expected)
    {
        var key = KeyFor(target);
        _plannedKeys.Add(key);
        _changes.Add(new LibraryChange(key, expected, null));
    }

    internal void ReplaceManifest<T>(T data, LibraryStamp? expected, JsonSerializerOptions options) =>
        Stage(Resolve(Manifest), path =>
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, data, options);
            stream.Flush(flushToDisk: true);
        }, expected);

    internal void DropStaged(string target)
    {
        EnsurePreparing();
        var change = _changes.Single(c => string.Equals(Resolve(c.Key), target, StringComparison.OrdinalIgnoreCase));
        if (change.Before is not null || _planned) throw new InvalidOperationException();
        var temp = SidePath(change.Key, "new");
        DeleteStagedIfUnchanged(temp, change.After);
        _staged.Remove(temp);
        _plannedKeys.Remove(change.Key);
        _changes.Remove(change);
    }

    private void VerifyJournalOwnership()
    {
        var current = LibraryStamp.Read(PathOfJournal);
        if (current is null || current.Fingerprint != _journalFingerprint)
            throw new IOException("恢复记录已被移走或替换，请重新检查。");
    }

    private void Save(string path, LibraryJournal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal);
                stream.Flush(true);
            }
            var staged = LibraryStamp.Read(temp) ?? throw new IOException("恢复记录暂存失败。");
            if (_journalFingerprint is not null) VerifyJournalOwnership();
            File.Move(temp, path, overwrite: _journalFingerprint is not null);
            _journalFingerprint = staged.Fingerprint;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void EnsureStopped()
    {
        if (_requireStopped && !SteamLocator.IsGameConfirmedStopped())
            throw new IOException("游戏正在运行。请退出游戏后再处理文件。");
    }

    private void Place(LibraryChange change)
    {
        var target = Resolve(change.Key);
        var old = SidePath(change.Key, "old");
        var staged = SidePath(change.Key, "new");
        EnsureStopped();
        _game.VerifySessionForWrite();
        if (File.Exists(old) || LibraryStamp.Read(staged) != change.After || LibraryStamp.Read(target) != change.Before)
            throw new IOException($"操作期间文件已变化，未覆盖：{Path.GetFileName(target)}");
        if (change.After is null) File.Move(target, old);
        else if (change.Before is null) File.Move(staged, target);
        else File.Replace(staged, target, old, ignoreMetadataErrors: true);
    }

    // 所有普通配置写入与库事务在同一把配置锁内执行检查。准备期尚未改动
    // 游戏文件，无需阻止写入。已提交的操作只保留清理权，不拥有当前配置。
    internal static string? ConfigWriteBlocker(string work, string installRoot, LibraryFileTransaction? parent = null,
        string? childId = null)
    {
        try
        {
            work = Path.GetFullPath(work);
            var overrides = Path.Combine(work, ConflictOverrideService.OverrideJournalFolderName);
            if (OperationRecoveryService.HasJournalDirectory(overrides))
            {
                var root = GameInstallation.NormalizeInstallRoot(installRoot);
                foreach (var path in Directory.EnumerateFiles(overrides, "*.json"))
                {
                    var entry = ConflictOverrideService.ReadOverrideJournal(path);
                    if (entry is null) return "无法核对补丁记录，请先检查恢复记录。";
                    if (entry.Stage is OverridePatchStage.Completed or OverridePatchStage.RolledBack ||
                        !string.Equals(entry.NormalizedInstallRoot, root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (childId is not null && entry.Stage == OverridePatchStage.Staged &&
                        entry.ConfigChildOperationId == childId &&
                        entry.ConfigChildJournalPath == Path.Combine(work, "journal", childId + ".json")) continue;
                    return "发现未完成的覆盖补丁操作，请先到「插件与诊断」检查恢复记录。";
                }
            }
            var dir = JournalDirectory(work, installRoot);
            var foundParent = false;
            if (OperationRecoveryService.HasJournalDirectory(Path.Combine(work, "library-journal")) &&
                OperationRecoveryService.HasJournalDirectory(dir))
            {
                foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
                {
                    var previous = Read(path, work, installRoot, out var fingerprint);
                    if (previous.Step == LibraryStep.Committed) continue;
                    if (parent is not null && previous.Id == parent.Id && previous.Step == LibraryStep.FilesPlaced
                        && fingerprint == parent._journalFingerprint)
                    {
                        foundParent = true;
                        continue;
                    }
                    return "发现未完成的库操作，请先到「插件与诊断」检查恢复记录。";
                }
            }
            return parent is not null && !foundParent ? "无法核对当前库操作的恢复记录。" : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return "无法核对库操作记录，请先到「插件与诊断」检查恢复记录。";
        }
    }

    internal ApplyResult Commit(AddonEditResult? edit, CancellationToken token = default,
        Action? beforeManifest = null, Action<LibraryStep>? checkpoint = null, AddonListApplier? applier = null)
    {
        EnsurePreparing();
        if (edit is null && _kind != LibraryOperation.Prefetch) throw new ArgumentNullException(nameof(edit));
        if (edit is not null && edit.Warnings.Count != 0) throw new IOException(string.Join("；", edit.Warnings));
        token.ThrowIfCancellationRequested();
        using var gate = WriteLock.TryAcquireForTarget(LockTarget, "library-" + _kind, _game.AddonListPath);
        if (!gate.IsHeld) throw new IOException("其他操作正在更新游戏配置，请稍后重试。");
        if (ConfigWriteBlocker(_work, _game.InstallRoot) is { } blocked) throw new IOException(blocked);

        // A download without a switch change owns no configuration, including
        // when there is no addonlist yet. Both digest fields are then empty.
        var baseline = edit?.BaselineSha256 ?? edit?.NewSha256 ?? "";
        if (edit is not null && (string.IsNullOrEmpty(baseline) || LibraryStamp.Read(_game.AddonListPath)?.Digest != baseline))
            throw new IOException("操作期间配置已变化，请刷新后重试。");
        EnsureStopped();
        foreach (var change in _changes)
        {
            // A single target is checked immediately before its only move.
            if (_changes.Count > 1 && LibraryStamp.Read(Resolve(change.Key)) != change.Before)
                throw new IOException($"文件已被替换或占用，已保留：{change.Key}");
        }
        var journal = new LibraryJournal(_id, Root, DateTimeOffset.UtcNow, _kind,
            LibraryStep.Prepared, baseline, edit?.NewSha256 ?? "", _changes);
        void Record(LibraryStep step)
        {
            var next = journal with { Step = step };
            Save(PathOfJournal, next);
            journal = next;
            checkpoint?.Invoke(step);
        }

        Save(PathOfJournal, journal);
        _planned = true;
        EndPreparation(discardRecord: true);
        checkpoint?.Invoke(LibraryStep.Prepared);
        try
        {
            _game.VerifySessionForWrite();
            foreach (var change in _changes.Where(c => c.Key != Manifest))
            {
                token.ThrowIfCancellationRequested();
                Place(change);
            }
            Record(LibraryStep.FilesPlaced);
            token.ThrowIfCancellationRequested();
            _game.VerifySessionForWrite();
            var result = edit is null
                ? new ApplyResult { Success = true, Stage = ApplyStage.Verified, Log = [] }
                : (applier ?? new AddonListApplier(_work)).ApplyWithLockHeld(_game, edit, _requireStopped, token, ChildId, this);
            if (!result.Success) throw new IOException(result.Error ?? "配置提交失败。");
            Record(LibraryStep.ConfigApplied);
            token.ThrowIfCancellationRequested();
            beforeManifest?.Invoke();
            EnsureStopped();
            _game.VerifySessionForWrite();
            foreach (var change in _changes.Where(c => c.Key == Manifest)) Place(change);
            Record(LibraryStep.ManifestApplied);
            token.ThrowIfCancellationRequested();
            // A different process may replace an earlier output while later volumes,
            // the config or the manifest are being installed. Keep backups until all
            // destinations match the plan, even if the config itself is unchanged.
            foreach (var change in journal.Changes)
            {
                token.ThrowIfCancellationRequested();
                if (LibraryStamp.Read(Resolve(change.Key)) != change.After)
                    throw new IOException($"提交前文件已变化，保留备份和恢复记录：{change.Key}");
            }
            token.ThrowIfCancellationRequested();
            EnsureStopped();
            if (edit is not null && LibraryStamp.Read(_game.AddonListPath)?.Digest != edit.NewSha256)
                throw new IOException("配置在清单保存期间发生变化。");
            Record(LibraryStep.Committed);
            try { Cleanup(journal); }
            catch (Exception ex) { CleanupWarning = $"配置已提交，暂存备份待确认清理：{ex.Message}"; }
            return result;
        }
        catch (Exception ex) when (journal.Step != LibraryStep.Committed)
        {
            try { Restore(journal); WasRolledBack = true; }
            catch (Exception recovery)
            {
                throw new IOException($"{ex.Message}。已保留恢复记录 {_id}：{recovery.Message}", ex);
            }
            throw;
        }
    }

    // For an unfinished transaction every destination must still be either the original
    // or our exact replacement. Check the entire set before touching the first file.
    private bool CheckOne(LibraryChange change, LibraryStep step)
    {
        var target = Resolve(change.Key);
        var backup = SidePath(change.Key, "old");
        var old = LibraryStamp.Read(backup);
        var staged = LibraryStamp.Read(SidePath(change.Key, "new"));
        if (old is not null && old != change.Before || staged is not null && staged != change.After)
            throw new IOException($"备份或暂存文件被修改：{change.Key}");
        if (step == LibraryStep.Committed)
        {
            if (old is not null) CheckWorkshopBackup(change.Key, backup);
            return false;
        }

        // Placement consumes the staged file or moves the removed original to "old".
        // An untouched destination is outside our rollback, even if another writer changed it.
        var pending = step == LibraryStep.Prepared || change.Key == Manifest && step <= LibraryStep.ConfigApplied;
        // Removing a file is a move to "old". Without that move we have no
        // original to restore, even when an external writer removed the target.
        if (pending && old is null && (staged?.Identity is not null || change.After is null))
            return false;
        var current = LibraryStamp.Read(target);
        if (current == change.Before && old is null) return false;
        if (current == change.After && staged is null && old == change.Before) return true;
        // If a new download was superseded, the later file belongs to someone else.
        // There was no displaced original. Only our configuration change needs undo.
        if (_kind == LibraryOperation.Prefetch && change.Before is null && old is null && staged is null)
            return false;
        throw new IOException($"文件已改变或缺少备份，保留现场：{change.Key}");
    }

    // A failed preflight has no child write to undo. In particular, preserve a
    // competing config edit made between placing the files and starting the child.
    private bool ConfigUntouched(LibraryJournal journal) =>
        journal.BeforeConfig == journal.AfterConfig ||
        journal.Step <= LibraryStep.FilesPlaced &&
        (!File.Exists(ChildPath) || AddonListApplier.ReadJournal(ChildPath)?.Stage == ApplyStage.NotApplied);

    private bool Verify(LibraryJournal journal)
    {
        var committed = journal.Step == LibraryStep.Committed;
        bool restoreFiles = false;
        foreach (var file in journal.Changes) restoreFiles |= CheckOne(file, journal.Step);
        if (committed) return false;
        if (ConfigUntouched(journal)) return restoreFiles;
        var current = LibraryStamp.Read(_game.AddonListPath)?.Digest;
        var child = File.Exists(ChildPath)
            ? AddonListApplier.ReadJournal(ChildPath) ?? throw new IOException("无法核对配置子日志。")
            : null;
        if (child is not null && AddonListApplier.ReviewBarrier(child, _game.AddonListPath, _work) is { } reason)
            throw new IOException(reason);
        if (current == journal.BeforeConfig) return restoreFiles;
        if (current != journal.AfterConfig) throw new IOException("addonlist.txt 有外部改动。");

        var expectedSnapshot = Path.Combine(_work, "snapshots", ChildId + ".addonlist.txt");
        if (child is null || child.OperationId != ChildId || !child.BeforeExists
            || !string.Equals(child.TargetPath, _game.AddonListPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(child.SnapshotPath, expectedSnapshot, StringComparison.OrdinalIgnoreCase)
            || child.BeforeSha256 != journal.BeforeConfig || child.AfterSha256 != journal.AfterConfig
            || LibraryStamp.Read(expectedSnapshot)?.Digest != journal.BeforeConfig)
            throw new InvalidDataException("关联配置快照缺失或与操作记录不符。");
        return true;
    }

    private void Restore(LibraryJournal journal, RecoveryCandidate? reviewed = null)
    {
        EnsureStopped();
        VerifyJournalOwnership();
        Verify(journal);
        if (journal.Step != LibraryStep.Committed)
        {
            var untouched = ConfigUntouched(journal);
            if (!untouched && reviewed is not null &&
                !reviewed.StillMatchesConfig(_game.AddonListPath))
                throw new IOException("核对后 addonlist.txt 已变化，请重新检查后再确认。");
            if (!untouched && File.Exists(ChildPath))
            {
                var child = AddonListApplier.ReadJournal(ChildPath);
                if (child is null || child.OperationId != ChildId || child.BeforeSha256 != journal.BeforeConfig
                    || child.AfterSha256 != journal.AfterConfig)
                    throw new InvalidDataException("关联配置记录无法核对。");
                var config = LibraryStamp.Read(_game.AddonListPath)?.Digest;
                if (config == journal.AfterConfig || (config == journal.BeforeConfig &&
                    child.Stage is ApplyStage.Prepared or ApplyStage.SnapshotTaken or ApplyStage.Staged or ApplyStage.StagedVerified or ApplyStage.Failed))
                {
                    var revert = new AddonListApplier(_work).RevertWithLockHeld(ChildPath, _game.AddonListPath,
                        reviewedTarget: reviewed?.ReviewedConfig, reviewedMissing: reviewed is { ReviewedConfig: null }, requireGameStopped: _requireStopped,
                        session: reviewed is null ? null : _game, expectedJournal: child);
                    if (!revert.Success) throw new IOException(revert.Error);
                }
            }
            if (!untouched && LibraryStamp.Read(_game.AddonListPath)?.Digest != journal.BeforeConfig)
                throw new IOException("配置无法还原，已保留其余文件。");
            foreach (var change in journal.Changes.AsEnumerable().Reverse())
            {
                EnsureStopped();
                if (reviewed is not null) _game.VerifySessionForWrite();
                if (!CheckOne(change, journal.Step)) continue;
                var target = Resolve(change.Key);
                var backup = SidePath(change.Key, "old");
                if (change.Before is null) File.Delete(target);
                else if (change.After is null) File.Move(backup, target);
                else File.Replace(backup, target, null, ignoreMetadataErrors: true);
                if (LibraryStamp.Read(target) != change.Before) throw new IOException($"还原校验失败：{change.Key}");
            }
        }
        Cleanup(journal);
    }

    // Old cleanup journals could include a standalone VPK solely because its name ended in _NNN.
    // A matching file stamp proves which bytes were moved, not that they belong to the subscription.
    private void CheckWorkshopBackup(string key, string backup)
    {
        if (_kind != LibraryOperation.WorkshopCleanup) return;
        var stem = Path.GetFileNameWithoutExtension(key);
        if (!stem.Contains('_') || !char.IsAsciiDigit(stem[^1])) return;

        using var stream = File.OpenRead(backup);
        if (Vpk.ArchiveHeaderSniffer.HasValidVpkMagic(stream))
            throw new IOException($"退订备份可能是独立 VPK，已保留。请手动核对 {key} 与同目录的 {Path.GetFileName(backup)}。");
    }

    private void Cleanup(LibraryJournal journal)
    {
        VerifyJournalOwnership();
        foreach (var change in journal.Changes)
        {
            var staged = SidePath(change.Key, "new");
            var backup = SidePath(change.Key, "old");
            if (File.Exists(staged))
            {
                if (LibraryStamp.Read(staged) != change.After) throw new IOException($"暂存文件已变化：{change.Key}");
                File.Delete(staged);
            }
            if (File.Exists(backup))
            {
                if (journal.Step != LibraryStep.Committed || LibraryStamp.Read(backup) != change.Before)
                    throw new IOException($"保留未验证的备份：{change.Key}");
                CheckWorkshopBackup(change.Key, backup);
                File.Delete(backup);
            }
        }
        VerifyJournalOwnership();
        RemoveSupersededPreparation();
        File.Delete(PathOfJournal);
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { AllowDuplicateProperties = false };

    private static LibraryJournal Read(string path, string work, string installRoot, out string fingerprint)
    {
        static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        var dir = JournalDirectory(work, installRoot);
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), dir, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)
            || Path.GetFileName(path) != id.ToString("N") + ".json"
            || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("恢复记录路径无效。");
        var bytes = File.ReadAllBytes(path);
        fingerprint = new LibraryStamp(Convert.ToHexString(SHA256.HashData(bytes)), LocalStagingService.IdentityOf(path)).Fingerprint;
        var journal = JsonSerializer.Deserialize<LibraryJournal>(bytes, ReadOptions);
        if (journal is null || journal.Id != id.ToString("N") ||
            !string.Equals(journal.Root, GameInstallation.NormalizeInstallRoot(installRoot), StringComparison.OrdinalIgnoreCase)
            || !Enum.IsDefined(journal.Kind) || !Enum.IsDefined(journal.Step)
            || (!(journal.Kind == LibraryOperation.Prefetch && journal.BeforeConfig == "" && journal.AfterConfig == "") &&
                (!ValidDigest(journal.BeforeConfig) || !ValidDigest(journal.AfterConfig)))
            || journal.Changes is null || journal.Kind == LibraryOperation.Prefetch && journal.Changes.Count != 1
            || journal.Changes.Any(c => c is null || string.IsNullOrEmpty(c.Key)
                || (c.Before is null && c.After is null)
                || (c.Before is not null && !ValidDigest(c.Before.Digest))
                || (c.After is not null && !ValidDigest(c.After.Digest))
                || (journal.Kind == LibraryOperation.Prefetch && c.After is null)
                || (journal.Kind == LibraryOperation.Import && c.Before is not null)
                || (journal.Kind == LibraryOperation.WorkshopCleanup && c.After is not null))
            || journal.Changes.Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Changes.Count)
            throw new InvalidDataException("跨文件操作记录已损坏，无法安全恢复。");
        foreach (var change in journal.Changes) ValidateKey(journal.Kind, change.Key);
        return journal;
    }

    internal static IEnumerable<RecoveryCandidate> Inspect(string work, GameInstallation game)
    {
        var dir = JournalDirectory(work, game);
        if (!OperationRecoveryService.HasJournalDirectory(Path.Combine(work, "library-journal")) ||
            !OperationRecoveryService.HasJournalDirectory(dir)) yield break;
        foreach (var pending in Directory.GetFiles(dir, "*.prepare"))
        {
            if (!File.Exists(Path.ChangeExtension(pending, ".json"))) yield return CheckPreparation(work, game, pending);
        }
        foreach (var path in Directory.GetFiles(dir, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var candidate = new RecoveryCandidate
            {
                OperationId = id, JournalPath = path, Kind = RecoveryItemKind.LibraryTransaction,
                Status = RecoveryItemStatus.IncompleteOrCorrupted, Summary = "未完成的库操作",
                ChildConfigOperationId = "library-" + id,
            };
            try
            {
                var journal = Read(path, work, game.InstallRoot, out var fingerprint);
                using var tx = new LibraryFileTransaction(game, work, journal, false);
                candidate = candidate with
                {
                    StartedUtc = journal.Started, Stage = journal.Step.ToString(), ReviewFingerprint = fingerprint,
                    ChildConfigJournalPath = journal.BeforeConfig != journal.AfterConfig ? tx.ChildPath : null,
                    ChildConfigOperationId = journal.BeforeConfig != journal.AfterConfig ? tx.ChildId : null,
                    Summary = journal.Kind switch
                    {
                        LibraryOperation.Staging => "本地工坊代理", LibraryOperation.Bundle => "外观与音效合包",
                        LibraryOperation.WorkshopCleanup => "退订后的本地清理（不改变 Steam 订阅）",
                        LibraryOperation.VmtFix => "材质着色器修复",
                        LibraryOperation.Prefetch => "工坊预下载",
                        _ => "联机包导入",
                    },
                };
                if (WriteLock.TryInspectTarget(tx.LockTarget, game.AddonListPath, out var owner))
                    candidate = candidate with { Status = RecoveryItemStatus.ActiveInOtherProcess, LockOwner = owner };
                else
                {
                    var needsRestore = tx.Verify(journal);
                    var status = needsRestore ? RecoveryItemStatus.Recoverable : RecoveryItemStatus.CleanupOnly;
                    var action = needsRestore ? "确认后恢复操作前的文件与配置" : "确认后仅清理暂存和备份";
                    candidate = candidate with { Status = status,
                        ReviewedConfig = journal.Step != LibraryStep.Committed && journal.BeforeConfig != journal.AfterConfig
                            ? AddonListApplier.ConfigStamp.Read(game.AddonListPath) : null,
                        Detail = $"{journal.Step} · 涉及 {journal.Changes.Count} 个文件。{action}。" };
                }
            }
            catch (Exception ex)
            {
                candidate = candidate with { Detail = ex.Message, Status = ex is IOException or UnauthorizedAccessException
                    ? RecoveryItemStatus.ExternalModified : RecoveryItemStatus.IncompleteOrCorrupted };
            }
            yield return candidate;
        }
    }

    internal static RecoveryExecutionResult Recover(string work, GameInstallation game, RecoveryCandidate candidate, bool requireStopped)
    {
        var failure = new RecoveryExecutionResult { Success = false, ChangedTargetFiles = false, CleanedUpArtifacts = false,
            RequiresRefresh = false, OperationId = candidate.OperationId, FinalStatus = RecoveryItemStatus.IncompleteOrCorrupted };
        try
        {
            using var gate = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(work), "library-recovery", game.AddonListPath);
            if (!gate.IsHeld) return failure with { FinalStatus = RecoveryItemStatus.ActiveInOtherProcess, Message = "文件操作进行中。" };
            if (candidate.Kind == RecoveryItemKind.LibraryPreparation)
            {
                if (requireStopped && !SteamLocator.IsGameConfirmedStopped())
                    return failure with { Message = "请先退出游戏后再清理暂存文件。" };
                var checkedItem = CheckPreparation(work, game, candidate.JournalPath, candidate);
                var cleaned = checkedItem.Status == RecoveryItemStatus.Completed;
                return failure with
                {
                    Success = cleaned, CleanedUpArtifacts = cleaned, FinalStatus = checkedItem.Status,
                    Message = checkedItem.Detail,
                };
            }
            var journal = Read(candidate.JournalPath, work, game.InstallRoot, out var fingerprint);
            if (journal.Id != candidate.OperationId || journal.Step.ToString() != candidate.Stage ||
                candidate.ReviewFingerprint != fingerprint || !candidate.CanAutoRecover)
                return failure with { Message = "记录已变化，请重新检查。" };
            using var tx = new LibraryFileTransaction(game, work, journal, requireStopped) { _journalFingerprint = fingerprint };
            tx.EnsureStopped();
            var changed = tx.Verify(journal);
            if (changed && candidate.Status != RecoveryItemStatus.Recoverable)
                return failure with { Message = "恢复范围发生变化，请重新检查。" };
            tx.Restore(journal, candidate);
            return new RecoveryExecutionResult
            {
                Success = true, OperationId = journal.Id, ChangedTargetFiles = changed, CleanedUpArtifacts = true,
                RequiresRefresh = changed, Message = changed ? "已恢复到操作前。" : "已清理残留文件。",
                FinalStatus = journal.Step == LibraryStep.Committed ? RecoveryItemStatus.Completed : RecoveryItemStatus.RolledBack,
            };
        }
        catch (Exception ex)
        {
            return failure with { Message = ex.Message, RequiresRefresh = true, FinalStatus = ex is IOException
                ? RecoveryItemStatus.ExternalModified : RecoveryItemStatus.IncompleteOrCorrupted };
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_planned) DiscardPreparation();
    }
}
