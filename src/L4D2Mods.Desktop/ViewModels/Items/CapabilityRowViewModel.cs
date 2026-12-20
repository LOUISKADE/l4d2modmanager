using L4D2Mods.Infrastructure.Verification;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class CapabilityRowViewModel
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public required string Status { get; init; }
    public required bool Usable { get; init; }
    public required string Evidence { get; init; }
    public required string Note { get; init; }

    public string BadgeText => Usable ? "已实测可用" : "未实测 / 不可用";

    /// <summary>v3.0 语义徽标色调。</summary>
    public Tone BadgeTone => Usable ? Tone.Ok : Tone.Pending;

    public static CapabilityRowViewModel From(CapabilityStatus cap) => new()
    {
        Code = cap.Code,
        Name = cap.Name,
        Status = cap.State,
        Usable = cap.Promotable,
        Evidence = cap.Evidence,
        Note = cap.Detail ?? string.Empty,
    };
}
