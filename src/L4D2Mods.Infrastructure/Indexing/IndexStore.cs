using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Core.Vpk;

namespace L4D2Mods.Infrastructure.Indexing;

/// <summary>SQLite 持久化的单包 VPK 目录条目与 addoninfo.txt 缓存（绑定 stat_fingerprint）。</summary>
public sealed record CachedVpkEntryData
{
    public required string StableKey { get; init; }
    public required string StatFingerprint { get; init; }
    public string? AddonInfoRaw { get; init; }
    public long? CapturedEpoch { get; init; }
    public required IReadOnlyList<VpkEntryRef> Entries { get; init; }
}

/// <summary>
/// F05 的持久层：SQLite + WAL + 外键。索引是派生数据，
/// 用户删掉库文件后重新索引即可恢复，不丢方案与标签（那些将来放独立的表）。
///
/// 单连接、串行写入。调用方应在后台线程上使用，避免阻塞 UI。
/// </summary>
public sealed class IndexStore : IDisposable
{
    /// <summary>当前 schema 版本，写入 <c>PRAGMA user_version</c>。</summary>
    public const int SchemaVersion = 4;

    private readonly SqliteConnection? _connection;
    private readonly WriteLock _writeLock;
    private bool _hasSchema;
    private SqliteCommand? _upsertMod, _clearMembers, _insertMember;

    // IndexStore has a single writer. Keep these three fixed statements on the same connection.
    private SqliteCommand Reuse(ref SqliteCommand? statement, SqliteTransaction? transaction, string sql)
    {
        if (statement is null)
        {
            statement = RequireWritableConnection().CreateCommand();
            statement.CommandText = sql;
        }
        statement.Transaction = transaction;
        statement.Parameters.Clear();
        return statement;
    }

    /// <param name="requireWriteAccess">
    /// true 时拿不到写锁直接抛异常（探针的 index 就是这么用的）。
    /// false 时拿不到锁会降级为只读：查询照常，写入方法会明确报错而不是静默失败。
    /// </param>
    public IndexStore(string databasePath, bool requireWriteAccess = false)
    {
        DatabasePath = databasePath;
        _writeLock = WriteLock.TryAcquire(databasePath, "L4D2Mods");

        if (requireWriteAccess && !_writeLock.IsHeld)
        {
            var owner = _writeLock.OwnerInfo;
            _writeLock.Dispose();
            throw new InvalidOperationException(
                $"另一个进程正在写这个库：{databasePath}\n持有者：{owner}\n" +
                "同时只允许一个写入者；关掉另一个窗口后重试。");
        }

        // 只读降级且库文件尚不存在时，不得反向创建空库文件
        if (IsReadOnly && !File.Exists(databasePath))
        {
            _connection = null;
            _hasSchema = false;
            return;
        }

        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = IsReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
            };

            // WriteLock already created the parent. A provider load failure here
            // must release the lock just like a failed database open.
            _connection = new SqliteConnection(builder.ToString());
            _connection.Open();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string DatabasePath { get; }

    /// <summary>没有写锁时为 true：只能读，任何写入都会抛 <see cref="InvalidOperationException"/>。</summary>
    public bool IsReadOnly => !_writeLock.IsHeld;

    /// <summary>索引库是否已完成当前版本 schema 初始化并可安全查询。</summary>
    public bool HasSchema => _hasSchema;

    public string WriteLockOwner => _writeLock.OwnerInfo;

    private SqliteConnection RequireWritableConnection()
    {
        EnsureWritable();
        return _connection ?? throw new InvalidOperationException("索引库连接未初始化。");
    }

    private void EnsureWritable()
    {
        if (IsReadOnly)
        {
            throw new InvalidOperationException(
                $"当前进程没有写锁（持有者：{_writeLock.OwnerInfo}），不允许写索引库。");
        }
    }

    /// <summary>默认位置：<c>%LocalAppData%\L4D2ModManager\catalog.db</c>。</summary>
    public static string DefaultDatabasePath =>
        L4D2Mods.Infrastructure.Persistence.AppDataPaths.FilePath("catalog.db");

