using CommunityToolkit.Mvvm.ComponentModel;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.ViewModels;

internal enum FeedState { Unchecked, Current, Available, Repair, Offline, Limited, Invalid }

// Each row owns exactly one fixed source, its confirmed candidate and its temporary file.
public sealed class UpdateComponent : ObservableObject
{
    private readonly AppUpdatesViewModel _owner;
    private bool _selected;
    private bool _invalidFeed;

    internal UpdateComponent(AppUpdatesViewModel owner, UpdateTarget target, UpdateOperations operations) =>
        (_owner, Target, Operations) = (owner, target, operations);

    internal UpdateTarget Target { get; }
    internal UpdateOperations Operations { get; }
    internal ReleaseInfo? Release { get; private set; }
    internal FeedState State { get; private set; }
    internal UpdateArchive? Archive { get; set; }
    internal bool Notified { get; set; }
    internal bool Rejected { get; set; }
    internal bool BlocksInstall => Rejected || _invalidFeed;
    internal bool IsLauncher => Target == UpdateTarget.Launcher;
    internal bool FailedCheck => State is FeedState.Offline or FeedState.Limited or FeedState.Invalid;
    internal string Page => FailedCheck ? Target.LatestPage : Release?.Page.AbsoluteUri ?? Target.LatestPage;
    internal bool NeedsDownload => CanSelect && !IsVerified;
    internal bool Skipped => Release is { } item && _owner.Reminder(this).Skipped == item.Version;

    public string Name => IsLauncher ? Loc.Pick("启动器", "Launcher") : Loc.Pick("主程序", "Manager");
    public bool CanSelect => State == FeedState.Available && Release?.PackageUrl is not null;
    public bool IsVerified => Archive is not null;
    public bool IsSelected
    {
        get => CanSelect && _selected;
        set
        {
            if (!_owner.CanCheck || !CanSelect || _selected == value) return;
            _selected = value;
            _owner.SelectionChanged();
        }
    }
    public bool CanRemind => State == FeedState.Available && _owner.CanCheck && !IsVerified;
    public string SkipLabel => Skipped ? Loc.Pick("恢复提醒", "Unskip version") : Loc.Pick("跳过此版本", "Skip version");
    public string StatusId => IsLauncher ? "UpdateLauncherStatus" : "UpdateDesktopStatus";
    public string OpenId => IsLauncher ? "UpdateOpenLauncher" : "UpdateOpen";
    public string CopyId => IsLauncher ? "UpdateCopyLauncher" : "UpdateCopy";
    public string SelectionId => IsLauncher ? "UpdateSelectLauncher" : "UpdateSelectDesktop";
    public string SkipId => IsLauncher ? "UpdateSkipLauncher" : "UpdateSkip";
    public override string ToString() => Summary;

    public string Summary
    {
        get
        {
            var installed = IsLauncher ? _owner.LauncherVersion is { } v ? "v" + v : "" : _owner.InstalledVersion;
            if (State != FeedState.Available || Release is not { } release) return $"{Name}  {installed}";
            var size = release.Size > 0 ? "   ·   " + FormatSize(release.Size) : "";
            return $"{Name}  {installed}  →  v{release.Version}{size}";
        }
    }
    internal static string FormatSize(long bytes) => bytes >= 1048576
        ? $"{bytes / 1048576d:F1} MB" : $"{Math.Max(0, (bytes + 1023) / 1024)} KB";

    public string Status => State switch
    {
        FeedState.Offline => Loc.Pick("未能检查，请稍后重试。", "Could not check. Try again later."),
        FeedState.Limited when IsVerified && Release is { } saved => Loc.Pick(
            $"已保留上次验证的 v{saved.Version} 更新包。重新检查通过后才可安装。",
            $"The verified v{saved.Version} download is saved. Check again before installing."),
        FeedState.Limited => Loc.Pick("本次未能确认最新版本。", "Could not confirm the latest version."),
        FeedState.Invalid => Loc.Pick("无法核实正式版信息，请重新检查。", "Could not verify this release. Check again."),
        FeedState.Repair => _owner.LauncherStatus,
        _ when Rejected => Loc.Pick("文件校验失败，请重新下载。", "File verification failed. Download again."),
        _ when IsVerified => Loc.Pick("下载完成，签名已验证。", "Downloaded and signature verified."),
        FeedState.Current => Loc.Pick("未发现更新的正式版。", "No newer stable release."),
        FeedState.Available when !CanSelect && Target.IsCompatibility =>
            Loc.Pick("暂无匹配的兼容版更新包。", "No matching compatibility package."),
        FeedState.Available when !CanSelect => Loc.Pick("暂无匹配的更新包。", "No matching update package."),
        FeedState.Available when Skipped => Loc.Pick("已跳过提醒，仍可手动选择。", "Reminders skipped. You can still select this update."),
        FeedState.Available => Loc.Pick("正式版", "Stable release") + $"   ·   {Release!.PublishedUtc.ToLocalTime():yyyy-MM-dd}",
        _ when IsLauncher && _owner.LauncherVersion is null => _owner.LauncherStatus,
        _ => Loc.Pick("尚未检查", "Not checked yet"),
    };

    internal void SetResult(FeedState state, ReleaseInfo? next)
    {
        State = state;
        // A timeout or a missing local file cannot overturn a prior integrity failure.
        if (state == FeedState.Invalid) _invalidFeed = true;
        if (state is FeedState.Available or FeedState.Current) _invalidFeed = false;
        if (FailedCheck && (IsVerified || Rejected)) return; // A failed refresh grants no new authority.
        var changed = Release is not { } old || next is null || old.Version != next.Version ||
            old.Page != next.Page || old.PackageUrl != next.PackageUrl || old.Size != next.Size ||
            !string.Equals(old.Digest, next.Digest, StringComparison.OrdinalIgnoreCase);
        Release = next;
        if (!changed) return;
        ForgetArchive();
        Notified = false;
        if (state is FeedState.Available or FeedState.Current) Rejected = false;
        _selected = CanSelect && !Skipped;
    }

    internal void Unselect() => _selected = false;
    internal void Refresh() => OnPropertyChanged(string.Empty);

    internal void ForgetArchive()
    {
        var owned = Archive;
        Archive = null;
        owned?.Clean();
    }
}
