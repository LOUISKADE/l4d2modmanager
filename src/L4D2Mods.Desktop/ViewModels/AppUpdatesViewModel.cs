using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.ViewModels;

internal sealed record UpdatePreferences(bool Automatic = true, DateTimeOffset? Attempt = null,
    string? Skipped = null, string? Reminded = null, DateTimeOffset? ReminderTime = null);

internal sealed record UpdateOperations(
    Func<string, CancellationToken, Task<ReleaseInfo?>> Check,
    Func<ReleaseInfo, string, IProgress<DownloadProgress>?, CancellationToken, Task<string>> Download,
    Func<string, string, CancellationToken, Task> Verify,
    Func<DateTimeOffset> Clock)
{
    internal static UpdateOperations Create()
    {
        var client = new ReleaseClient();
        return new(client.CheckAsync, client.DownloadAsync, AppUpdateInstaller.VerifyAsync, () => DateTimeOffset.UtcNow);
    }
}

// All transitions run on the owning UI dispatcher. Checks never download or install anything.
public sealed partial class AppUpdatesViewModel : ObservableObject
{
    private const string Latest = "https://github.com/LOUISKADE/l4d2modmanager/releases/latest";
    private readonly UpdateOperations _operations;
    private readonly string _file;
    private readonly IShellService _shell;
    private readonly Func<bool> _canNotify;
    private readonly Func<string, string, Task> _handoff;
    private UpdatePreferences _prefs;
    private ReleaseInfo? _release;
    private DownloadProgress? _progress;
    private CancellationTokenSource? _active;
    private string? _verified;
    private UpdateArchive? _archive;
    private bool _background, _closed, _notice, _saveFailed;
    private enum Phase { Idle, Checking, Current, Available, Offline, Limited, CheckFailed, Downloading,
        Verifying, Ready, Handoff, Failed, Canceled }
    private Phase _phase;
    private string? _detail;
    private Func<string>? _feedback;