    public void Initialize()
    {
        if (_connection is null)
        {
            _hasSchema = false;
            return;
        }

        // Reject a newer or unreadable cache before changing its journal mode.
        var current = ScalarLong("PRAGMA user_version;");
        if (current is < 0 or > SchemaVersion)
            throw new InvalidOperationException(
                $"库 schema 版本 {current} 不在本程序支持的 0–{SchemaVersion} 范围内；拒绝降级写入，请升级程序或换库文件。");

        // 只读进程不碰 journal_mode / synchronous —— 那会改库文件
        if (!IsReadOnly)
        {
            Execute("PRAGMA journal_mode=WAL;");
            Execute("PRAGMA synchronous=NORMAL;");
        }

        Execute("PRAGMA foreign_keys=ON;");

        if (current == SchemaVersion)
        {
            _hasSchema = true;
            return;
        }

        // 另一进程刚持锁建库但尚未初始化表结构时，只读进程安全降级为“无可用索引”而不是抛异常
        if (current == 0 && IsReadOnly)
        {
            _hasSchema = false;
            return;
        }

        // 走到这里说明需要迁移，而迁移是写操作
        EnsureWritable();

        using var tx = _connection.BeginTransaction();

        if (current == 0)
        {
            Execute("""
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS installations (
                    id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    install_root   TEXT NOT NULL UNIQUE,
                    game_data_root TEXT NOT NULL,
                    build_id       TEXT,
                    updated_utc    TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS mods (
                    id               INTEGER PRIMARY KEY AUTOINCREMENT,
                    installation_id  INTEGER NOT NULL REFERENCES installations(id) ON DELETE CASCADE,
                    stable_key       TEXT NOT NULL,
                    source           TEXT NOT NULL,
                    workshop_id      TEXT,
                    display_name     TEXT NOT NULL,
                    addon_list_key   TEXT,
                    shape            TEXT NOT NULL,
                    enabled          INTEGER,
                    preview_path     TEXT,
                    problem          TEXT,
                    entry_count      INTEGER NOT NULL DEFAULT 0,
                    has_missions     INTEGER NOT NULL DEFAULT 0,
                    total_bytes      INTEGER NOT NULL DEFAULT 0,
                    primary_path     TEXT,
                    stat_fingerprint TEXT NOT NULL,
                    directory_digest TEXT,
                    epoch            INTEGER NOT NULL DEFAULT 0,
                    indexed_utc      TEXT NOT NULL,
                    UNIQUE(installation_id, stable_key)
                );

                CREATE INDEX IF NOT EXISTS idx_mods_source ON mods(installation_id, source);

                CREATE TABLE IF NOT EXISTS mod_members (
                    id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    mod_id        INTEGER NOT NULL REFERENCES mods(id) ON DELETE CASCADE,
                    relative_name TEXT NOT NULL,
                    role          TEXT NOT NULL,
                    bytes         INTEGER NOT NULL,
                    mtime_utc     TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_members_mod ON mod_members(mod_id);

                CREATE TABLE IF NOT EXISTS mod_deletions (
                    installation_id INTEGER NOT NULL,
                    stable_key      TEXT NOT NULL,
                    epoch           INTEGER NOT NULL,
                    deleted_utc     TEXT NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );

                CREATE TABLE IF NOT EXISTS mod_vpk_cache (
                    installation_id  INTEGER NOT NULL REFERENCES installations(id) ON DELETE CASCADE,
                    stable_key       TEXT NOT NULL,
                    stat_fingerprint TEXT NOT NULL,
                    addon_info_raw   TEXT,
                    entries_blob     BLOB NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );
                """, tx);
        }
        else if (current == 1)
        {
            // v1 → v4：目录摘要、写入代数、删除墓碑与 VPK 条目缓存。
            Execute("ALTER TABLE mods ADD COLUMN directory_digest TEXT;", tx);
            Execute("ALTER TABLE mods ADD COLUMN epoch INTEGER NOT NULL DEFAULT 0;", tx);
            Execute("""
                CREATE TABLE IF NOT EXISTS mod_deletions (
                    installation_id INTEGER NOT NULL,
                    stable_key      TEXT NOT NULL,
                    epoch           INTEGER NOT NULL,
                    deleted_utc     TEXT NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );

                CREATE TABLE IF NOT EXISTS mod_vpk_cache (
                    installation_id  INTEGER NOT NULL REFERENCES installations(id) ON DELETE CASCADE,
                    stable_key       TEXT NOT NULL,
                    stat_fingerprint TEXT NOT NULL,
                    addon_info_raw   TEXT,
                    entries_blob     BLOB NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );
                """, tx);
        }
        else if (current == 2)
        {
            // v2 → v4：删除墓碑与 VPK 条目缓存。
            Execute("""
                CREATE TABLE IF NOT EXISTS mod_deletions (
                    installation_id INTEGER NOT NULL,
                    stable_key      TEXT NOT NULL,
                    epoch           INTEGER NOT NULL,
                    deleted_utc     TEXT NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );

                CREATE TABLE IF NOT EXISTS mod_vpk_cache (
                    installation_id  INTEGER NOT NULL REFERENCES installations(id) ON DELETE CASCADE,
                    stable_key       TEXT NOT NULL,
                    stat_fingerprint TEXT NOT NULL,
                    addon_info_raw   TEXT,
                    entries_blob     BLOB NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );
                """, tx);
        }
        else if (current == 3)
        {
            // v3 → v4：持久化 VPK 内部路径与 addoninfo 缓存，消除热扫描全量重开 VPK。
            Execute("""
                CREATE TABLE IF NOT EXISTS mod_vpk_cache (
                    installation_id  INTEGER NOT NULL REFERENCES installations(id) ON DELETE CASCADE,
                    stable_key       TEXT NOT NULL,
                    stat_fingerprint TEXT NOT NULL,
                    addon_info_raw   TEXT,
                    entries_blob     BLOB NOT NULL,
                    PRIMARY KEY (installation_id, stable_key)
                );
                """, tx);
        }

        Execute($"PRAGMA user_version={SchemaVersion};", tx);
        tx.Commit();
        _hasSchema = true;
    }

