using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.ViewModels;

internal sealed record UpdateReminder(string? Skipped = null, string? Reminded = null, DateTimeOffset? ReminderTime = null)
{
    internal bool Due(string version, DateTimeOffset now) =>
        Skipped != version && (Reminded != version || ReminderTime is not { } last ||
                               now < last || now - last >= TimeSpan.FromDays(1));
}

// Preserve the original desktop JSON fields. If two editions share the data folder,
// the first edition to migrate owns those fields, the other gets an independent slot.
internal sealed record UpdatePreferences(bool Automatic = true, DateTimeOffset? Attempt = null,
    string? Skipped = null, string? Reminded = null, DateTimeOffset? ReminderTime = null,
    Guid? AttemptId = null, UpdateReminder? Launcher = null, string? DesktopId = null, UpdateReminder? Alternate = null)
{
    internal UpdateReminder For(UpdateComponent item) => item.IsLauncher ? Launcher ?? new() :
        DesktopId is not null && DesktopId != item.Target.Id ? Alternate ?? new() : new(Skipped, Reminded, ReminderTime);

    internal UpdatePreferences With(UpdateComponent item, UpdateReminder value) =>
        item.IsLauncher ? this with { Launcher = value } :
        DesktopId is not null && DesktopId != item.Target.Id ? this with { Alternate = value } :
        this with { Skipped = value.Skipped, Reminded = value.Reminded, ReminderTime = value.ReminderTime };
}

internal sealed record UpdateOperations(
    Func<string, CancellationToken, Task<ReleaseInfo?>> Check,
    Func<ReleaseInfo, string, IProgress<DownloadProgress>?, CancellationToken, Task<DownloadedPackage>> Download,
    Func<string, string, CancellationToken, Task> Verify,
    Func<DateTimeOffset> Clock)
{
    internal static UpdateOperations Create(UpdateTarget target, Func<string?> installed)
    {
        var client = new ReleaseClient(target);
        return new(client.CheckStableAsync, client.DownloadPackageAsync,
            (path, version, token) => AppUpdateInstaller.VerifyAsync(target, path, version, installed(), token),
            () => DateTimeOffset.UtcNow);
    }
}

// All transitions run on the owning UI dispatcher. Checks never download or install anything.
public sealed partial class AppUpdatesViewModel : ObservableObject
{
    private readonly string _file;
    private readonly IShellService _shell;
    private readonly Func<bool> _canNotify;
    private readonly Func<string, string, Task> _handoff;
    private (AppUpdateInstaller.LauncherPresence State, string? Version)? _launcher;
    private UpdatePreferences _prefs;
    private readonly Func<(AppUpdateInstaller.LauncherPresence State, string? Version)> _inspectLauncher;
    private DownloadProgress? _progress;
    private CancellationTokenSource? _active;
    private UpdateComponent? _transfer;
    private (Guid Id, DateTimeOffset? Previous)? _inflightCheck;
    private bool _background, _closed, _saveFailed, _localOptOut;
    private enum Phase { Idle, Checking, Checked, Downloading, Verifying, Handoff, Failed, Canceled }
    private Phase _phase;
    private Func<string>? _detail;
    private Func<string>? _feedback;

    internal AppUpdatesViewModel(string directory, IShellService shell, Func<bool> canNotify,
        Func<string, string, Task> handoff, UpdateOperations? operations = null,
        UpdateOperations? launcherOperations = null,
        Func<(AppUpdateInstaller.LauncherPresence State, string? Version)>? inspectLauncher = null)
    {
        _inspectLauncher = inspectLauncher ?? (() => AppUpdateInstaller.InspectLauncher(AppContext.BaseDirectory));
        Desktop = new(this, UpdateTarget.Current, operations ??
            UpdateOperations.Create(UpdateTarget.Current, () => AppVersionInfo.FullVersion));
        Launcher = new(this, UpdateTarget.Launcher, launcherOperations ??
            UpdateOperations.Create(UpdateTarget.Launcher, () => _inspectLauncher().Version));
        Components = [Desktop, Launcher];
        _file = Path.Combine(directory, "app-updates.json");
        _shell = shell;
        _canNotify = canNotify;
        _handoff = handoff;
        try
        {
            var saved = AppDataPaths.LoadJsonWithBackupFallback(_file, s => JsonSerializer.Deserialize<UpdatePreferences>(s));
            _prefs = saved.Value ?? new UpdatePreferences(Automatic: !saved.IsAllCorrupted);
            _saveFailed = saved.IsAllCorrupted;
        }
        catch { _prefs = new(Automatic: false); _saveFailed = true; }
    }

