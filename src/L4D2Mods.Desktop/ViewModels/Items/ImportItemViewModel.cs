using L4D2Mods.Infrastructure.Packing;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class ImportItemViewModel
{
    public ImportItemViewModel(ImportItemPlan item, string? workshopId, string scope)
    {
        Key = item.Key;
        Title = item.Title;
        Action = item.Action;
        Reason = item.Reason;
        Bytes = item.Bytes;
        WorkshopId = workshopId;
        Scope = scope;
    }

    public string Key { get; }
    public string Title { get; }
    public ImportAction Action { get; }
    public string Reason { get; }
    public long Bytes { get; }
    public string? WorkshopId { get; }
    public string Scope { get; }

    public bool CanOpenWorkshop => !string.IsNullOrWhiteSpace(WorkshopId);

    public string ActionText => Action switch
    {
        ImportAction.Reuse => "本地复用",
        ImportAction.ImportFile => "随包导入",
        ImportAction.NeedDownload => "需工坊订阅",
        ImportAction.VersionDiffers => "版本不同",
        ImportAction.Blocked => "超过上限",
        _ => Action.ToString(),
    };

    /// <summary>v3.0 语义动作色调。</summary>
    public Tone ActionTone => Action switch
    {
        ImportAction.Reuse => Tone.Ok,
        ImportAction.ImportFile => Tone.Patched,
        ImportAction.NeedDownload => Tone.Pending,
        ImportAction.VersionDiffers or ImportAction.Blocked => Tone.Danger,
        _ => Tone.Neutral,
    };

    public string SizeText => Bytes > 0 ? $"{Bytes / 1024.0 / 1024.0:F1} MB" : "-";
}