    /// <summary>
    /// 在共享库里分配一个持久化、单调递增的写入代数。
    /// 关键点：代数存在库文件里而不是内存里，所以进程重启不会把代数重置回去，
    /// 多个进程（探针 / 桌面）也不会各自从 1 开始互相踩。
    /// </summary>
    public long AllocateEpoch()
    {
        var conn = RequireWritableConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO meta (key, value) VALUES ('epoch', $seed)
            ON CONFLICT(key) DO UPDATE SET value = CAST(CAST(meta.value AS INTEGER) + 1 AS TEXT)
            RETURNING CAST(value AS INTEGER);
            """;
        cmd.Parameters.AddWithValue("$seed", DateTime.UtcNow.Ticks);
        var scalar = cmd.ExecuteScalar();
        return scalar is null or DBNull ? DateTime.UtcNow.Ticks : Convert.ToInt64(scalar);
    }

    /// <summary>取某个条目最近一次被删除时的代数；从未删除过返回 null。</summary>
    public long? GetDeletionEpoch(long installationId, string stableKey)
    {
        if (_connection is null || !_hasSchema)
        {
            return null;
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT epoch FROM mod_deletions WHERE installation_id = $inst AND stable_key = $key;";
        cmd.Parameters.AddWithValue("$inst", installationId);
        cmd.Parameters.AddWithValue("$key", stableKey);
        var scalar = cmd.ExecuteScalar();
        return scalar is null or DBNull ? null : Convert.ToInt64(scalar);
    }

    /// <summary>规范化安装根目录路径，与 <see cref="EnsureInstallation"/> 的唯一键保持完全一致。</summary>
    public static string NormalizeInstallRoot(string installRoot) =>
        GameInstallation.NormalizeInstallRoot(installRoot);

    /// <summary>
    /// 按安装根目录无写入查找已登记的安装记录 ID；未找到或库尚未初始化时返回 null。
    /// 复用与 <see cref="EnsureInstallation"/> 完全一致的规范化与精确匹配规则，绝不在只读路径触发写入或前缀匹配。
    /// </summary>
    public long? TryFindInstallationId(string? installRoot)
    {
        if (_connection is null || !_hasSchema || string.IsNullOrWhiteSpace(installRoot))
        {
            return null;
        }

        string normalized;
        try
        {
            normalized = NormalizeRoot(installRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM installations WHERE install_root = $root LIMIT 1;";
        cmd.Parameters.AddWithValue("$root", normalized);
        var scalar = cmd.ExecuteScalar();
        return scalar is null or DBNull ? null : Convert.ToInt64(scalar);
    }

    /// <summary>按安装对象无写入查找已登记的安装记录 ID。</summary>
    public long? TryFindInstallationId(GameInstallation? installation) =>
        installation is null ? null : TryFindInstallationId(installation.InstallRoot);

    /// <summary>登记或更新安装记录，返回其 id。</summary>
    public long EnsureInstallation(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var conn = RequireWritableConnection();
        var normalized = NormalizeRoot(installation.InstallRoot);
        var now = DateTimeOffset.UtcNow.ToString("O");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO installations (install_root, game_data_root, build_id, updated_utc)
            VALUES ($root, $data, $build, $now)
            ON CONFLICT(install_root) DO UPDATE SET
                game_data_root = excluded.game_data_root,
                build_id       = excluded.build_id,
                updated_utc    = excluded.updated_utc
            RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$root", normalized);
        cmd.Parameters.AddWithValue("$data", installation.GameDataRoot);
        cmd.Parameters.AddWithValue("$build", (object?)installation.BuildId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>只取增量比对需要的指纹、状态和预览路径。</summary>
    public IReadOnlyDictionary<string, KnownMod> LoadFingerprints(long installationId)
    {
        var result = new Dictionary<string, KnownMod>(StringComparer.Ordinal);
        if (_connection is null || !_hasSchema)
        {
            return result;
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT stable_key, stat_fingerprint, enabled, directory_digest, epoch, problem, display_name, source, preview_path
            FROM mods WHERE installation_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", installationId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(6);
            result[reader.GetString(0)] = new KnownMod(
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2) == 1,
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                Vpk.ValvePakVpkReader.CleanAddonTitle(name) != name,
                ReadModSource(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8));
        }

        return result;
    }

    internal void UpdatePreviewPath(long installationId, string stableKey, long epoch, string? preview, SqliteTransaction transaction)
    {
        using var cmd = RequireWritableConnection().CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE mods SET preview_path = $preview
            WHERE installation_id = $inst AND stable_key = $key AND epoch = $epoch;
            """;
        cmd.Parameters.AddWithValue("$preview", (object?)preview ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$inst", installationId);
        cmd.Parameters.AddWithValue("$key", stableKey);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 只更新启停状态。用于「文件没变、玩家只是在游戏里点了开关」这种高频场景，
    /// 避免为一个勾选框重解析整个 VPK。
    /// </summary>
    public void UpdateEnabled(long installationId, string stableKey, bool? enabled, SqliteTransaction? transaction = null)
    {
        var conn = RequireWritableConnection();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE mods SET enabled = $enabled, indexed_utc = $now
            WHERE installation_id = $inst AND stable_key = $key;
            """;
        cmd.Parameters.AddWithValue("$enabled", enabled is null ? DBNull.Value : (enabled.Value ? 1 : 0));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$inst", installationId);
        cmd.Parameters.AddWithValue("$key", stableKey);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 写入或更新一条 MOD（含成员）。
    /// 两道闸门：
    /// 1. 严格 <c>excluded.epoch &gt; mods.epoch</c> —— 同代重放不覆盖，旧代写入被拒。
    /// 2. 删除墓碑 —— 条目被删后，迟到的旧任务不能把它重新插回来。
    /// </summary>
    /// <param name="preserveEnabled">
    /// true 时保留库里已有的 enabled，不用这次解析出来的值覆盖。
    /// 用于 addonlist.txt 暂时读不全 / 半写的场景：宁可显示「本轮未知」，也不能把整库开关改错。
    /// </param>
    /// <returns>写入后的 mod 行 id；被任一道闸门拒绝时返回 -1。</returns>
    public long Upsert(
        long installationId,
        ModEntry mod,
        string statFingerprint,
        long epoch = 0,
        SqliteTransaction? transaction = null,
        bool preserveEnabled = false)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var tx = transaction;

        long modId;

        {
            var cmd = Reuse(ref _upsertMod, tx, """
                INSERT INTO mods (installation_id, stable_key, source, workshop_id, display_name,
                                  addon_list_key, shape, enabled, preview_path, problem,
                                  entry_count, has_missions, total_bytes, primary_path,
                                  stat_fingerprint, directory_digest, epoch, indexed_utc)
                SELECT $inst, $key, $source, $wid, $name, $alk, $shape, $enabled, $preview, $problem,
                       $entries, $missions, $bytes, $primary, $fp, $digest, $epoch, $now
                WHERE NOT EXISTS (
                    SELECT 1 FROM mod_deletions
                    WHERE installation_id = $inst AND stable_key = $key AND epoch >= $epoch
                )
                ON CONFLICT(installation_id, stable_key) DO UPDATE SET
                    source           = excluded.source,
                    workshop_id      = excluded.workshop_id,
                    display_name     = excluded.display_name,
                    addon_list_key   = excluded.addon_list_key,
                    shape            = excluded.shape,
                    enabled          = CASE WHEN $preserve = 1 THEN mods.enabled ELSE excluded.enabled END,
                    preview_path     = excluded.preview_path,
                    problem          = excluded.problem,
                    entry_count      = excluded.entry_count,
                    has_missions     = excluded.has_missions,
                    total_bytes      = excluded.total_bytes,
                    primary_path     = excluded.primary_path,
                    stat_fingerprint = excluded.stat_fingerprint,
                    directory_digest = excluded.directory_digest,
                    epoch            = excluded.epoch,
                    indexed_utc      = excluded.indexed_utc
                WHERE excluded.epoch > mods.epoch
                RETURNING id;
                """);
            cmd.Parameters.AddWithValue("$inst", installationId);
            cmd.Parameters.AddWithValue("$key", mod.StableKey);
            cmd.Parameters.AddWithValue("$source", mod.Source.ToString());
            cmd.Parameters.AddWithValue("$wid", (object?)mod.WorkshopId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$name", mod.DisplayName);
            cmd.Parameters.AddWithValue("$alk", (object?)mod.AddonListKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$shape", mod.Shape.ToString());
            cmd.Parameters.AddWithValue("$enabled", mod.Enabled is null ? DBNull.Value : (mod.Enabled.Value ? 1 : 0));
            cmd.Parameters.AddWithValue("$preserve", preserveEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$preview", (object?)mod.PreviewImagePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$problem", (object?)mod.Problem ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$entries", mod.Vpk?.EntryCount ?? 0);
            cmd.Parameters.AddWithValue("$missions", mod.Vpk?.HasMissions == true ? 1 : 0);
            cmd.Parameters.AddWithValue("$bytes", mod.TotalBytes);
            cmd.Parameters.AddWithValue("$primary", mod.Members.FirstOrDefault()?.AbsolutePath ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$fp", statFingerprint);
            cmd.Parameters.AddWithValue("$digest", (object?)mod.Vpk?.DirectoryDigest ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$epoch", epoch);
            cmd.Parameters.AddWithValue("$now", now);

            var scalar = cmd.ExecuteScalar();
            if (scalar is null || scalar is DBNull)
            {
                return -1;
            }

            modId = Convert.ToInt64(scalar);
        }

        {
            var del = Reuse(ref _clearMembers, tx, "DELETE FROM mod_members WHERE mod_id = $id;");
            del.Parameters.AddWithValue("$id", modId);
            del.ExecuteNonQuery();
        }

        foreach (var member in mod.Members)
        {
            var ins = Reuse(ref _insertMember, tx, """
                INSERT INTO mod_members (mod_id, relative_name, role, bytes, mtime_utc)
                VALUES ($id, $name, $role, $bytes, $mtime);
                """);
            ins.Parameters.AddWithValue("$id", modId);
            ins.Parameters.AddWithValue("$name", member.RelativeName);
            ins.Parameters.AddWithValue("$role", member.Role);
            ins.Parameters.AddWithValue("$bytes", member.Bytes);
            ins.Parameters.AddWithValue("$mtime", member.LastWriteUtc.ToString("O"));
            ins.ExecuteNonQuery();
        }

        return modId;
    }

    /// <summary>
    /// 删除磁盘上已不存在的条目，并留下墓碑。
    /// 墓碑让「删除之后迟到的旧任务」无法用 INSERT 把行重新插回来。
    /// </summary>
    public int Remove(long installationId, IEnumerable<string> stableKeys, long epoch = 0)
    {
        var conn = RequireWritableConnection();
        var removed = 0;
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var tx = conn.BeginTransaction();

        foreach (var key in stableKeys)
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM mods WHERE installation_id = $inst AND stable_key = $key;";
            del.Parameters.AddWithValue("$inst", installationId);
            del.Parameters.AddWithValue("$key", key);
            removed += del.ExecuteNonQuery();

            using var delCache = conn.CreateCommand();
            delCache.Transaction = tx;
            delCache.CommandText = "DELETE FROM mod_vpk_cache WHERE installation_id = $inst AND stable_key = $key;";
            delCache.Parameters.AddWithValue("$inst", installationId);
            delCache.Parameters.AddWithValue("$key", key);
            delCache.ExecuteNonQuery();

            using var tomb = conn.CreateCommand();
            tomb.Transaction = tx;
            tomb.CommandText = """
                INSERT INTO mod_deletions (installation_id, stable_key, epoch, deleted_utc)
                VALUES ($inst, $key, $epoch, $now)
                ON CONFLICT(installation_id, stable_key) DO UPDATE SET
                    epoch       = MAX(epoch, excluded.epoch),
                    deleted_utc = excluded.deleted_utc;
                """;
            tomb.Parameters.AddWithValue("$inst", installationId);
            tomb.Parameters.AddWithValue("$key", key);
            tomb.Parameters.AddWithValue("$epoch", epoch);
            tomb.Parameters.AddWithValue("$now", now);
            tomb.ExecuteNonQuery();
        }

        tx.Commit();
        return removed;
    }

    /// <summary>从库里读列表。默认按「启用优先、名称」排序，供首屏直接渲染。</summary>
    public IReadOnlyList<CachedMod> Query(
        long installationId,
        string? filter = null,
        ModSource? source = null,
        bool? enabled = null,
        int limit = 5000)
    {
        var mods = new List<CachedMod>();
        if (_connection is null || !_hasSchema)
        {
            return mods;
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.stable_key, m.source, m.workshop_id, m.display_name, m.addon_list_key,
                   m.shape, m.enabled, m.preview_path, m.problem, m.entry_count, m.has_missions,
                   m.total_bytes, m.primary_path, m.stat_fingerprint, m.directory_digest, m.epoch, m.indexed_utc
            FROM mods m
            WHERE m.installation_id = $inst
              AND ($filter IS NULL OR m.display_name LIKE $like ESCAPE '\' OR m.stable_key LIKE $like ESCAPE '\' OR m.addon_list_key LIKE $like ESCAPE '\')
              AND ($source IS NULL OR m.source = $source)
              AND ($enabled IS NULL OR m.enabled = $enabled)
            ORDER BY CASE WHEN m.enabled = 1 THEN 0 ELSE 1 END, m.display_name COLLATE NOCASE
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$inst", installationId);
        cmd.Parameters.AddWithValue("$filter", string.IsNullOrWhiteSpace(filter) ? DBNull.Value : filter);
        var literal = filter?.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal);
        cmd.Parameters.AddWithValue("$like", $"%{literal}%");
        cmd.Parameters.AddWithValue("$source", source is null ? DBNull.Value : source.ToString());
        cmd.Parameters.AddWithValue("$enabled", enabled is null ? DBNull.Value : (enabled.Value ? 1 : 0));
        cmd.Parameters.AddWithValue("$limit", limit);

        var ids = new List<(CachedMod Mod, long Id)>();

        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                ids.Add((ReadMod(reader), reader.GetInt64(0)));
            }
        }

        if (ids.Count == 0)
        {
            return mods;
        }

        var members = limit < 0 && string.IsNullOrWhiteSpace(filter) && source is null && enabled is null
            ? LoadMembers(null, installationId)
            : LoadMembers(ids.Select(i => i.Id).ToList(), installationId);
        foreach (var (mod, id) in ids)
        {
            mods.Add(members.TryGetValue(id, out var list)
                ? mod with { Members = list }
                : mod);
        }

        return mods;
    }

    /// <summary>从 SQLite 读取指定安装目录已缓存的 VPK 条目清单与 addoninfo（只读安全，不触发写入）。</summary>
    public Dictionary<string, CachedVpkEntryData> LoadVpkEntryCache(long installationId, bool includeEntries = true)
    {
        var result = new Dictionary<string, CachedVpkEntryData>(StringComparer.Ordinal);
        if (_connection is null || !_hasSchema)
        {
            return result;
        }

        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT stable_key, stat_fingerprint, addon_info_raw,
                       CASE WHEN $entries THEN entries_blob END
                FROM mod_vpk_cache
                WHERE installation_id = $inst;
                """;
            cmd.Parameters.AddWithValue("$inst", installationId);
            cmd.Parameters.AddWithValue("$entries", includeEntries);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var fp = reader.GetString(1);
                var addonInfo = reader.IsDBNull(2) ? null : reader.GetString(2);
                IReadOnlyList<VpkEntryRef> entries;
                try { entries = includeEntries ? DecompressEntriesBlob((byte[])reader.GetValue(3)) : []; }
                catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidCastException)
                {
                    // 一条损坏记录不影响其他 MOD；当前条目会重新读取并写回。
                    continue;
                }
                result[key] = new CachedVpkEntryData
                {
                    StableKey = key,
                    StatFingerprint = fp,
                    AddonInfoRaw = addonInfo,
                    Entries = entries,
                };
            }
        }
        catch
        {
            // 缓存表受损或旧只读库不含该表时优雅退回物理读取
        }

