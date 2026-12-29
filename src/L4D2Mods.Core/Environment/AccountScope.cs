using System.Globalization;

namespace L4D2Mods.Core.Environment;

/// <summary>账号线索的可信度。管理器不读取 Steam 登录凭证，只观察本机可验证的痕迹。</summary>
public enum AccountConfidence
{
    Unknown = 0,
    Low = 1,
    /// <summary>本机证据。是否核对过正在运行的客户端，另见 AccountScope.IsActiveSession。</summary>
    Medium = 2,
    /// <summary>通过 Steamworks 登录状态与 GetSteamID 核对的账号。</summary>
    High = 3,
}

/// <summary>
/// 当前解析到的账号范围。账号未知时，文件盘点仍然可用；
/// 但未知账号的订阅结论绝不能写进已知账号的账本。
/// </summary>
public sealed record AccountScope
{
    // Individual account, public universe, desktop instance. The low DWORD is the account ID.
    public const ulong IndividualIdBase = 76561197960265728UL;
    private readonly bool _activeClient;

    public string? SteamId64 { get; init; }

    public AccountConfidence Confidence { get; init; } = AccountConfidence.Unknown;

    /// <summary>证据来源，例如 <c>loginusers.vdf:MostRecent</c>、<c>appmanifest_550.LastOwner</c>。</summary>
    public string Evidence { get; init; } = string.Empty;

    public static AccountScope Unknown(string evidence) => new() { Evidence = evidence };

    public bool IsKnown => TryGetAccountId32(out _);

    /// <summary>已核对本地活动客户端，或已由 Steamworks 确认。前者不保证在线，不能代替云操作的实时复核。</summary>
    public bool IsActiveSession
    {
        get => IsKnown && (_activeClient || Confidence == AccountConfidence.High);
        init => _activeClient = value;
    }

    public bool TryGetAccountId32(out uint accountId)
    {
        accountId = 0;
        if (Confidence is not (AccountConfidence.Medium or AccountConfidence.High) ||
            SteamId64 is not { Length: 17 } ||
            !ulong.TryParse(SteamId64, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= IndividualIdBase || id > IndividualIdBase + uint.MaxValue) return false;

        accountId = (uint)(id - IndividualIdBase);
        return true;
    }

    public override string ToString() =>
        IsKnown ? $"Steam ({Confidence})" : $"unknown ({Confidence})";
}