    internal event Action? ShowDetails;
    internal event Action? NewNotice;
    internal event Action? OperationEnded;
    public bool IsAutomatic
    {
        get => _prefs.Automatic;
        set
        {
            if (value == _prefs.Automatic) return;
            _localOptOut = false;
            if (!Save(p => p with { Automatic = value }) && !value)
            {
                // A busy or read-only preferences file cannot override the local opt-out.
                _localOptOut = true;
                _prefs = _prefs with { Automatic = false };
            }
            if (!value)
            {
                ClearNotice();
                if (_background) Cancel();
            }
            _feedback = null;
            Refresh();
        }
    }
    public UpdateComponent Desktop { get; }
    public UpdateComponent Launcher { get; }
    public IReadOnlyList<UpdateComponent> Components { get; }
    private DateTimeOffset Now => Desktop.Operations.Clock();
    internal string? LauncherVersion => (_launcher ??= _inspectLauncher()).Version;
    public string LauncherStatus => AppUpdateInstaller.DescribeLauncherStatus(_launcher ??= _inspectLauncher());
    internal UpdateReminder Reminder(UpdateComponent item) => _prefs.For(item);
    public bool HasRelease => Components.Any(x => x.State == FeedState.Available);
    public bool HasNotice => Components.Any(x => x.Notified) && _canNotify();
    public bool IsWorking => _active is not null;
    public bool IsTransferring => _phase is Phase.Downloading or Phase.Verifying;
    public bool IsHandingOff => _phase == Phase.Handoff;
    public bool CanCheck => !IsWorking && !_closed;
    public bool CanCancel => IsWorking && !IsHandingOff;
    public bool CanDownload => CanCheck && Components.Any(x => x.NeedsDownload);
    private bool Blocked => Components.Any(x => x.BlocksInstall);
    // The existing helper accepts one desktop V1 package only. Never shrink the selection implicitly.
    public bool CanRestart => CanCheck && Desktop.IsSelected && Desktop.IsVerified && !Launcher.IsSelected && !Blocked;
    public bool CanDiscard => CanCheck && Components.Any(x => x.IsVerified);
    public bool CanRemind => Components.Any(x => x.CanRemind);
    public bool HasProgress => IsTransferring || IsHandingOff || _phase == Phase.Checking;
    public bool IsIndeterminate => _phase != Phase.Downloading || _progress is not { Total: > 0 };
    public double Percent => _progress is { Total: > 0 } p ? Math.Clamp(100d * p.Received / p.Total, 0, 100) : 0;
    public string ProgressText => _phase == Phase.Downloading && _progress is { } p
        ? $"{Percent:F0}%   ·   {UpdateComponent.FormatSize(p.Received)} / {UpdateComponent.FormatSize(p.Total)}   ·   {p.BytesPerSecond / 1048576d:F2} MB/s"
        : "";
    public string InstalledVersion => UpdateTarget.Current.IsCompatibility
        ? AppVersionInfo.DisplayTag + Loc.Pick("（兼容版）", " (Compatibility)")
        : AppVersionInfo.DisplayTag;
    public string Notes => string.Join("\n\n", Components.Where(x => x.State == FeedState.Available).Select(x =>
        (Desktop.State == FeedState.Available && Launcher.State == FeedState.Available ? $"{x.Name}  v{x.Release!.Version}\n" : "") +
        (string.IsNullOrWhiteSpace(x.Release!.Notes)
            ? Loc.Pick("本次发布没有附带说明。", "No release notes were provided.") : x.Release.Notes)));
    public string CheckTime => AppUpdateInstaller.Distribution + "   ·   " + (_prefs.Attempt is { } time
        ? Loc.Pick($"上次检查尝试　{time.ToLocalTime():yyyy-MM-dd HH:mm}", $"Last attempt   {time.ToLocalTime():yyyy-MM-dd HH:mm}")
        : Loc.Pick("尚未检查", "Not checked yet"));
    public string Notice => Loc.Pick("发现更新  ", "Updates available  ") +
        string.Join("  ·  ", Components.Where(x => x.Notified).Select(x => $"{x.Name} v{x.Release!.Version}"));
    public string CheckLabel => Components.Any(x => x.FailedCheck)
        ? Loc.Pick("重新检查", "Retry check") : Loc.Pick("检查更新", "Check for updates");
    public string DownloadLabel => (_phase is Phase.Failed or Phase.Canceled
        ? Loc.Pick("重试下载", "Retry download") : Loc.Pick("下载并验证", "Download and verify")) + "  " +
        UpdateComponent.FormatSize(Components.Where(x => x.NeedsDownload).Sum(x => x.Release!.Size));
    public string DiscardLabel => Loc.Pick("清除已验包", "Discard downloads");
    public string Note => _saveFailed
        ? Loc.Pick("偏好设置无法保存。请检查数据目录权限。", "Could not save settings. Check access to the data folder.")
        : _feedback?.Invoke() ?? "";
    public bool HasNote => Note.Length != 0;
    public string Status => _phase switch
    {
        Phase.Checking => Loc.Pick("正在检查正式版…", "Checking stable releases…"),
        Phase.Downloading => Loc.Pick($"正在下载{_transfer?.Name}…", $"Downloading {_transfer?.Name}…"),
        Phase.Verifying => Loc.Pick($"正在校验{_transfer?.Name}…", $"Verifying {_transfer?.Name}…"),
        Phase.Handoff => Loc.Pick("正在准备重启安装，请勿关闭程序…", "Preparing to restart. Keep the app open…"),
        Phase.Failed => _detail?.Invoke() ?? Loc.Pick("下载失败，未安装。请重试。", "Download failed. Retry to continue."),
        Phase.Canceled => Loc.Pick("已取消，未安装任何更新。", "Canceled. Nothing was installed."),
        Phase.Checked when Blocked => Loc.Pick("有一项未通过核验，已暂停安装。", "A check failed. Installation paused."),
        Phase.Checked when CanRestart => Loc.Pick("重启只安装主程序，保留草稿，启动器不变。", "Restart to install the manager only. Your draft is saved."),
        Phase.Checked when Desktop.IsVerified && !Desktop.IsSelected && Desktop.CanSelect && !Launcher.IsSelected =>
            Loc.Pick("已保留主程序包。若只安装主程序，请重新勾选它。",
                "Manager package retained. Select the manager again to install it alone."),
        Phase.Checked when Launcher.IsSelected && Launcher.IsVerified => Loc.Pick(
            "启动器已验签，暂未开放内置安装。关闭窗口将清除临时包。",
            "Launcher signature verified. In-app installation is pending. Closing the window clears the download."),
        Phase.Checked when Launcher.IsSelected => Loc.Pick(
            Desktop.IsSelected ? "启动器可下载并验签，暂未开放内置安装。只更新主程序时请取消勾选启动器。"
                : "主程序保持不变。启动器可下载并验签，暂未开放内置安装。",
            Desktop.IsSelected ? "Launcher downloads can be verified. Deselect the launcher to install only the manager."
                : "Manager unchanged. Launcher download and verification only. In-app installation is pending."),
        Phase.Checked when Components.Any(x => x.State == FeedState.Limited) =>
            Loc.Pick("GitHub 已限速，未检查的项目请稍后重试。", "GitHub rate limit reached. Retry unchecked items later."),
        Phase.Checked when Components.Any(x => x.FailedCheck) =>
            Loc.Pick("部分检查未完成，可稍后重试。", "Some checks did not finish. Try again later."),
        Phase.Checked when Components.All(x => x.State == FeedState.Current) =>
            Loc.Pick("主程序和启动器均无更新的正式版。", "No newer stable releases for either component."),
        Phase.Checked when HasRelease && !Components.Any(x => x.CanSelect) =>
            Loc.Pick("没有匹配的更新包，请查看对应发布页。", "No matching packages. See the release pages."),
        Phase.Checked when HasRelease => Loc.Pick("选择要下载的更新。", "Select the updates to download."),
        _ => Loc.Pick("只检查正式版，下载前需要你确认。", "Stable releases only. Downloads require your approval."),
    };

