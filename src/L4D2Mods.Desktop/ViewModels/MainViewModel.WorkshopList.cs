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
    public string ReviewListButtonText => _listReview switch
    {
        { HasOrderChange: true } => Loc.Pick("核对清单", "Review list"),
        { SwitchedOnCount: > 0 } => Loc.Pick("核对启用项", "Review enabled items"),
        _ => Loc.Pick("核对缺项", "Review missing entries")
    };

    public bool CanReviewWorkshopRepair => _listReview.Repair is not null && !_listReviewNeedsRefresh &&
        !GameMayRewriteList && !IsReadOnlyMode && !HasPendingChanges;

    public string WorkshopListNotice => HasWorkshopListNotice
        ? DescribeListChanges(_listReview, GameMayRewriteList) + Loc.Pick("", " ") + WorkshopListGuidance()
        : string.Empty;

    // A single game write can both drop rows and turn other mods back on.
    // Report each observation, then choose just one safe next action.
    internal static string DescribeListChanges(WorkshopListReview review, bool gameActive)
    {
        var details = new List<string>(4);
        if (review.MissingCount is > 0 and var missing)
            details.Add(gameActive
                ? Loc.Pick($"工坊清单还缺 {missing} 项。", missing == 1
                    ? "1 Workshop entry is missing." : $"{missing} Workshop entries are missing.")
                : Loc.Pick($"清单未列出 {missing} 个工坊包，不能据此判定已停用。",
                    missing == 1 ? "1 Workshop file is unlisted. It may still be active."
                        : $"{missing} Workshop files are unlisted. They may still be active."));
        if (review.MissingOverride)
            details.Add(Loc.Pick("本地覆盖包未登记。", "The local override is unlisted."));
        if (review.HasOrderChange)
            details.Add(Loc.Pick("已启用的工坊项目顺序发生变化。", "Active Workshop items changed order."));
        if (review.SwitchedOnCount is > 0 and var changed)
            details.Add(Loc.Pick($"有 {changed} 个原本停用的 MOD 重新启用。", changed == 1
                ? "1 previously disabled mod turned back on." : $"{changed} previously disabled mods turned back on."));
        return string.Join(Loc.Pick("", " "), details);
    }

    private string WorkshopListGuidance()
    {
        if (GameMayRewriteList)
            return _listReview.MissingCount > 0
                ? Loc.Pick("工坊下载或加载期间，缺项可能自行恢复。请等待附加内容全部加载，再按「完成」或进关，避免已停用项重新启用。",
                    "Missing entries may return as Workshop items download or load. Wait for Add-ons to finish loading before selecting Done or starting a map. Disabled items could turn back on.")
                : Loc.Pick("请先核对附加内容，正常退出后再处理。", "Check Add-ons before playing and review after exiting.");

        if (_listReviewNeedsRefresh)
            return Loc.Pick("请先刷新，再核对最新清单。", "Refresh to review the latest list.");
        if (HasPendingChanges && _listReview.Repair is not null)
            return Loc.Pick("请先处理草稿，再核对清单。", "Review your draft before checking the list.");
        if (_listReview.MissingOverride && !_listReview.HasExternalChoices)
            return CanReviewWorkshopRepair
                ? Loc.Pick("可核对上次开关，并在 MOD 详情里检查补丁信息。", "Review the last switch and check patch information in the library.")
                : Loc.Pick("请刷新并在 MOD 详情中核对开关及补丁信息。", "Refresh, then check the switch and patch information in the library.");
        if (!CanReviewWorkshopRepair)
            return _listReview.MissingCount > 0
                ? Loc.Pick("请在游戏主菜单等候工坊加载，查看附加内容后正常退出并刷新。",
                    "Wait for the Workshop at the main menu, check Add-ons, quit normally and refresh.")
                : Loc.Pick("请刷新后核对清单。", "Refresh to review changes.");
        if (_listReview.HasOrderChange)
            return Loc.Pick("可对照上次清单，或在冲突页选择同名资源。", "Review the previous list or choose matching resources in Conflicts.");
        return _listReview.SwitchedOnCount > 0
            ? Loc.Pick("请在下次进关前核对。", "Check the list before playing again.")
            : Loc.Pick("可对照上次完整清单补齐。", "Compare with the last complete list.");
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
            return (current, new WorkshopListContinuity(AccountHistoryRoot).Inspect(game, current, mods, rememberComplete: false));
        }, ct);
        if (!ct.IsCancellationRequested && ReferenceEquals(game, _installation) && ReferenceEquals(baseline, _baselineDocument)
            && !IsBusy && !IsGameRunning)
            SetWorkshopListReview(review, document.Sha256 != baseline.Sha256);
    }

    private static ConfirmRequest WorkshopRepairPrompt(WorkshopListReview preview, AddonEditResult edit)
    {
        var on = edit.Changes.Count(x => x.To);
        var off = edit.Changes.Count - on;
        var time = preview.CapturedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        var drift = preview.HasExternalChoices;
        var keys = string.Join("\n", edit.Changes.Select(x => $"{(x.To ? "1" : "0")}   {x.Key}"));
        var order = string.Join("\n", preview.RestoredOrder.Select((key, i) => $"{i + 1}. {key}"));

        // A missing override is reviewed separately after the player has decided
        // what to do about changed switches and priority. Describe this edit only.
        string title;
        string message;
        if (preview.HasOrderChange)
        {
            title = Loc.Pick("核对清单顺序", "Review list order");
            message = Loc.Pick(
                $"将参照 {time} 的清单，恢复两次都启用的工坊项目的相对顺序，其他位置不动。同时将 {off} 个重新启用的条目改回停用。游戏再次挂载时可能重排。若想沿用当前选择，请保留现状。",
                $"Restore the relative order from {time} for Workshop items active in both lists, keeping other slots fixed. Turn {off} re-enabled entries back off. The game may reorder them again. Choose Keep to accept the current list.");
        }
        else if (drift)
        {
            title = Loc.Pick("核对重新启用的 MOD", "Review re-enabled mods");
            message = Loc.Pick(
                $"本库 {time} 的清单中，以下 {off} 项原为停用。提前离开正在加载的附加内容页可能触发这种变化。可备份后只停用列出的项目，保留当前顺序和其他开关。若这是你自己的选择，可保留现状并更新本机对照记录。",
                $"The list at {time} had {off} of these mods disabled. Leaving Add-ons while it is loading can cause this. Back up and disable only the listed items, preserving order and other choices. If intentional, keep the current list as your new reference.");
        }
        else if (preview.MissingOverride)
        {
            title = Loc.Pick("核对本地覆盖包", "Review local override");
            message = Loc.Pick(
                $"本地覆盖包仍在原位置。将备份清单，参照 {time} 的记录补回一行，开关设为{(on > 0 ? "启用" : "停用")}。其他条目不变。若补丁缺少说明文件，建议在 MOD 详情中补齐。",
                $"Back up the list and restore one entry for the local override using the reference from {time}. Set it {(on > 0 ? "on" : "off")}. Other entries stay unchanged. Check for missing patch information in the library.");
        }
        else
        {
            title = Loc.Pick("核对工坊清单缺项", "Review missing Workshop entries");
            message = Loc.Pick(
                $"参照本库 {time} 的完整记录，按原顺序补回 {edit.Changes.Count} 项。启用 {on} 项，无法加载的 {off} 项写为停用。现有条目的开关和相对顺序保持不变。\n\n将先备份 addonlist.txt，可撤销。不会更改工坊订阅或 VPK 文件。",
                $"Use this library’s complete list from {time} to add {edit.Changes.Count} missing entries in order. Enable {on} and mark {off} unreadable entries off. Existing choices and relative order stay intact.\n\nA backup supports Undo. Subscriptions and VPK files stay unchanged.");
        }
        if (drift && preview.MissingOverride)
            message += Loc.Pick("\n\n本次不会补回缺失的本地覆盖包登记。请稍后单独核对。",
                "\n\nThe local override is also unlisted. This action leaves it unlisted for separate review.");

        return new ConfirmRequest
        {
            Title = title,
            Message = message,
            DetailText = (keys.Length == 0 ? "" : Loc.Pick("拟写入值（1 启用，0 停用）\n", "Proposed values (1 on, 0 off)\n") + keys)
                + (order.Length == 0 ? "" : Loc.Pick("\n拟恢复顺序\n", "\nProposed order\n") + order),
            PrimaryButtonText = preview.HasOrderChange ? Loc.Pick("备份并恢复", "Back up and restore")
                : drift ? Loc.Pick("备份并停用", "Back up and disable") : Loc.Pick("备份并补齐", "Back up and restore"),
            SecondaryButtonText = drift && preview.MissingCount == 0 ? Loc.Pick("保留现状", "Keep current list") : null,
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
        };
    }

    [RelayCommand]
    private async Task ReviewWorkshopRepairAsync()
    {
        var game = _installation;
        var preview = _listReview;
        if (game is null || IsBusy || !CanReviewWorkshopRepair || preview.Repair is not { } edit) return;
        var drift = preview.HasExternalChoices;
        var choice = await ConfirmLocalizedAsync(() => WorkshopRepairPrompt(preview, edit));
        if (choice != ConfirmResult.Primary && !(drift && preview.MissingCount == 0 && choice == ConfirmResult.Secondary)) return;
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
                var accepted = await Task.Run<WorkshopListReview?>(() =>
                {
                    var current = new AddonListReader().Read(game.AddonListPath);
                    if (!current.Exists || current.Problem is not null || current.Sha256 != edit.BaselineSha256)
                        return null;
                    var history = new WorkshopListContinuity(AccountHistoryRoot);
                    var fresh = history.Inspect(game, current, mods, rememberComplete: false);
                    if (fresh.Repair?.NewSha256 != edit.NewSha256 || !fresh.HasExternalChoices ||
                        fresh.MissingOverride != preview.MissingOverride) return null;
                    var review = history.Inspect(game, current, mods, rememberComplete: true, acknowledgedDigest: current.Sha256);
                    if (review.HistoryUnavailable || review.HasExternalChoices || review.MissingCount != 0 ||
                        review.MissingOverride != preview.MissingOverride) return null;
                    return new AddonListReader().Read(current.Path).Sha256 == current.Sha256 ? review : null;
                });
                if (accepted is not null && ReferenceEquals(game, _installation) && ReferenceEquals(preview, _listReview)
                    && CanReviewWorkshopRepair)
                {
                    SetWorkshopListReview(accepted, needsRefresh: false);
                    ShowLocalizedToast("已将当前清单作为对照，游戏文件未改动。", "Reference updated. Game files unchanged.", "info");
                }
                else ShowLocalizedToast("无法确认最新清单，请刷新重试。", "Could not confirm the current list. Refresh and retry.", "warning");
                return;
            }
            var result = await Task.Run(() =>
            {
                var current = new AddonListReader().Read(game.AddonListPath);
                if (current.Sha256 != edit.BaselineSha256) return null;
                var fresh = new WorkshopListContinuity(AccountHistoryRoot).Inspect(game, current, mods, rememberComplete: false);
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
            var off = edit.Changes.Count(x => !x.To);
            Activity.Record(ActivityKind.Apply, preview.MissingOverride && !drift
                ? Loc.Pick("恢复本地覆盖包登记", "Restored the local override entry")
                : preview.HasOrderChange
                ? Loc.Pick("核对并恢复工坊清单顺序", "Reviewed and restored Workshop order")
                : drift
                ? Loc.Pick($"恢复停用 {off} 项", $"Restored {off} disabled entries")
                : Loc.Pick($"补齐 {edit.Changes.Count} 个工坊清单条目", $"Restored {edit.Changes.Count} Workshop entries"));
            EndBusy(ref lease);
            if (await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false, acknowledgedListDigest: result.AfterSha256))
                ShowLocalizedToast("清单已更新，可撤销上次写入。", "List updated. Undo is available.", "success");
        }
        catch (Exception ex) { ShowOperationError("清单核对失败", "Workshop list check failed.", ex.Message); }
        finally { EndBusy(ref lease); }
    }
}
