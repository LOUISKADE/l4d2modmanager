using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private WorkshopListReview _listReview = new(0);
    private bool _listReviewNeedsRefresh;
    private bool _listReviewDismissed;

    public bool HasWorkshopListNotice => !_listReviewDismissed && (_listReview.MissingCount > 0 ||
        _listReview.HasExternalChoices || _listReview.MissingOverride);
    public string ReviewListButtonText => _listReview.HasOrderChange
        ? Loc.Pick("核对清单", "Review list") : _listReview.SwitchedOnCount > 0
        ? Loc.Pick("核对启用项", "Review enabled items") : Loc.Pick("核对缺项", "Review missing entries");
    public bool CanReviewWorkshopRepair => _listReview.Repair is not null && !_listReviewNeedsRefresh &&
        CanRefreshFromNotice && !IsReadOnlyMode && !HasPendingChanges;
    public string WorkshopListNotice
    {
        get
        {
            var missing = _listReview.MissingCount;
            if (_listReview.MissingOverride && missing == 0)
            {
                if (IsGameRunning || IsLaunchPending)
                    return Loc.Pick("游戏清单不再列出本地覆盖包。请等待游戏返回菜单，退出后再刷新。",
                        "The local override is no longer listed. Wait for the menu, exit and refresh.");
                return CanReviewWorkshopRepair
                    ? Loc.Pick("覆盖包仍在，清单缺少登记。可核对上次开关，并在 MOD 详情里检查补丁信息。",
                        "The override still exists but is unlisted. Review its last switch and check the patch information in the library.")
                    : Loc.Pick("本地覆盖包未登记。请刷新并在 MOD 详情中核对开关及补丁信息。",
                        "Local override unlisted. Refresh, then check the switch and patch information in the library.");
            }
            if (_listReview.HasOrderChange)
            {
                var orderIntro = _listReview.SwitchedOnCount > 0
                    ? Loc.Pick($"工坊顺序变了，另有 {_listReview.SwitchedOnCount} 项重新启用。", $"Workshop order changed and {_listReview.SwitchedOnCount} items turned back on. ")
                    : Loc.Pick("已启用的工坊项目顺序发生变化。", "The order of active Workshop items changed. ");
                return orderIntro + (CanReviewWorkshopRepair
                    ? Loc.Pick("可对照上次清单，或在冲突页选择同名资源。", "Review the previous list or choose matching resources in Conflicts.")
                    : Loc.Pick("请在游戏退出后刷新并核对草稿。", "Refresh and check your draft after exiting the game."));
            }
            if (_listReview.SwitchedOnCount is > 0 and var changed)
            {
                var message = Loc.Pick($"有 {changed} 个原本停用的 MOD 变成了启用。", $"{changed} previously disabled mods are now enabled. ");
                if (IsGameRunning || IsLaunchPending)
                    return message + Loc.Pick("请先核对附加内容，正常退出后再处理。", "Check Add-ons before playing and review after exiting.");
                return message + (_listReviewNeedsRefresh || _listReview.Repair is null
                    ? Loc.Pick("请刷新后核对开关。", "Refresh to review changes.")
                    : HasPendingChanges ? Loc.Pick("请先处理草稿，再核对开关。", "Review your draft first.")
                    : Loc.Pick("请在下次进关前核对。", "Check the list before playing again."));
            }
            if (IsGameRunning || IsLaunchPending)
                return Loc.Pick($"工坊清单还缺 {missing} 项。请等待附加内容全部加载，再按「完成」或进关，避免已停用项重新启用。",
                    $"{missing} Workshop entries are missing. Wait for Add-ons to finish loading before selecting Done or starting a map. Disabled items could turn back on.");
            var intro = Loc.Pick($"清单未列出 {missing} 个工坊包，不能据此判定已停用。", $"{missing} Workshop files are unlisted. They may still be active. ");
            if (_listReviewNeedsRefresh)
                return intro + Loc.Pick("请先刷新，核对退出后的清单。", "Refresh to check the list saved on exit.");
            if (CanReviewWorkshopRepair)
                return intro + Loc.Pick("可对照上次完整清单补齐。", "Compare with the last complete list.");
            if (HasPendingChanges && _listReview.Repair is not null)
                return intro + Loc.Pick("请先处理草稿，再核对缺项。", "Review your draft before restoring entries.");
            return intro + Loc.Pick("请在游戏主菜单等候工坊加载，查看附加内容后正常退出并刷新。",
                "Wait for the Workshop at the main menu, check Add-ons, quit normally and refresh.");
        }
    }

    private void NotifyWorkshopListReview()
    {
        OnPropertyChanged(nameof(HasWorkshopListNotice));
        OnPropertyChanged(nameof(ReviewListButtonText));
        OnPropertyChanged(nameof(CanReviewWorkshopRepair));
        OnPropertyChanged(nameof(WorkshopListNotice));
        OnPropertyChanged(nameof(CanRefreshFromNotice));
        OnPropertyChanged(nameof(ShowExternalRefresh));
        SyncExternalWatchProperties();
    }

    private void SetWorkshopListReview(WorkshopListReview review, bool needsRefresh)
    {
        _listReview = review;
        _listReviewDismissed = false;
        _listReviewNeedsRefresh = needsRefresh;
        if (review.HistoryUnavailable)
            DiagnosticLogs.Add(Loc.Pick("无法读取或更新本机工坊清单记录。游戏配置未改动。",
                "Workshop list history is unavailable. Game settings were not changed."));
        NotifyWorkshopListReview();
    }

    [RelayCommand]
    private void DismissWorkshopListNotice()
    {
        if (!HasWorkshopListNotice) return;
        _watchNotification.DismissListChange();
        _listReviewDismissed = true;
        NotifyWorkshopListReview();
    }

    internal async Task ReviewWorkshopListAfterExitAsync(CancellationToken ct)
    {
        var game = _installation;
        var baseline = _baselineDocument;
        if (game is null || baseline is null || !HasTrustedSnapshot || IsBusy) return;
        var mods = _allMods.Select(m => m.Mod).ToArray();
        var (document, review) = await Task.Run(() =>
        {
            var current = new AddonListReader().Read(game.AddonListPath);
            return (current, new WorkshopListContinuity(_workDirectory).Inspect(game, current, mods, rememberComplete: false));
        }, ct);
        if (!ct.IsCancellationRequested && ReferenceEquals(game, _installation) && ReferenceEquals(baseline, _baselineDocument)
            && !IsBusy && !IsGameRunning)
            SetWorkshopListReview(review, document.Sha256 != baseline.Sha256);
    }

    [RelayCommand]
    private async Task ReviewWorkshopRepairAsync()
    {
        var game = _installation;
        var preview = _listReview;
        if (game is null || IsBusy || !CanReviewWorkshopRepair || preview.Repair is not { } edit) return;
        var on = edit.Changes.Count(x => x.To);
        var off = edit.Changes.Count - on;
        var time = preview.CapturedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        var drift = preview.HasExternalChoices;
        var keys = string.Join("\n", edit.Changes.Select(x => $"{(x.To ? "1" : "0")}   {x.Key}"));
        var order = string.Join("\n", preview.RestoredOrder.Select((key, i) => $"{i + 1}. {key}"));
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = preview.MissingOverride ? Loc.Pick("核对本地覆盖包", "Review local override")
                : preview.HasOrderChange ? Loc.Pick("核对清单顺序", "Review list order")
                : drift ? Loc.Pick("核对重新启用的 MOD", "Review re-enabled mods")
                          : Loc.Pick("核对工坊清单缺项", "Review missing Workshop entries"),
            Message = preview.MissingOverride ? Loc.Pick(
                $"本地覆盖包仍在原位置。将备份清单，参照 {time} 的记录补回一行，开关设为{(on > 0 ? "启用" : "停用")}。其他条目不变。若补丁缺少说明文件，建议在 MOD 详情中补齐。",
                $"Back up the list and restore one entry for the local override using the reference from {time}. Set it {(on > 0 ? "on" : "off")}. Other entries stay unchanged. Check for missing patch information in the library.")
                : preview.HasOrderChange ? Loc.Pick(
                $"将参照 {time} 的清单，恢复两次都启用的工坊项目的相对顺序，其他位置不动。同时将 {off} 个重新启用的条目改回停用。游戏再次挂载时可能重排。若想沿用当前选择，请保留现状。",
                $"Restore the relative order from {time} for Workshop items active in both lists, keeping other slots fixed. Turn {off} re-enabled entries back off. The game may reorder them again. Choose Keep to accept the current list.")
                : drift ? Loc.Pick(
                $"本库 {time} 的清单中，以下 {off} 项原为停用。提前离开正在加载的附加内容页可能触发这种变化。可备份后只停用列出的项目，保留当前顺序和其他开关。若这是你自己的选择，可保留现状并更新本机对照记录。",
                $"{off} items were off in this library at {time}. Leaving Add-ons while it is loading can cause this. Back up and disable only the listed items, preserving order and other choices. If intentional, keep the current list as your new reference.")
                : Loc.Pick(
                    $"参照本库 {time} 的完整记录，按原顺序补回 {edit.Changes.Count} 项。启用 {on} 项，无法加载的 {off} 项写为停用。现有条目的开关和相对顺序保持不变。\n\n将先备份 addonlist.txt，可撤销。不会更改工坊订阅或 VPK 文件。",
                    $"Use this library’s complete list from {time} to add {edit.Changes.Count} missing entries in order. Enable {on} and mark {off} unreadable entries off. Existing choices and relative order stay intact.\n\nA backup supports Undo. Subscriptions and VPK files stay unchanged."),
            DetailText = (keys.Length == 0 ? "" : Loc.Pick("拟写入值（1 启用，0 停用）\n", "Proposed values (1 on, 0 off)\n") + keys)
                + (order.Length == 0 ? "" : Loc.Pick("\n拟恢复顺序\n", "\nProposed order\n") + order),
            PrimaryButtonText = preview.HasOrderChange ? Loc.Pick("备份并恢复", "Back up and restore")
                : drift ? Loc.Pick("备份并停用", "Back up and disable") : Loc.Pick("备份并补齐", "Back up and restore"),
            SecondaryButtonText = drift ? Loc.Pick("保留现状", "Keep current list") : null,
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
        });
        if (choice != ConfirmResult.Primary && !(drift && choice == ConfirmResult.Secondary)) return;
        if (!CanReviewWorkshopRepair || IsBusy || !ReferenceEquals(game, _installation)
            || !ReferenceEquals(preview, _listReview)) return;
        var guard = _targetGuard.ValidateGameMutation("补齐工坊清单", requireBaselineMatch: true);
        if (!guard.Allowed || guard.Installation is null)
        {
            ShowLocalizedToast(guard.Reason ?? "当前无法补齐清单，请刷新。", "Cannot restore the list. Refresh and retry.", "warning");
            return;
        }
        var mods = _allMods.Select(m => m.Mod).ToArray();
        var lease = BeginBusy("workshop-list", Loc.Pick("正在复查清单与本地工坊文件…", "Checking Workshop files and list…"));
        try
        {
            if (choice == ConfirmResult.Secondary)
            {
                var accepted = await Task.Run(() =>
                {
                    var current = new AddonListReader().Read(game.AddonListPath);
                    if (current.Sha256 != edit.BaselineSha256) return false;
                    var review = new WorkshopListContinuity(_workDirectory).Inspect(game, current, mods,
                        rememberComplete: true, acknowledgedDigest: current.Sha256);
                    return !review.HistoryUnavailable && !review.HasExternalChoices && !review.MissingOverride &&
                        review.MissingCount == 0 && new AddonListReader().Read(current.Path).Sha256 == current.Sha256;
                });
                if (accepted)
                {
                    SetWorkshopListReview(new(0), needsRefresh: false);
                    ShowLocalizedToast("已将当前清单作为对照，游戏文件未改动。", "Reference updated. Game files unchanged.", "info");
                }
                else ShowLocalizedToast("对照记录未更新，请刷新重试。", "Could not update the reference. Refresh and retry.", "warning");
                return;
            }
            var result = await Task.Run(() =>
            {
                var current = new AddonListReader().Read(game.AddonListPath);
                if (current.Sha256 != edit.BaselineSha256) return null;
                var fresh = new WorkshopListContinuity(_workDirectory).Inspect(game, current, mods, rememberComplete: false);
                if (fresh.Repair is null || fresh.Repair.NewSha256 != edit.NewSha256) return null;
                return new AddonListApplier(_workDirectory).Apply(game, fresh.Repair, requireGameStopped: true);
            });
            if (result is null)
            {
                ShowLocalizedToast("清单或文件已变化，未写入。请刷新后重新核对。", "The list or files changed. Nothing was written. Refresh and review.", "warning");
                return;
            }
            if (!result.Success)
            {
                ShowOperationError("清单补齐失败", "Could not restore entries.", result.Error);
                return;
            }
            _targetGuard.RecordLastJournal(game);
            LastJournalPath = result.JournalPath;
            ActiveProfileId = null;
            Activity.Record(ActivityKind.Apply, preview.MissingOverride
                ? Loc.Pick("恢复本地覆盖包登记", "Restored the local override entry")
                : preview.HasOrderChange
                ? Loc.Pick("核对并恢复工坊清单顺序", "Reviewed and restored Workshop order")
                : drift
                ? Loc.Pick($"恢复停用 {off} 项", $"Restored {off} disabled entries")
                : Loc.Pick($"补齐 {edit.Changes.Count} 个工坊清单条目", $"Restored {edit.Changes.Count} Workshop entries"));
            EndBusy(ref lease);
            await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false, acknowledgedListDigest: result.AfterSha256);
            ShowLocalizedToast("清单已更新，可撤销上次写入。", "List updated. Undo is available.", "success");
        }
        catch (Exception ex) { ShowOperationError("清单核对失败", "Workshop list check failed.", ex.Message); }
        finally { EndBusy(ref lease); }
    }
}