    internal void SelectionChanged()
    {
        _phase = Phase.Checked;
        Refresh();
    }

    private void ClearNotice()
    {
        foreach (var item in Components) item.Notified = false;
    }

    private void RefreshPreferences()
    {
        var saved = AppDataPaths.LoadJsonWithBackupFallback(_file, s => JsonSerializer.Deserialize<UpdatePreferences>(s));
        if (saved.IsAllCorrupted) throw new InvalidDataException("Unreadable update preferences.");
        var latest = saved.Value ?? new UpdatePreferences();
        var previous = _prefs;
        var includedLauncher = Launcher.IsSelected;
        _prefs = _localOptOut ? latest with { Automatic = false } : latest;
        foreach (var item in Components)
        {
            if (!_prefs.Automatic || item.Skipped) item.Notified = false;
            if (item.Skipped && !item.IsVerified && previous.For(item).Skipped != _prefs.For(item).Skipped)
                item.Unselect();
        }
        RequireExplicitDesktopChoice(includedLauncher);
    }

    // An unavailable source or a skip in a different window is not consent
    // to reduce a confirmed two-component plan to a desktop-only handoff.
    private void RequireExplicitDesktopChoice(bool includedLauncher)
    {
        if (includedLauncher && !Launcher.IsSelected && Desktop.IsVerified) Desktop.Unselect();
    }

