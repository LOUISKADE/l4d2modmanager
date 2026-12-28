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

    public bool HasWorkshopListNotice => !_listReviewDismissed && _listReview.MissingCount > 0;
    public bool CanReviewWorkshopRepair => _listReview.Repair is not null && !_listReviewNeedsRefresh &&
        !IsGameRunning && !IsLaunchPending && !IsReadOnlyMode && !HasPendingChanges;
    public string WorkshopListNotice
    {
        get
        {
            var missing = _listReview.MissingCount;
            if (IsGameRunning || IsLaunchPending)
                return Loc.Pick($"游戏可能还在挂载工坊内容。清单未列出 {missing} 个本地工坊包，退出游戏后再刷新。",
                    $"{missing} Workshop files are unlisted. The game may still be mounting them. Refresh after exit.");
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
        OnPropertyChanged(nameof(CanReviewWorkshopRepair));
        OnPropertyChanged(nameof(WorkshopListNotice));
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
        _listReviewDismissed = true;
        OnPropertyChanged(nameof(HasWorkshopListNotice));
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
        var keys = string.Join(", ", edit.Changes.Take(5).Select(x => System.IO.Path.GetFileNameWithoutExtension(x.Key.Replace('\\', '/'))))
            + (edit.Changes.Count > 5 ? " …" : "");
        var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick("核对工坊清单缺项", "Review missing Workshop entries"),
            Message = Loc.Pick(
                $"参照本库 {time} 的完整记录，按原顺序补回 {edit.Changes.Count} 项。启用 {on} 项，无法加载的 {off} 项写为停用。现有条目的开关和相对顺序保持不变。\n\n工坊编号 {keys}\n\n将先备份 addonlist.txt，可撤销。不会更改工坊订阅或 VPK 文件。",
                $"Use this library’s complete list from {time} to add {edit.Changes.Count} missing entries in order. Enable {on} and mark {off} unreadable entries off. Existing choices and relative order stay intact.\n\nWorkshop IDs {keys}\n\nA backup supports Undo. Subscriptions and VPK files stay unchanged."),
            PrimaryButtonText = Loc.Pick("备份并补齐", "Back up and restore"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel, Tone = Tone.Pending,
        });
        if (choice != ConfirmResult.Primary || !CanReviewWorkshopRepair || IsBusy || !ReferenceEquals(game, _installation)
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
            Activity.Record(ActivityKind.Apply, Loc.Pick($"补齐 {edit.Changes.Count} 个工坊清单条目", $"Restored {edit.Changes.Count} Workshop entries"));
            EndBusy(ref lease);
            await LoadAndIndexInternalAsync(game.InstallRoot, skipPreFlush: false);
            ShowLocalizedToast("工坊清单已补齐，可撤销上次写入。", "Workshop entries restored. Undo is available.", "success");
        }
        catch (Exception ex) { ShowOperationError("清单核对失败", "Workshop list check failed.", ex.Message); }
        finally { EndBusy(ref lease); }
    }
}
