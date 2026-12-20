namespace L4D2Mods.Desktop.ViewModels;

public sealed class PendingSyncItemViewModel
{
    public bool RegisterNewSubscription { get; init; }
    public required string WorkshopId { get; init; }
    public required string Title { get; init; }
    public required string KindText { get; init; }
    public long SizeBytes { get; init; }
    public L4D2Mods.Infrastructure.Steam.WorkshopItemMetadata? Metadata { get; set; }
    public bool HasDirectUrl { get; init; }

    /// <summary>v3.0 语义色调（远端待同步 / 待更新统一 Pending）。</summary>
    public Tone KindTone => Tone.Pending;

    public string SizeText => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / 1024.0 / 1024.0:F1} MB"
        : SizeBytes >= 1024 ? $"{SizeBytes / 1024.0:F0} KB" : "-";
}
