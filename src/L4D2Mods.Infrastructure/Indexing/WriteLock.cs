using System.Text;

namespace L4D2Mods.Infrastructure.Indexing;

/// <summary>
/// 索引库的单写入者锁。
///
/// 规则（外部审查第二轮第 ③ 条要求「必须现在明确谁能写」）：
/// - 同一时刻只有一个进程持有写锁；拿到锁的才能 <c>Upsert</c> / <c>Remove</c>。
/// - 拿不到锁的进程转只读：可以查询、可以显示，但不迁移、不刷新、不写状态。
/// - 锁是操作系统级独占句柄（<see cref="FileShare.None"/>），进程崩溃时由系统释放，
///   不会留下需要手工清理的死锁。
///
/// 实现上分两个文件：
/// - <c>*.writer.lock</c> 是独占句柄，只承担互斥语义；
/// - <c>*.writer.owner</c> 是可读的持有者信息，独占时也能被别的进程读到，
///   方便在报错里直接告诉用户「是谁占着」。
/// </summary>
public sealed class WriteLock : IDisposable
{
    private FileStream? _stream;
    private Mutex? _targetLease;
    private readonly string _lockPath;
    private readonly string _ownerPath;
    private readonly string _ownerInfo;

    private WriteLock(FileStream? stream, string lockPath, string ownerPath, string ownerInfo)
    {
        _stream = stream;
        _lockPath = lockPath;
        _ownerPath = ownerPath;
        _ownerInfo = ownerInfo;
    }

    public bool IsHeld => _stream is not null;

    public string LockPath => _lockPath;

    /// <summary>持锁者信息；未持锁时是当前读到的持有者描述（可能为空）。</summary>
    public string OwnerInfo => _ownerInfo;

    public static string LockPathFor(string databasePath) => databasePath + ".writer.lock";

    public static string OwnerPathFor(string databasePath) => databasePath + ".writer.owner";

    // Keep the workspace file lock for older clients. A second, nonblocking lease also
    // serializes writers from different data roots in the same Windows session. The
    // named object's lifetime is the lease: no thread ownership, waits or lock files in the game.
    private static string TargetName(string targetPath)
    {
        var normalized = Path.GetFullPath(targetPath).Replace('/', '\\').ToUpperInvariant();
        var key = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return @"Local\Safehouse.AddonList." + Convert.ToHexString(key);
    }

    internal static bool TryInspectTarget(string workspacePath, string targetPath, out string? ownerInfo)
    {
        if (TryInspectHolder(workspacePath, out ownerInfo)) return true;
        try
        {
            if (!Mutex.TryOpenExisting(TargetName(targetPath), out var lease)) return false;
            lease.Dispose();
            ownerInfo = "其他工作区正在更新此游戏清单";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            ownerInfo = "无法核对配置锁";
            return true;
        }
    }

    internal static WriteLock TryAcquireForTarget(string workspacePath, string owner, string targetPath)
    {
        var gate = TryAcquire(workspacePath, owner);
        if (!gate.IsHeld) return gate;
        try
        {
            gate._targetLease = new Mutex(false, TargetName(targetPath), out var created);
            if (created) return gate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or WaitHandleCannotBeOpenedException or NotSupportedException)
        {
            gate.Dispose();
            return new WriteLock(null, gate.LockPath, gate._ownerPath, "无法核对目标锁：" + ex.GetType().Name);
        }
        gate.Dispose();
        return new WriteLock(null, gate.LockPath, gate._ownerPath, "其他工作区正在更新此游戏清单");
    }

    /// <summary>尝试取得写锁。失败返回一个 <see cref="IsHeld"/> 为 false 的实例（不抛异常）。</summary>
    public static WriteLock TryAcquire(string databasePath, string owner)
    {
        var lockPath = LockPathFor(databasePath);
        var ownerPath = OwnerPathFor(databasePath);

        var directory = Path.GetDirectoryName(Path.GetFullPath(lockPath));
        var ownerInfo = $"{owner}|pid={System.Environment.ProcessId}|{DateTimeOffset.Now:O}";

        try
        {
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            TryWriteOwner(ownerPath, ownerInfo);
            return new WriteLock(stream, lockPath, ownerPath, ownerInfo);
        }
        catch (IOException)
        {
            return new WriteLock(null, lockPath, ownerPath, TryReadOwner(ownerPath));
        }
        catch (UnauthorizedAccessException)
        {
            return new WriteLock(null, lockPath, ownerPath, TryReadOwner(ownerPath));
        }
    }

    /// <summary>
    /// 纯只读探测目标锁文件当前是否被其他进程持有。
    /// 锁文件不存在时直接返回 false，绝不新建锁文件或改写 owner 文件。
    /// </summary>
    public static bool TryInspectHolder(string targetPath, out string? ownerInfo)
    {
        var lockPath = LockPathFor(targetPath);
        var ownerPath = OwnerPathFor(targetPath);

        if (!File.Exists(lockPath))
        {
            ownerInfo = null;
            return false;
        }

        try
        {
            using var probe = new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            ownerInfo = null;
            return false;
        }
        catch (FileNotFoundException)
        {
            ownerInfo = null;
            return false;
        }
        catch (IOException)
        {
            ownerInfo = TryReadOwner(ownerPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            ownerInfo = TryReadOwner(ownerPath);
            return true;
        }
    }

    private static void TryWriteOwner(string ownerPath, string info)
    {
        try
        {
            using var stream = new FileStream(ownerPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes(info);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            // 信息文件写不进去不影响互斥本身
        }
    }

    private static string TryReadOwner(string ownerPath)
    {
        try
        {
            if (!File.Exists(ownerPath))
            {
                return "(无持有者信息)";
            }

            using var stream = new FileStream(ownerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd().Trim();
            return string.IsNullOrEmpty(text) ? "(持有者信息为空)" : text;
        }
        catch
        {
            return "(无法读取持有者信息)";
        }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
        {
            return;
        }

        // 在仍持有独占句柄时清空 owner 信息，避免释放后删除其他进程刚抢到的锁文件（竞态）。
        _targetLease?.Dispose();
        TryWriteOwner(_ownerPath, string.Empty);

        try
        {
            stream.Dispose();
        }
        catch
        {
            // 忽略
        }
    }
}
