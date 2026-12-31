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

// Preserve the original desktop JSON fields (plus optional Launcher slot from 3.6-rc experiments
// for seamless backward/forward JSON compatibility). If two editions share the data folder,
// the first edition to migrate owns those fields, the other gets an independent slot.
internal sealed record UpdatePreferences(bool Automatic = true, DateTimeOffset? Attempt = null,
    string? Skipped = null, string? Reminded = null, DateTimeOffset? ReminderTime = null,
    Guid? AttemptId = null, UpdateReminder? Launcher = null, string? DesktopId = null, UpdateReminder? Alternate = null)
{
    internal UpdateReminder For(UpdateComponent item) =>
        DesktopId is not null && DesktopId != item.Target.Id ? Alternate ?? new() : new(Skipped, Reminded, ReminderTime);

    internal UpdatePreferences With(UpdateComponent item, UpdateReminder value) =>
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
// Single stable Desktop V1 feed only; native launcher installation and repair use the full
// official installer or portable package.
public sealed partial class AppUpdatesViewModel : ObservableObject
{
    private readonly string _file;
    private readonly IShellService _shell;
    private readonly Func<bool> _canNotify;
    private readonly Func<string, string, Task> _handoff;
    private readonly Func<bool> _canInstallInPlace;
    private readonly Func<DirectoryInfo> _createTempDirectory;
    private (AppUpdateInstaller.LauncherPresence State, string? Version)? _launcher;
    private bool? _installWritable;
    private UpdatePreferences _prefs;
    private readonly Func<(AppUpdateInstaller.LauncherPresence State, string? Version)> _inspectLauncher;
    private DownloadProgress? _progress;
    private DateTimeOffset? _checkRetryAt;
    private CancellationTokenSource? _active;
    private (Guid Id, DateTimeOffset? Previous)? _inflightCheck;
    private bool _background, _closed, _saveFailed, _unreadable, _localOptOut;
    private enum Phase { Idle, Checking, Checked, Downloading, Verifying, Handoff, Failed, Canceled }
    private Phase _phase;
    private Func<string>? _detail;
    private Func<string>? _feedback;

    internal AppUpdatesViewModel(string directory, IShellService shell, Func<bool> canNotify,
        Func<string, string, Task> handoff, UpdateOperations? operations = null,
        Func<(AppUpdateInstaller.LauncherPresence State, string? Version)>? inspectLauncher = null,
        Func<bool>? canInstallInPlace = null,
        Func<DirectoryInfo>? createTempDirectory = null)
    {
        _inspectLauncher = inspectLauncher ?? (() => AppUpdateInstaller.InspectLauncher(AppContext.BaseDirectory));
        _canInstallInPlace = canInstallInPlace ?? (() => AppUpdateInstaller.CanWriteInstallDirectory());
        _createTempDirectory = createTempDirectory ?? (() => Directory.CreateTempSubdirectory("Safehouse-Update-"));
        Desktop = new(this, UpdateTarget.Current, operations ??
            UpdateOperations.Create(UpdateTarget.Current, () => AppVersionInfo.FullVersion));
        Components = [Desktop];
        _file = Path.Combine(directory, "app-updates.json");
        _shell = shell;
        _canNotify = canNotify;
        _handoff = handoff;
        try
        {
            var saved = AppDataPaths.LoadJsonWithBackupFallback(_file, s => JsonSerializer.Deserialize<UpdatePreferences>(s));
            _prefs = saved.Value ?? new UpdatePreferences(Automatic: !saved.IsAllCorrupted);
            _saveFailed = _unreadable = saved.IsAllCorrupted;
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
            if (!Save(p => p with { Automatic = value }, resetUnreadable: true) && !value)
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
    public IReadOnlyList<UpdateComponent> Components { get; }
    private DateTimeOffset Now => Desktop.Operations.Clock();
    internal string? LauncherVersion => (_launcher ??= _inspectLauncher()).Version;
    public bool CanInstallInPlace => _installWritable ??= _canInstallInPlace();
    private bool NeedsAdminInstaller => Desktop.State == FeedState.Available && Desktop.Release?.PackageUrl is not null && !CanInstallInPlace;

    public string LauncherStatus => AppUpdateInstaller.DescribeLauncherStatus(_launcher ??= _inspectLauncher());

    internal UpdateReminder Reminder(UpdateComponent item) => _prefs.For(item);
    public bool HasRelease => Desktop.State == FeedState.Available;
    public bool HasNotice => Desktop.Notified && _canNotify();
    public bool IsWorking => _active is not null;
    public bool IsTransferring => _phase is Phase.Downloading or Phase.Verifying;
    public bool IsHandingOff => _phase == Phase.Handoff;
    public bool CanCheck => !IsWorking && !_closed;
    public bool CanCancel => IsWorking && !IsHandingOff;
    public bool CanDownload => CanCheck && Desktop.NeedsDownload && CanInstallInPlace;
    private bool Blocked => Desktop.BlocksInstall;
    public bool CanRestart => CanCheck && Desktop.CanSelect && Desktop.IsVerified && CanInstallInPlace && !Blocked;
    public bool CanDiscard => CanCheck && Desktop.IsVerified;
    public bool CanRemind => Desktop.CanRemind;
    public bool HasProgress => IsTransferring || IsHandingOff || _phase == Phase.Checking;
    public bool IsIndeterminate => _phase != Phase.Downloading || _progress is not { Total: > 0 };
    public double Percent => _progress is { Total: > 0 } p ? Math.Clamp(100d * p.Received / p.Total, 0, 100) : 0;
    public string ProgressText => _phase == Phase.Downloading && _progress is { } p
        ? $"{Percent:F0}%   ·   {UpdateComponent.FormatSize(p.Received)} / {UpdateComponent.FormatSize(p.Total)}   ·   {p.BytesPerSecond / 1048576d:F2} MB/s"
        : "";
    public string InstalledVersion => UpdateTarget.Current.IsCompatibility
        ? AppVersionInfo.DisplayTag + Loc.Pick("（兼容版）", " (Compatibility)")
        : AppVersionInfo.DisplayTag;
    public string Notes => Desktop.State == FeedState.Available
        ? (string.IsNullOrWhiteSpace(Desktop.Release!.Notes)
            ? Loc.Pick("本次发布没有附带说明。", "No release notes were provided.") : Desktop.Release.Notes)
        : "";
    public string CheckTime => AppUpdateInstaller.Distribution + "   ·   " + (_prefs.Attempt is { } time
        ? Loc.Pick($"上次检查尝试　{time.ToLocalTime():yyyy-MM-dd HH:mm}", $"Last attempt   {time.ToLocalTime():yyyy-MM-dd HH:mm}")
        : Loc.Pick("尚未检查", "Not checked yet"));
    public string Notice => Desktop.Release is { } r
        ? Loc.Pick($"发现新版本 v{r.Version}", $"Update available v{r.Version}")
        : Loc.Pick("发现更新", "Update available");
    public string CheckLabel => Desktop.FailedCheck
        ? Loc.Pick("重新检查", "Retry check") : Loc.Pick("检查更新", "Check for updates");
    public string DownloadLabel => (_phase is Phase.Failed or Phase.Canceled
        ? Loc.Pick("重试下载", "Retry download") : Loc.Pick("下载并验证", "Download and verify")) + "  " +
        UpdateComponent.FormatSize(Desktop.Release?.Size ?? 0);
    public string DiscardLabel => Loc.Pick("清除已验包", "Discard download");
    public string Note => _unreadable
        ? Loc.Pick("无法读取更新偏好。切换自动检查开关可保留原文件并重建偏好。",
            "Update settings unreadable. Toggle automatic checks to back up the original and reset settings.")
        : _saveFailed
            ? Loc.Pick("偏好设置无法保存。请检查数据目录权限。", "Could not save settings. Check access to the data folder.")
            : _feedback?.Invoke() ?? "";
    public bool HasNote => Note.Length != 0;

    public string Status => _phase switch
    {
        Phase.Checking => Loc.Pick("正在检查正式版…", "Checking stable releases…"),
        Phase.Downloading => Loc.Pick("正在下载更新包…", "Downloading update package…"),
        Phase.Verifying => Loc.Pick("正在校验更新包签名…", "Verifying update signature…"),
        Phase.Handoff => Loc.Pick("正在准备重启安装，请勿关闭程序…", "Preparing to restart. Keep the app open…"),
        Phase.Failed => _detail?.Invoke() ?? Loc.Pick("下载失败，未安装。请重试。", "Download failed. Retry to continue."),
        Phase.Canceled => Loc.Pick("已取消，未安装任何更新。", "Canceled. Nothing was installed."),
        Phase.Checked when Blocked => Loc.Pick("更新包未通过核验，已暂停安装。", "Verification failed. Installation paused."),
        Phase.Checked when Desktop.State == FeedState.Limited => RateLimitStatus(_checkRetryAt),
        Phase.Checked when Desktop.FailedCheck =>
            Loc.Pick("检查未完成，可稍后重试。", "Could not check for updates. Try again later."),
        Phase.Checked when NeedsAdminInstaller => Loc.Pick(
            "当前安装目录需要管理员权限，暂不支持内置更新。请从官方发布页下载安装器升级。",
            "The installation folder requires administrator permissions. Download the official installer from the release page to update."),
        Phase.Checked when CanRestart => Loc.Pick(
            "签名已验证。重启即可安装更新并保留草稿。",
            "Signature verified. Restart to install the update; your draft is saved."),
        Phase.Checked when Desktop.State == FeedState.Current =>
            Loc.Pick("当前已是最新正式版。", "You are up to date with the latest stable release."),
        Phase.Checked when HasRelease && !Desktop.CanSelect =>
            Loc.Pick("没有匹配的更新包，请查看官方发布页。", "No matching package. See the official release page."),
        Phase.Checked when HasRelease =>
            Loc.Pick("发现新的正式版，下载前需要你确认。", "A newer stable release is available. Download requires your approval."),
        _ => Loc.Pick("只检查正式版，下载前需要你确认。", "Stable releases only. Downloads require your approval."),
    };

    private string RateLimitStatus(DateTimeOffset? retryAt)
    {
        if (retryAt is not { } deadline)
            return Loc.Pick("GitHub 已限速。请稍后重试，或打开官方发布页。",
                "GitHub rate limit reached. Retry later or open the official release page.");
        if (deadline <= Now)
            return Loc.Pick("限速等待已结束，可以重试。", "The rate-limit wait has ended. You can retry now.");

        var local = deadline.ToLocalTime();
        return Loc.Pick($"GitHub 已限速。可在本地时间 {local:MM-dd HH:mm:ss} 后重试，或打开官方发布页。",
            $"GitHub rate limit reached. Retry after {local:MM-dd HH:mm:ss} local time or open the official release page.");
    }

    internal void SelectionChanged()
    {
        _phase = Phase.Checked;
        Refresh();
    }

    private void ClearNotice() => Desktop.Notified = false;

    private void RefreshPreferences(bool resetUnreadable = false)
    {
        var saved = AppDataPaths.LoadJsonWithBackupFallback(_file, s => JsonSerializer.Deserialize<UpdatePreferences>(s));
        _unreadable = saved.IsAllCorrupted;
        if (_unreadable)
        {
            // No automatic check or background save may reset an unreadable opt-out.
            _prefs = new(Automatic: false);
            ClearNotice();
            if (!resetUnreadable) throw new InvalidDataException("Unreadable update preferences.");
            if (File.Exists(_file))
            {
                if ((File.GetAttributes(_file) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Cannot safely back up update settings.");
                File.Copy(_file, _file + ".unreadable-" + Guid.NewGuid().ToString("N"), overwrite: false);
            }
            return;
        }
        var latest = saved.Value ?? new UpdatePreferences();
        _prefs = _localOptOut ? latest with { Automatic = false } : latest;
        if (!_prefs.Automatic || Desktop.Skipped) Desktop.Notified = false;
    }

    private bool Save(Func<UpdatePreferences, UpdatePreferences?> change, bool resetUnreadable = false)
    {
        try
        {
            using var gate = WriteLock.TryAcquire(_file, "update-preferences");
            if (!gate.IsHeld) { _saveFailed = true; return false; }
            RefreshPreferences(resetUnreadable);
            _saveFailed = false;
            var next = change(_prefs);
            if (next is null) return false;
            if (next.DesktopId is null) next = next with { DesktopId = Desktop.Target.Id };
            AppDataPaths.AtomicWriteWithBackup(_file, JsonSerializer.Serialize(next), maxRollingBackups: 1,
                validateExisting: s => JsonSerializer.Deserialize<UpdatePreferences>(s) is not null);
            _prefs = next;
            _unreadable = false;
            return true;
        }
        catch { _saveFailed = true; return false; }
    }

    private static bool Due(UpdatePreferences p, DateTimeOffset now) =>
        p.Automatic && (p.Attempt is not { } last || now < last || now - last >= TimeSpan.FromHours(4));

    internal void Refresh()
    {
        OnPropertyChanged(string.Empty);
        Desktop.Refresh();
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

    private UpdatePreferences MarkSeen(UpdatePreferences prefs, DateTimeOffset now, bool notify, bool onlyNotified = false)
    {
        if (Desktop.State != FeedState.Available || Desktop.Release is not { } release) return prefs;
        if (onlyNotified && !Desktop.Notified) return prefs;
        var reminder = prefs.For(Desktop);
        if (notify && (Desktop.Notified || !reminder.Due(release.Version, now))) return prefs;
        return prefs.With(Desktop, reminder with { Reminded = release.Version, ReminderTime = now });
    }

    internal void TryNotify()
    {
        OnPropertyChanged(nameof(HasNotice));
        if (_phase != Phase.Checked || !CanCheck || !_prefs.Automatic || !_canNotify() || CanDiscard) return;
        var now = Now;
        bool DueForNotice(UpdatePreferences p) =>
            !Desktop.Notified && Desktop.State == FeedState.Available && Desktop.Release is { } r && p.For(Desktop).Due(r.Version, now);
        if (!DueForNotice(_prefs)) return;
        if (!Save(p => !p.Automatic || !DueForNotice(p) ? null : MarkSeen(p, now, notify: true)))
        {
            Refresh();
            return;
        }
        Desktop.Notified = true;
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
        cts.Dispose();
        Refresh();
        OperationEnded?.Invoke();
    }

    [RelayCommand]
    private Task CheckAsync() => CheckCoreAsync(background: false);

    private static async Task<(FeedState State, ReleaseInfo? Release, DateTimeOffset? RetryAt)> CheckOneAsync(
        UpdateComponent item, string current, CancellationToken token)
    {
        try
        {
            var found = await item.Operations.Check(current, token);
            return (found is null ? FeedState.Current : FeedState.Available, found, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        { return (FeedState.Limited, null, (ex as ReleaseRateLimitException)?.RetryAt); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
        { return (FeedState.Offline, null, null); }
        catch { return (FeedState.Invalid, null, null); }
    }

    private async Task CheckCoreAsync(bool background)
    {
        if (!CanCheck) return;
        var now = Now;
        DateTimeOffset? previousAttempt = null;
        var attemptId = Guid.NewGuid();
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
                RefreshPreferences();
                if (!_prefs.Automatic) cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            if (!background) ClearNotice();
            _launcher = _inspectLauncher();
            _checkRetryAt = desktop.RetryAt;
            Desktop.SetResult(desktop.State, desktop.Release);
            if (desktop.State == FeedState.Available && desktop.Release?.PackageUrl is not null)
                _installWritable = _canInstallInPlace();
            _phase = Phase.Checked;
            var completed = Now;
            if (!background)
                Save(p => MarkSeen(p with { Attempt = completed, AttemptId = null }, completed, notify: false));
            else if (recorded)
                Save(p => p.AttemptId == attemptId ? p with { AttemptId = null } : null);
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

    [RelayCommand]
    private void OpenPage(UpdateComponent? item)
    {
        var link = (item ?? Desktop).Page;
        try { _shell.OpenUri(link); }
        catch { _feedback = () => Loc.Pick("浏览器打开失败，请复制链接。", "Could not open the browser. Copy the link instead."); Refresh(); }
    }

    [RelayCommand]
    private void CopyLink(UpdateComponent? item)
    {
        var link = (item ?? Desktop).Page;
        try { _shell.SetClipboardText(link); _feedback = () => Loc.Pick("官方发布页链接已复制。", "Official release link copied."); }
        catch { _feedback = () => Loc.Pick("剪贴板暂不可用，请重试。", "Clipboard unavailable. Try again."); }
        Refresh();
    }

    [RelayCommand]
    private void Details() => ShowDetails?.Invoke();

    internal void MarkDetailsViewed()
    {
        ClearNotice();
        Refresh();
    }

    [RelayCommand]
    private void Later()
    {
        if (!HasRelease) return;
        Save(p => MarkSeen(p, Now, notify: false, onlyNotified: Desktop.Notified));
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
            _feedback = null;
        }
        Refresh();
    }

    internal void Shutdown()
    {
        _closed = true;
        Cancel();
        Desktop.ForgetArchive();
    }
}