    // Merge only the fields this command owns. Make the decision about a background
    // request or notice under the same per-directory lock as its timestamp.
    private bool Save(Func<UpdatePreferences, UpdatePreferences?> change)
    {
        try
        {
            using var gate = WriteLock.TryAcquire(_file, "update-preferences");
            if (!gate.IsHeld) { _saveFailed = true; return false; }
            RefreshPreferences();
            _saveFailed = false;
            var next = change(_prefs);
            if (next is null) return false;
            if (next.DesktopId is null) next = next with { DesktopId = Desktop.Target.Id };
            AppDataPaths.AtomicWriteWithBackup(_file, JsonSerializer.Serialize(next), maxRollingBackups: 1);
            _prefs = next;
            return true;
        }
        catch { _saveFailed = true; return false; }
    }

    private static bool Due(UpdatePreferences p, DateTimeOffset now) =>
        p.Automatic && (p.Attempt is not { } last || now < last || now - last >= TimeSpan.FromHours(4));

    internal void Refresh()
    {
        OnPropertyChanged(string.Empty);
        foreach (var item in Components) item.Refresh();
    }

    internal async Task TickAsync()
    {
        if (!CanCheck) return;
        try { RefreshPreferences(); }
        catch { _saveFailed = true; ClearNotice(); Refresh(); return; }
        Refresh();
        if (!_prefs.Automatic) return;
        if (!CanDiscard && Due(_prefs, Now)) await CheckCoreAsync(background: true);
        TryNotify();
    }

    // A single reservation covers both checks. Only the releases actually announced
    // share a notification. Old desktop skips never suppress a launcher fix.
    private UpdatePreferences MarkSeen(UpdatePreferences prefs, DateTimeOffset now, bool notify, bool onlyNotified = false)
    {
        foreach (var item in Components)
        {
            if (item.State != FeedState.Available || item.Release is not { } release) continue;
            if (onlyNotified && !item.Notified) continue;
            var reminder = prefs.For(item);
            if (notify && (item.Notified || !reminder.Due(release.Version, now))) continue;
            prefs = prefs.With(item, reminder with { Reminded = release.Version, ReminderTime = now });
        }
        return prefs;
    }

    internal void TryNotify()
    {
        OnPropertyChanged(nameof(HasNotice));
        if (_phase != Phase.Checked || !CanCheck || !_prefs.Automatic || !_canNotify() || CanDiscard) return;
        var now = Now;
        bool DueForNotice(UpdateComponent item, UpdatePreferences p) =>
            !item.Notified && item.State == FeedState.Available && item.Release is { } r && p.For(item).Due(r.Version, now);
        if (!Components.Any(x => DueForNotice(x, _prefs))) return;
        UpdatePreferences? before = null;
        if (!Save(p =>
        {
            if (!p.Automatic || !Components.Any(x => DueForNotice(x, p))) return null;
            before = p;
            return MarkSeen(p, now, notify: true);
        })) { Refresh(); return; }
        foreach (var item in Components) item.Notified |= DueForNotice(item, before!);
        Refresh();
        NewNotice?.Invoke();
    }

    private CancellationTokenSource Begin(Phase phase)
    {
        _feedback = null;
        _detail = null;
        _phase = phase;
        _progress = null;
        _active = new();
        Refresh();
        return _active;
    }

    private void End(CancellationTokenSource cts)
    {
        _active = null;
        _transfer = null;
        cts.Dispose();
        Refresh();
        OperationEnded?.Invoke();
    }

    [RelayCommand]
    private Task CheckAsync() => CheckCoreAsync(background: false);

