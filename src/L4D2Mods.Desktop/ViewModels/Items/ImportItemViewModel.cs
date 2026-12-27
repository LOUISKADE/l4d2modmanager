using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace L4D2Mods.Desktop.ViewModels;

public sealed class ImportItemViewModel : ObservableObject
{
    public ImportItemViewModel(ImportItemPlan item, string? workshopId, string scope)
    {
        Key = item.Key;
        Title = item.Title;
        Action = item.Action;
        _reason = item.Reason;
        _settingConflict = item.HasSettingConflict;
        _payloadConflict = item.HasPayloadConflict;
        _hasDigest = !string.IsNullOrWhiteSpace(item.PackSha256);
        Bytes = item.Bytes;
        WorkshopId = workshopId;
        Scope = scope;
    }

    public string Key { get; }
    public string Title { get; }
    public ImportAction Action { get; }
    private readonly string _reason;
    private readonly bool _settingConflict;
    private readonly bool _payloadConflict;
    private readonly bool _hasDigest;
    public string Reason => !Loc.IsEnglish ? _reason : Action switch
    {
        ImportAction.Reuse when !_hasDigest => "Found by name. Content has not been verified.",
        ImportAction.Reuse => "Existing local file matched. No copy needed.",
        ImportAction.ImportFile => "The pack contains the missing files.",
        ImportAction.NeedDownload => "Missing locally and not included in this pack.",
        ImportAction.VersionDiffers => "The local version differs and will be preserved.",
        ImportAction.Blocked when _settingConflict => "Conflicting settings for the same local file. Its current state will be kept.",
        ImportAction.Blocked when _payloadConflict => "Different payloads target the same file. Conflicting files were blocked.",
        _ => "Import blocked. Check the size limit and file access.",
    };
    internal void RefreshLabels()
    {
        OnPropertyChanged(nameof(Reason));
        OnPropertyChanged(nameof(ActionText));
    }
    public long Bytes { get; }
    public string? WorkshopId { get; }
    public string Scope { get; }

    public bool CanOpenWorkshop => !string.IsNullOrWhiteSpace(WorkshopId);

    public string ActionText => Action switch
    {
        ImportAction.Reuse => Loc.Pick("本地复用", "Reuse"),
        ImportAction.ImportFile => Loc.Pick("随包导入", "Install"),
        ImportAction.NeedDownload => Loc.Pick("缺少文件", "Missing"),
        ImportAction.VersionDiffers => Loc.Pick("版本不同", "Different"),
        ImportAction.Blocked => Loc.Pick("已阻止", "Blocked"),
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

    public string SizeText => Bytes switch
    {
        <= 0 => "—",
        < 1024 => $"{Bytes} B",
        < 1024 * 1024 => $"{Bytes / 1024d:F1} KB",
        _ => $"{Bytes / 1048576d:F1} MB",
    };
}
