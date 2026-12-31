using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;

namespace L4D2Mods.Infrastructure.Profiles;

/// <summary>The caller sees only its own confirmed switches. A missing snapshot is distinct from an empty one.</summary>
public sealed class AccountLibraryState
{
    internal AccountLibraryState(string path, string account, string? digest, string? owner,
        DateTimeOffset? savedAt, Dictionary<string, bool>? switches)
    {
        Path = path;
        Account = account;
        Digest = digest;
        HasKnownOwner = owner is not null;
        IsCurrentOwner = owner == account;
        SavedAt = savedAt;
        Switches = new ReadOnlyDictionary<string, bool>(switches ?? new(StringComparer.Ordinal));
    }

    internal string Path { get; }
    internal string Account { get; }
    internal string? Digest { get; }
    public bool IsOffline => Account == AccountWorkspaceStore.Offline;
    public bool HasKnownOwner { get; }
    public bool IsCurrentOwner { get; }
    public bool HasSavedSwitches => SavedAt.HasValue;
    public DateTimeOffset? SavedAt { get; }
    public IReadOnlyDictionary<string, bool> Switches { get; }

    public bool MatchesRevision(AccountLibraryState? other) =>
        other is not null && Account == other.Account && Digest == other.Digest &&
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Drafts and list history use DirectoryPath and their existing installation keys.
/// A single atomic document per physical installation holds ownership and all confirmed
/// switch snapshots. Reading it never adopts the shared addonlist or writes any files.
/// </summary>
public sealed class AccountWorkspaceStore
{
    internal const string Offline = "offline";
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Snapshot(DateTimeOffset SavedAt, Dictionary<string, bool> Switches);
    private sealed record Library(int Version, string Installation, long Revision, string Owner,
        Dictionary<string, Snapshot> Accounts);

    private readonly string _account;
    private readonly string _installation;
    private readonly string _accountsDirectory;
    private readonly string _librariesDirectory;
    private readonly string _file;
    public string DirectoryPath { get; }

    public AccountWorkspaceStore(string workDirectory, AccountScope account, string installRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        ArgumentNullException.ThrowIfNull(account);
        _account = account.IsActiveSession && !string.IsNullOrWhiteSpace(account.SteamId64)
            ? Hash("steam:" + account.SteamId64) : Offline;
        _installation = Hash(GameInstallation.NormalizeInstallRoot(installRoot));
        _accountsDirectory = Path.Combine(Path.GetFullPath(workDirectory), "accounts");
        DirectoryPath = Path.Combine(_accountsDirectory, _account);
        _librariesDirectory = Path.Combine(_accountsDirectory, "libraries");
        _file = Path.Combine(_librariesDirectory, _installation + ".json");
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public AccountLibraryState Read()
    {
        var (data, digest) = ReadLibrary();
        var saved = data?.Accounts.GetValueOrDefault(_account);
        return new(_file, _account, digest, data?.Owner, saved?.SavedAt, saved?.Switches);
    }

    /// <summary>Claim the shared installation without turning another player's disk state into a snapshot.</summary>
    public void ConfirmOwner(AccountLibraryState expected) => Commit(expected, null);

    public void Save(AccountLibraryState expected, IReadOnlyDictionary<string, bool> switches)
    {
        ArgumentNullException.ThrowIfNull(switches);
        var copy = new Dictionary<string, bool>(switches, StringComparer.Ordinal);
        if (copy.Keys.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("开关记录包含空 MOD 标识。", nameof(switches));
        Commit(expected, copy);
    }

    private void Commit(AccountLibraryState expected, Dictionary<string, bool>? switches)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Account != _account || !string.Equals(expected.Path, _file, StringComparison.OrdinalIgnoreCase))
            throw new IOException("账号或游戏安装已切换，请重新读取开关记录。");
        CheckDirectories();
        CheckPath(WriteLock.LockPathFor(_file), directory: false);
        CheckPath(WriteLock.OwnerPathFor(_file), directory: false);
        using var writer = WriteLock.TryAcquire(_file, "account-library");
        if (!writer.IsHeld) throw new IOException("账号开关记录正在使用或不可写，请稍后重试。");

        var (current, digest) = ReadLibrary();
        if (digest != expected.Digest) throw new IOException("账号开关记录已变化，请重新读取后确认。");
        if (switches is null && current?.Owner == _account) return;
        if (current?.Revision == long.MaxValue) throw new IOException("账号开关记录版本号异常，已保留原文件。");
        var accounts = current?.Accounts ?? new(StringComparer.Ordinal);
        if (switches is not null) accounts[_account] = new Snapshot(DateTimeOffset.UtcNow, switches);
        var data = new Library(1, _installation, (current?.Revision ?? 0) + 1, _account, accounts);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Options);
        if (bytes.Length > MaxBytes) throw new IOException("账号开关记录过大，已保留原文件。");

        var temp = _file + $".{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            // Recheck non-cooperating writers without deserializing every account a second time.
            using (var source = OpenLibrary())
            {
                if (source?.Length is <= 0 or > MaxBytes ||
                    (source is null ? null : Convert.ToHexString(SHA256.HashData(source))) != digest)
                    throw new IOException("账号开关记录在保存期间已变化。");
            }
            if (current is null) File.Move(temp, _file);
            else File.Replace(temp, _file, _file + ".bak");
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    private FileStream? OpenLibrary()
    {
        CheckDirectories();
        var backup = CheckPath(_file + ".bak", directory: false);
        if (CheckPath(_file, directory: false))
            return new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (backup) throw new IOException("账号开关记录主文件缺失，请先核对保留的备份。");
        return null;
    }

    private (Library? Data, string? Digest) ReadLibrary()
    {
        using var stream = OpenLibrary();
        if (stream is null) return (null, null);
        if (stream.Length is <= 0 or > MaxBytes) throw new IOException("账号开关记录大小异常。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        Library? data;
        try { data = JsonSerializer.Deserialize<Library>(bytes, Options); }
        catch (JsonException ex) { throw new IOException("账号开关记录损坏，已保留原文件。", ex); }

        if (data is not { Version: 1, Revision: > 0, Accounts: not null }
            || data.Installation != _installation || !IsAccountKey(data.Owner)
            || data.Accounts.Any(p => !IsAccountKey(p.Key) || p.Value?.Switches is null ||
                p.Value.SavedAt == default || p.Value.Switches.Keys.Any(string.IsNullOrWhiteSpace)))
            throw new IOException("账号开关记录不完整或不属于当前安装，已保留原文件。");
        return (data, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static bool IsAccountKey(string? key) =>
        key == Offline || key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);

    private void CheckDirectories()
    {
        CheckPath(_accountsDirectory, directory: true);
        CheckPath(DirectoryPath, directory: true);
        CheckPath(_librariesDirectory, directory: true);
    }

    private static bool CheckPath(string path, bool directory)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("账号存储路径已重定向或类型不匹配。");
        return true;
    }
}