    private static async Task<(FeedState State, ReleaseInfo? Release)> CheckOneAsync(
        UpdateComponent item, string current, CancellationToken token)
    {
        try
        {
            var found = await item.Operations.Check(current, token);
            return (found is null ? FeedState.Current : FeedState.Available, found);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        { return (FeedState.Limited, null); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
        { return (FeedState.Offline, null); }
        catch { return (FeedState.Invalid, null); }
    }

    private async Task CheckCoreAsync(bool background)
    {
        if (!CanCheck) return;
        var now = Now;
        DateTimeOffset? previousAttempt = null;
        var attemptId = Guid.NewGuid();
        // Only a scheduled check needs a cross-window reservation. A manual check
        // records its timestamp at completion, never borrowing another pending lease.
        var recorded = background && Save(p =>
        {
            previousAttempt = p.Attempt;
            return !Due(p, now) ? null : p with { Attempt = now, AttemptId = attemptId };
        });
        if (!recorded && background)
        {
            Refresh();
            return;
        }
        _background = background;
        if (recorded) _inflightCheck = (attemptId, previousAttempt);
        var cts = Begin(Phase.Checking);
        try
        {
            var desktop = await CheckOneAsync(Desktop, AppVersionInfo.FullVersion, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (background)
            {
                // Another window may have disabled both feeds while the first was in flight.
                RefreshPreferences();
                if (!_prefs.Automatic) cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            var local = _inspectLauncher();
            (FeedState State, ReleaseInfo? Release) launcher = local.Version is null
                ? (FeedState.Repair, null)
                : desktop.State == FeedState.Limited ? (FeedState.Limited, null)
                : await CheckOneAsync(Launcher, local.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            if (!background) ClearNotice();
            if (_launcher is { } old && local.Version != old.Version) Launcher.ForgetArchive();
            _launcher = local;
            var includedLauncher = Launcher.IsSelected;
            Desktop.SetResult(desktop.State, desktop.Release);
            Launcher.SetResult(launcher.State, launcher.Release);
            RequireExplicitDesktopChoice(includedLauncher);
            _phase = Phase.Checked;
            if (!background)
            {
                var completed = Now;
                Save(p => MarkSeen(p with { Attempt = completed, AttemptId = null }, completed, notify: false));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _phase = Phase.Canceled;
            ReleaseCanceledCheck();
            ClearNotice();
        }
        catch
        {
            _phase = Phase.Failed;
            _detail = () => Loc.Pick("检查未完成，请重试。", "Check incomplete. Try again.");
            ClearNotice();
        }
        finally
        {
            _background = false;
            _inflightCheck = null;
            End(cts);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsHandingOff) return;
        // OnLastWindowClose can stop the dispatcher before an async finally runs.
        if (_phase == Phase.Checking) ReleaseCanceledCheck();
        _active?.Cancel();
    }

    private void ReleaseCanceledCheck()
    {
        if (_inflightCheck is not { } reservation) return;
        _inflightCheck = null;
        Save(p => p.AttemptId == reservation.Id
            ? p with { Attempt = reservation.Previous, AttemptId = null }
            : null);
    }

    private string Link(UpdateComponent? item) =>
        (item ?? (Desktop.Release is null && Launcher.Release is not null ? Launcher : Desktop)).Page;

    [RelayCommand]
    private void OpenPage(UpdateComponent? item)
    {
        try { _shell.OpenUri(Link(item)); }
        catch { _feedback = () => Loc.Pick("浏览器打开失败，请复制链接。", "Could not open the browser. Copy the link instead."); Refresh(); }
    }

    [RelayCommand]
    private void CopyLink(UpdateComponent? item)
    {
        try { _shell.SetClipboardText(Link(item)); _feedback = () => Loc.Pick("官方发布页链接已复制。", "Official release link copied."); }
        catch { _feedback = () => Loc.Pick("剪贴板暂不可用，请重试。", "Clipboard unavailable. Try again."); }
        Refresh();
    }

    [RelayCommand]
    private void Details()
    {
        ShowDetails?.Invoke();
    }

    internal void MarkDetailsViewed()
    {
        ClearNotice();
        Refresh();
    }

    [RelayCommand]
    private void Later()
    {
        if (!HasRelease) return;
        var fromNotice = Components.Any(x => x.Notified);
        Save(p => MarkSeen(p, Now, notify: false, onlyNotified: fromNotice));
        ClearNotice();
        _feedback = () => Loc.Pick("已推迟提醒，24 小时内不再提示。", "Snoozed for 24 hours.");
        Refresh();
    }

    [RelayCommand]
    private void Skip(UpdateComponent? item)
    {
        item ??= Desktop;
        if (!item.CanRemind || item.Release is not { } release) return;
        var skip = !item.Skipped;
        if (Save(p =>
        {
            var reminder = p.For(item);
            return p.With(item, reminder with { Skipped = skip ? release.Version :
                reminder.Skipped == release.Version ? null : reminder.Skipped });
        }))
        {
            item.Notified = false;
            item.IsSelected = !skip;
            _feedback = null;
        }
        Refresh();
    }

    internal void Shutdown()
    {
        _closed = true;
        Cancel();
        foreach (var item in Components) item.ForgetArchive();
    }
}
