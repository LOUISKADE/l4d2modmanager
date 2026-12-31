using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Infrastructure.Operations;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class RecoveryCandidateViewModel
{
    public RecoveryCandidateViewModel(RecoveryItemPresentation presentation)
    {
        Presentation = presentation;
    }

    public RecoveryItemPresentation Presentation { get; }
    public RecoveryCandidate Candidate => Presentation.Candidate;

    public string OperationId => Candidate.OperationId;
    public string KindBadgeText => Presentation.KindBadgeText;
    public string StatusBadgeText => Presentation.StatusBadgeText;

    /// <summary>v3.0 语义状态色调。</summary>
    public Tone StatusTone => Candidate.Status switch
    {
        RecoveryItemStatus.Recoverable => Tone.Pending,
        RecoveryItemStatus.CleanupOnly => Tone.Patched,
        RecoveryItemStatus.ExternalModified or RecoveryItemStatus.IncompleteOrCorrupted => Tone.Danger,
        RecoveryItemStatus.Completed => Tone.Ok,
        _ => Tone.Neutral,
    };

    /// <remarks>v3.0 过渡遗留属性（Phase 3 删除），新视图请改用 <see cref="StatusTone"/>。</remarks>
    public string StatusBadgeBg => Presentation.StatusBadgeBg;

    /// <remarks>v3.0 过渡遗留属性（Phase 3 删除），新视图请改用 <see cref="StatusTone"/>。</remarks>
    public string StatusBadgeFg => Presentation.StatusBadgeFg;

    public string ActionButtonText => Candidate.CanArchive
        ? Services.Loc.Pick("核对并归档", "Review and archive") : Presentation.ActionButtonText;
    public bool CanConfirmAction => Candidate.CanArchive || Presentation.CanConfirmAction;
    public bool HasMergedChildConfig => Presentation.HasMergedChildConfig;
    public string MergedChildNotice => Presentation.MergedChildNotice;
    public string Summary => Presentation.DisplaySummary ?? Candidate.Summary;
    public string DetailText => Presentation.DetailText;
    public string StageText => string.IsNullOrWhiteSpace(Candidate.Stage) ? "-" : Candidate.Stage!;
    public string StartedText => Candidate.StartedUtc is DateTimeOffset utc
        ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : Services.Loc.Pick("时间未知", "Time unknown");
}