        return result;
    }

    internal void InvalidateEntryCache(long installationId, string stableKey, SqliteTransaction transaction)
    {
        using var command = RequireWritableConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM mod_vpk_cache WHERE installation_id = $inst AND stable_key = $key;";
        command.Parameters.AddWithValue("$inst", installationId);
        command.Parameters.AddWithValue("$key", stableKey);
        command.ExecuteNonQuery();
    }

    /// <summary>批量写入新解析的 VPK 条目清单与 addoninfo 缓存。</summary>
    public void SaveVpkEntryCache(long installationId, IReadOnlyList<CachedVpkEntryData> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0 || IsReadOnly || _connection is null || !_hasSchema)
        {
            return;
        }

        var conn = RequireWritableConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
                INSERT INTO mod_vpk_cache (installation_id, stable_key, stat_fingerprint, addon_info_raw, entries_blob)
                SELECT $inst, $key, $fp, $info, $blob
                WHERE $epoch IS NULL OR EXISTS (
                    SELECT 1 FROM mods WHERE installation_id = $inst AND stable_key = $key
                        AND epoch = $epoch AND stat_fingerprint = $fp)
                ON CONFLICT(installation_id, stable_key) DO UPDATE SET
                    stat_fingerprint = excluded.stat_fingerprint,
                    addon_info_raw   = excluded.addon_info_raw,
                    entries_blob     = excluded.entries_blob;
                """;
        foreach (var item in items)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$inst", installationId);
            cmd.Parameters.AddWithValue("$key", item.StableKey);
            cmd.Parameters.AddWithValue("$fp", item.StatFingerprint);
            cmd.Parameters.AddWithValue("$info", (object?)item.AddonInfoRaw ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$epoch", (object?)item.CapturedEpoch ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$blob", CompressEntriesBlob(item.Entries));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static byte[] CompressEntriesBlob(IReadOnlyList<VpkEntryRef> entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var sw = new StreamWriter(gz, new UTF8Encoding(false), entries.Count < 128 ? 1024 : 8192, leaveOpen: true))
        {
            foreach (var e in entries)
            {
                sw.Write(e.Path);
                sw.Write('\t');
                sw.Write(e.Crc32);
                sw.Write('\t');
                sw.Write(e.Length);
                sw.Write('\t');
                sw.WriteLine(e.PreloadHash ?? string.Empty);
            }
        }

        return ms.ToArray();
    }

    private static IReadOnlyList<VpkEntryRef> DecompressEntriesBlob(byte[] blob)
    {
        var list = new List<VpkEntryRef>();
        if (blob is null || blob.Length == 0) return list;

        using var ms = new MemoryStream(blob);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var sr = new StreamReader(gz, Encoding.UTF8);
        while (sr.ReadLine() is string line)
        {
            if (string.IsNullOrEmpty(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var crc)) continue;
            if (!uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var len)) continue;
            var preload = parts.Length >= 4 && !string.IsNullOrEmpty(parts[3]) ? parts[3] : null;
            list.Add(new VpkEntryRef
            {
                Path = parts[0],
                Crc32 = crc,
                Length = len,
                PreloadHash = preload,
            });
        }

        return list;
    }

    public IndexSummary Summarize(long installationId)
    {
        if (_connection is null || !_hasSchema)
        {
            return new IndexSummary();
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN source = 'Workshop' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN source = 'Local' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN enabled = 1 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN enabled IS NULL THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN problem IS NOT NULL THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(total_bytes), 0),
                   MAX(indexed_utc)
            FROM mods WHERE installation_id = $inst;
            """;
        cmd.Parameters.AddWithValue("$inst", installationId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return new IndexSummary();
        }

        return new IndexSummary
        {
            Total = reader.GetInt32(0),
            Workshop = reader.GetInt32(1),
            Local = reader.GetInt32(2),
            Enabled = reader.GetInt32(3),
            Unlisted = reader.GetInt32(4),
            Broken = reader.GetInt32(5),
            TotalBytes = reader.GetInt64(6),
            LastIndexedUtc = reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
        };
    }

    private Dictionary<long, List<CachedMember>> LoadMembers(IReadOnlyList<long>? modIds, long installationId)
    {
        var result = new Dictionary<long, List<CachedMember>>();
        if (_connection is null || modIds?.Count == 0) return result;
        if (modIds is null)
        {
            // The full-library scan can fetch the entire installation with one indexed join.
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT x.mod_id, x.relative_name, x.role, x.bytes, x.mtime_utc
                FROM mods AS m JOIN mod_members AS x ON x.mod_id = m.id
                WHERE m.installation_id = $inst;
                """;
            cmd.Parameters.AddWithValue("$inst", installationId);
            ReadMembers(cmd);
        }
        else
        {
            foreach (var chunk in Chunk(modIds, 400))
            {
                using var cmd = _connection.CreateCommand();
                var placeholders = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"SELECT mod_id, relative_name, role, bytes, mtime_utc FROM mod_members WHERE mod_id IN ({placeholders});";
                for (var i = 0; i < chunk.Count; i++) cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
                ReadMembers(cmd);
            }
        }

        void ReadMembers(SqliteCommand cmd)
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var modId = reader.GetInt64(0);
                if (!result.TryGetValue(modId, out var list))
                {
                    list = new List<CachedMember>();
                    result[modId] = list;
                }

                list.Add(new CachedMember
                {
                    RelativeName = reader.GetString(1),
                    Role = reader.GetString(2),
                    Bytes = reader.GetInt64(3),
                    LastWriteUtc = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                });
            }
        }

        return result;
    }

    private static CachedMod ReadMod(SqliteDataReader reader) => new()
    {
        StableKey = reader.GetString(1),
        Source = ReadModSource(reader.GetString(2)),
        WorkshopId = reader.IsDBNull(3) ? null : reader.GetString(3),
        DisplayName = Vpk.ValvePakVpkReader.CleanAddonTitle(reader.GetString(4)),
        AddonListKey = reader.IsDBNull(5) ? null : reader.GetString(5),
        Shape = Enum.TryParse<ModPackageShape>(reader.GetString(6), out var shape) ? shape : ModPackageShape.Unknown,
        Enabled = reader.IsDBNull(7) ? null : reader.GetInt32(7) == 1,
        PreviewPath = reader.IsDBNull(8) ? null : reader.GetString(8),
        Problem = reader.IsDBNull(9) ? null : reader.GetString(9),
        EntryCount = reader.GetInt32(10),
        HasMissions = reader.GetInt32(11) == 1,
        TotalBytes = reader.GetInt64(12),
        PrimaryPath = reader.IsDBNull(13) ? null : reader.GetString(13),
        StatFingerprint = reader.GetString(14),
        DirectoryDigest = reader.IsDBNull(15) ? null : reader.GetString(15),
        Epoch = reader.GetInt64(16),
        IndexedUtc = DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture),
    };

    private static ModSource ReadModSource(string value) =>
        Enum.TryParse<ModSource>(value, out var source) ? source : ModSource.Unknown;

    private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
        {
            yield return source.Skip(i).Take(size).ToList();
        }
    }

    private static string NormalizeRoot(string path) =>
        GameInstallation.NormalizeInstallRoot(path);

    private void Execute(string sql, SqliteTransaction? transaction = null)
    {
        using var cmd = _connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var cmd = _connection!.CreateCommand();
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    public SqliteTransaction BeginTransaction() => RequireWritableConnection().BeginTransaction();

    /// <summary>列出库里登记过的安装，最近更新的在前。</summary>
    public IReadOnlyList<(long Id, string InstallRoot, string? BuildId)> ListInstallations()
    {
        var result = new List<(long, string, string?)>();
        if (_connection is null || !_hasSchema)
        {
            return result;
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, install_root, build_id FROM installations ORDER BY updated_utc DESC;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return result;
    }

    public void Dispose()
    {
        try
        {
            _upsertMod?.Dispose();
            _clearMembers?.Dispose();
            _insertMember?.Dispose();
        }
        finally
        {
            try { _connection?.Dispose(); }
            finally { _writeLock.Dispose(); }
        }
    }
}
