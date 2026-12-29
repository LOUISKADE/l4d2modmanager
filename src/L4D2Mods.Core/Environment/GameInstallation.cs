namespace L4D2Mods.Core.Environment;

/// <summary>
/// 管理器对目标游戏配置目录的实际写入能力。以「实测」为准，不以路径推断。
/// </summary>
public enum WriteCapability
{
    Unknown = 0,
    Writable = 1,
    ReadOnly = 2,
}

/// <summary>游戏进程状态。仅凭进程存在不能判断是否在大厅或对局。</summary>
public enum GameRunState
{
    Unknown = 0,
    NotRunning = 1,
    Running = 2,
}

/// <summary>
/// 一份已定位的 L4D2 安装（F01 产物）。路径均为绝对路径，规范化由调用方负责。
/// </summary>
public sealed class GameInstallation
{
    // A scan owns its session check. Sharing the same physical folder does not
    // transfer permission to commit an operation started by another account.
    private Func<bool>? _sessionCheck;

    public GameInstallation WithSessionCheck(Func<bool> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var copy = (GameInstallation)MemberwiseClone();
        copy._sessionCheck = check;
        return copy;
    }

    public void VerifySessionForWrite()
    {
        if (_sessionCheck?.Invoke() == false)
            throw new IOException("Steam 账号已变化，请刷新并核对当前账号。");
    }

    /// <summary>Steam 库根，例如 <c>C:\Program Files (x86)\Steam</c>。</summary>
    public required string SteamLibraryRoot { get; init; }

    /// <summary>安装根，例如 <c>...\steamapps\common\Left 4 Dead 2</c>。</summary>
    public required string InstallRoot { get; init; }

    /// <summary>游戏数据根，例如 <c>...\Left 4 Dead 2\left4dead2</c>。</summary>
    public required string GameDataRoot { get; init; }

    /// <summary>appmanifest_550.acf 里的 installdir（原始值）。</summary>
    public required string InstallDirectoryName { get; init; }

    /// <summary>appmanifest_550.acf 里的 buildid。缺失表示清单不可读。</summary>
    public string? BuildId { get; init; }

    /// <summary>appmanifest 是否可读且 appid=550。</summary>
    public bool ManifestValid { get; init; }

    /// <summary>appmanifest_550.acf 的 LastOwner（SteamID64）。仅作低可信账号线索。</summary>
    public string? LastOwner { get; init; }

    public WriteCapability WriteCapability { get; init; } = WriteCapability.Unknown;

    /// <summary>写入能力探测失败时的具体原因（精确到路径与错误）。</summary>
    public string? WriteProblem { get; init; }

    /// <summary>该安装是否通过最低有效性检查（InstallRoot 与 GameDataRoot 均存在）。</summary>
    public bool IsUsable { get; init; }

    public string AddonsRoot => Path.Combine(GameDataRoot, "addons");

    public string WorkshopAddonsRoot => Path.Combine(AddonsRoot, "workshop");

    public string AddonListPath => Path.Combine(GameDataRoot, "addonlist.txt");

    /// <summary>用于互斥锁与去重的规范化键。</summary>
    public string NormalizedKey => Path.TrimEndingDirectorySeparator(InstallRoot)
        .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
        .ToUpperInvariant();

    /// <summary>
    /// 规范化游戏安装根目录路径（绝对路径、统一分隔符、去尾部分隔符、大写），
    /// 作为索引库安装记录与按目录隔离工作区状态的唯一键。
    /// </summary>
    public static string NormalizeInstallRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .ToUpperInvariant();
    }

    public override string ToString() => $"{InstallRoot} (build {BuildId ?? "unknown"})";
}

/// <summary>F01 的完整返回值：一个首选安装、全部候选、以及判定过程中的诊断信息。</summary>
public sealed record GameDetectionResult
{
    public required IReadOnlyList<GameInstallation> Candidates { get; init; }

    public GameInstallation? Preferred { get; init; }

    /// <summary>探测到的 Steam 根目录（自动发现失败时为 null）。</summary>
    public string? SteamRoot { get; init; }

    public GameRunState GameRunState { get; init; } = GameRunState.Unknown;

    /// <summary>账号可信度。无 Steam 登录时允许 Unknown，文件盘点照常可做。</summary>
    public required AccountScope Account { get; init; }

    /// <summary>人类可读的判定过程，用于 doctor 与脱敏诊断导出。</summary>
    public required IReadOnlyList<string> Diagnostics { get; init; }

    /// <summary>是否需要人工纠正（多安装、清单缺失、权限不足等）。</summary>
    public bool NeedsUserAttention => Preferred is null || Candidates.Count > 1 || !Preferred.IsUsable;
}
