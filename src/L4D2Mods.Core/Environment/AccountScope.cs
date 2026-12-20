namespace L4D2Mods.Core.Environment;

/// <summary>账号线索的可信度。管理器不读取 Steam 登录凭证，只观察本机可验证的痕迹。</summary>
public enum AccountConfidence
{
    Unknown = 0,
    Low = 1,
    /// <summary>多个历史线索一致。仍属「本机推断」，不能等同于当前会话登录的账号。</summary>
    Medium = 2,
    /// <summary>保留给将来通过 Steam 会话内 API（如 GetSteamID）取得的确认结果。当前实现不会产出。</summary>
    High = 3,
}

/// <summary>
/// 当前解析到的账号范围。账号未知时，文件盘点仍然可用；
/// 但未知账号的订阅结论绝不能写进已知账号的账本。
/// </summary>
public sealed record AccountScope
{
    public string? SteamId64 { get; init; }

    public AccountConfidence Confidence { get; init; } = AccountConfidence.Unknown;

    /// <summary>证据来源，例如 <c>loginusers.vdf:MostRecent</c>、<c>appmanifest_550.LastOwner</c>。</summary>
    public string Evidence { get; init; } = string.Empty;

    public static AccountScope Unknown(string evidence) => new() { Evidence = evidence };

    public bool IsKnown => Confidence >= AccountConfidence.Medium && !string.IsNullOrEmpty(SteamId64);

    public override string ToString() =>
        IsKnown ? $"{SteamId64} ({Confidence})" : $"unknown ({Confidence})";
}