    internal AppUpdatesViewModel(string directory, IShellService shell, Func<bool> canNotify,
        Func<string, string, Task> handoff, UpdateOperations? operations = null)
    {
        _operations = operations ?? UpdateOperations.Create();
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
            Save(_prefs with { Automatic = value });
            if (!value)
            {
                _notice = false;
                if (_background) _active?.Cancel();
            }
            _feedback = null;
            Refresh();
        }
    }
    public bool HasRelease => _release is not null;
    public bool HasNotice => _notice && _canNotify();
    public bool IsWorking => _active is not null;
    public bool IsTransferring => _phase is Phase.Downloading or Phase.Verifying;
    public bool IsHandingOff => _phase == Phase.Handoff;
    public bool CanCheck => !IsWorking && !_closed;
    public bool CanCancel => IsWorking && !IsHandingOff;
    public bool CanDownload => CanCheck && _release?.PackageUrl is not null && _verified is null;
    public bool CanRestart => CanCheck && _verified is not null;
    public bool CanRemind => HasRelease && CanCheck && _verified is null;
    public bool HasProgress => IsTransferring || IsHandingOff || _phase == Phase.Checking;
    public bool IsIndeterminate => _phase != Phase.Downloading || _progress is not { Total: > 0 };
    public double Percent => _progress is { Total: > 0 } p ? Math.Clamp(100d * p.Received / p.Total, 0, 100) : 0;
    public string ProgressText => _phase == Phase.Downloading && _progress is { } p
        ? $"{Percent:F0}%   ·   {p.Received / 1048576d:F1} / {p.Total / 1048576d:F1} MB   ·   {p.BytesPerSecond / 1048576d:F2} MB/s"
        : "";
    public string Version => _release is { } release ? "v" + release.Version : "";
    public string InstalledVersion => AppVersionInfo.DisplayTag;
    public string Notes => string.IsNullOrWhiteSpace(_release?.Notes)
        ? Loc.Pick("本次发布没有附带说明。", "No release notes were provided.") : _release.Notes;
    public string ReleaseSummary => _release is { } release
        ? $"{InstalledVersion}  →  {Version}    ·    {release.PublishedUtc.ToLocalTime():yyyy-MM-dd}" +
            (release.Size > 0 ? $"    ·    {release.Size / 1048576d:F1} MB" : "") : InstalledVersion;
    public string CheckTime => AppUpdateInstaller.Distribution + "   ·   " + (_prefs.Attempt is { } time
        ? Loc.Pick($"上次检查尝试　{time.ToLocalTime():yyyy-MM-dd HH:mm}", $"Last attempt   {time.ToLocalTime():yyyy-MM-dd HH:mm}")
        : Loc.Pick("尚未检查", "Not checked yet"));
    private string Link => _release?.Page.AbsoluteUri ?? Latest;
    public string Notice => Loc.Pick($"发现新版本 {Version}", $"Update available  {Version}");
    public string CheckLabel => _phase is Phase.Offline or Phase.Limited or Phase.CheckFailed
        ? Loc.Pick("重新检查", "Retry check") : Loc.Pick("检查更新", "Check for updates");
    public string DownloadLabel => _phase is Phase.Failed or Phase.Canceled
        ? Loc.Pick("重新下载", "Retry download") : Loc.Pick("立即更新", "Update now");
    public string SkipLabel => _prefs.Skipped == _release?.Version
        ? Loc.Pick("恢复提醒", "Unskip version") : Loc.Pick("跳过此版本", "Skip version");
    public string Note => _saveFailed
        ? Loc.Pick("偏好设置无法保存。请检查数据目录权限。", "Could not save settings. Check access to the data folder.")
        : _feedback?.Invoke() ?? "";
    public bool HasNote => Note.Length != 0;
    public string Status => _phase switch
    {
        Phase.Checking => Loc.Pick("正在检查正式版…", "Checking stable releases…"),
        Phase.Current => Loc.Pick("当前没有更新的正式版。", "No newer stable release is available."),
        Phase.Available when _release?.PackageUrl is null =>
            Loc.Pick("此版本请从官方发布页手动安装。", "Install this version manually from the official release page."),
        Phase.Available when _prefs.Skipped == _release?.Version =>
            Loc.Pick("已跳过此版本，仍可手动更新。", "Skipped for reminders. You can still install this version."),
        Phase.Available => Loc.Pick("下载并校验后，由你确认重启安装。", "Download and verify first. You decide when to restart."),
        Phase.Offline => Loc.Pick("更新服务暂不可用。请检查网络连接或稍后重试。", "Update service unavailable. Check your connection or retry later."),
        Phase.Limited => Loc.Pick("已达到 GitHub 请求限制，请稍后重试。", "GitHub request limit reached. Try again later."),
        Phase.CheckFailed => Loc.Pick("无法确认正式版信息。请重试或打开官方发布页。", "Could not verify the release details. Retry or open the release page."),
        Phase.Downloading => Loc.Pick("正在下载更新…", "Downloading update…"),
        Phase.Verifying => Loc.Pick("正在校验安装包…", "Verifying the package…"),
        Phase.Ready => Loc.Pick("校验通过。重启将保存草稿，未应用的更改不会写入游戏。", "Verified. Restart saves your draft without applying it to the game."),
        Phase.Handoff => Loc.Pick("正在准备重启安装，请勿关闭程序…", "Preparing to restart. Keep the app open…"),
        Phase.Failed => _detail ?? Loc.Pick("下载或校验失败，未安装。请重试或打开官方发布页。", "Download or verification failed. Retry or open the release page."),
        Phase.Canceled => Loc.Pick("已取消。", "Canceled."),
        _ => Loc.Pick("只检查正式版，下载前需要你确认。", "Stable releases only. Downloads require your approval."),
    };

    private void Save(UpdatePreferences prefs)
    {
        _prefs = prefs;
        try
        {
            AppDataPaths.AtomicWriteWithBackup(_file, JsonSerializer.Serialize(prefs), maxRollingBackups: 1);
            _saveFailed = false;
        }
        catch { _saveFailed = true; }
    }

    internal void Refresh() => OnPropertyChanged(string.Empty);

    internal async Task TickAsync()
    {
        if (!_prefs.Automatic || !CanCheck) return;
        var elapsed = _operations.Clock() - (_prefs.Attempt ?? DateTimeOffset.MinValue);
        if (_verified is null && (elapsed < TimeSpan.Zero || elapsed >= TimeSpan.FromHours(4)))
            await CheckCoreAsync(background: true);
        TryNotify();
    }

    internal void TryNotify()
    {
        OnPropertyChanged(nameof(HasNotice));
        if (_closed || !_prefs.Automatic || _notice || !_canNotify() || IsWorking || _release is not { } release ||
            _verified is not null || release.Version == _prefs.Skipped) return;
        var now = _operations.Clock();
        if (_prefs.Reminded == release.Version && _prefs.ReminderTime is { } last &&
            now >= last && now - last < TimeSpan.FromDays(1)) return;
        Save(_prefs with { Reminded = release.Version, ReminderTime = now });
        _notice = true;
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

    private async Task CheckCoreAsync(bool background)
    {
        if (!CanCheck) return;
        _background = background;
        Save(_prefs with { Attempt = _operations.Clock() });
        var cts = Begin(Phase.Checking);
        try
        {
            var found = await _operations.Check(AppVersionInfo.FullVersion, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (found != _release) ForgetArchive();
            if (!background || _release?.Version != found?.Version) _notice = false;
            _release = found;
            _phase = found is null ? Phase.Current : _verified is null ? Phase.Available : Phase.Ready;
            if (found is not null && !background)
                Save(_prefs with { Reminded = found.Version, ReminderTime = _operations.Clock() });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { _phase = Phase.Canceled; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { _phase = Phase.Limited; }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
        { _phase = Phase.Offline; }
        catch { _phase = Phase.CheckFailed; }
        finally
        {
            _background = false;
            End(cts);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsHandingOff) _active?.Cancel();
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (!CanDownload || _release is not { } release) return;
        _notice = false;
        var cts = Begin(Phase.Downloading);
        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("Safehouse-Update-");
            var progress = new Progress<DownloadProgress>(value =>
            {
                if (!ReferenceEquals(_active, cts) || _phase != Phase.Downloading) return;
                _progress = value;
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(Percent));
                OnPropertyChanged(nameof(IsIndeterminate));
            });
            var path = await _operations.Download(release, directory.FullName, progress, cts.Token);
            _archive = await Task.Run(() => UpdateArchive.Capture(directory, path, release));
            cts.Token.ThrowIfCancellationRequested();
            _phase = Phase.Verifying;
            Refresh();
            await _operations.Verify(path, release.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            _verified = path;
            _phase = Phase.Ready;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { _phase = Phase.Canceled; }
        catch (Exception ex)
        {
            _detail = _phase == Phase.Verifying ? ex.Message : null;
            _phase = Phase.Failed;
        }
        finally
        {
            if (_verified is null || _closed) ForgetArchive();
            if (_archive is null && directory is not null)
            {
                try
                {
                    directory.Refresh();
                    if (directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        directory.Delete(recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            End(cts);
        }
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!CanRestart || _release is not { } release || _verified is not { } zip) return;
        var cts = Begin(Phase.Verifying);
        try
        {
            await _operations.Verify(zip, release.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            _phase = Phase.Handoff;
            Refresh();
            await _handoff(zip, release.Version);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { _phase = Phase.Canceled; }
        catch (Exception ex)
        {
            if (_phase == Phase.Verifying || !File.Exists(zip)) ForgetArchive();
            _detail = ex.Message;
            _phase = Phase.Failed;
        }
        finally { End(cts); }
    }

    [RelayCommand]
    private void OpenPage()
    {
        try { _shell.OpenUri(Link); }
        catch { _feedback = () => Loc.Pick("浏览器打开失败，请复制链接。", "Could not open the browser. Copy the link instead."); Refresh(); }
    }

    [RelayCommand]
    private void CopyLink()
    {
        try { _shell.SetClipboardText(Link); _feedback = () => Loc.Pick("官方发布页链接已复制。", "Official release link copied."); }
        catch { _feedback = () => Loc.Pick("剪贴板暂不可用，请重试。", "Clipboard unavailable. Try again."); }
        Refresh();
    }

    [RelayCommand]
    private void Details()
    {
        _notice = false;
        Refresh();
        ShowDetails?.Invoke();
    }

    [RelayCommand]
    private void Later()
    {
        if (_release is null) return;
        Save(_prefs with { Reminded = _release.Version, ReminderTime = _operations.Clock() });
        _notice = false;
        _feedback = () => Loc.Pick("已推迟此版本的提醒，24 小时内不再提示。", "Snoozed for 24 hours.");
        Refresh();
    }

    [RelayCommand]
    private void Skip()
    {
        if (!CanRemind || _release is null) return;
        var skip = _prefs.Skipped != _release.Version;
        Save(_prefs with { Skipped = skip ? _release.Version : null });
        _notice = false;
        _feedback = skip ? () => Loc.Pick("已跳过此版本。", "This version will not be announced again.")
            : () => Loc.Pick("已恢复版本提醒。", "Reminders restored.");
        Refresh();
    }

    internal void Shutdown()
    {
        _closed = true;
        Cancel();
        ForgetArchive();
    }

    private void ForgetArchive()
    {
        _verified = null;
        var owned = _archive;
        _archive = null;
        owned?.Clean();
    }
}
