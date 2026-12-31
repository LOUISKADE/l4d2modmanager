using L4D2Mods.Desktop.Services;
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

    public override string ToString() => $"{Name} · {BadgeText}";

    public string? CustomBadgeText { get; init; }
    public Tone? CustomBadgeTone { get; init; }
    public string? ActionLabel { get; init; }
    public System.Windows.Input.ICommand? ActionCommand { get; init; }
    public bool HasAction => ActionCommand is not null && !string.IsNullOrWhiteSpace(ActionLabel);

    public string BadgeText => !string.IsNullOrWhiteSpace(CustomBadgeText)
        ? CustomBadgeText
        : (Usable ? Loc.Pick("已就绪", "Ready") : Loc.Pick("需注意", "Attention"));

    /// <summary>语义徽标色调。</summary>
    public Tone BadgeTone => CustomBadgeTone ?? (Usable ? Tone.Ok : Tone.Pending);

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
