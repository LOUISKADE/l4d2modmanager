using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record AddonWatchNotificationUpdate
{
    public required bool Accepted { get; init; }
    public string? IgnoredReason { get; init; }
    public required bool HasPendingNotification { get; init; }
    public required string BannerText { get; init; }
    public required bool HasSourceWarning { get; init; }
    public string? SanitizedDiagnosticLine { get; init; }
}

/// <summary>
/// 累积当前安装目录内尚未刷新的变动，排除自写补丁和已加载的清单。
/// 提示内容按当前游戏状态和语言生成，暂时隐藏清单变化不丢弃其他告警。
/// </summary>
public sealed class AddonWatchNotificationCoordinator
{
    private string? _currentNormalizedInstallRoot;
    private string? _lastLoadedAddonListSha256;
    private bool _hasVpkChanges;
    private bool _hasAddonListChange;
    private bool _hasOverflowRescan;
    private bool _hasSourceWarning;
    private int _pendingBatchCount;
    private long _lastBatchSequence;

    public string? CurrentNormalizedInstallRoot => _currentNormalizedInstallRoot;
    public string? LastLoadedAddonListSha256 => _lastLoadedAddonListSha256;
    public bool HasPendingNotification => HasAddonListChange || HasVpkChanges || HasOverflowRescan || HasSourceWarning;
    public bool HasVpkChanges => _hasVpkChanges;
    public bool HasAddonListChange => _hasAddonListChange;
    public bool HasOverflowRescan => _hasOverflowRescan;
    public bool HasSourceWarning => _hasSourceWarning;
    public int PendingBatchCount => _pendingBatchCount;
    public long LastBatchSequence => _lastBatchSequence;
    public string BannerText => FormatBanner(english: false, gameActive: false, listNoticeVisible: false);

    /// <summary>
    /// 切换或清空当前安装目录上下文；切换目录时立即清空旧目录残留提醒与配置基线摘要。
    /// </summary>
    public void SetCurrentInstallation(string? installRoot)
    {
        var normalized = string.IsNullOrWhiteSpace(installRoot)
            ? null
            : GameInstallation.NormalizeInstallRoot(installRoot);

        var switched = !OperationTargetGuard.PathsEqual(_currentNormalizedInstallRoot, normalized);
        _currentNormalizedInstallRoot = normalized;
        if (switched || normalized is null)
        {
            _lastLoadedAddonListSha256 = null;
            ResetNotificationState();
        }
    }

    /// <summary>
    /// 收到来自 <see cref="IAddonWatchController.BatchReady"/> 的稳定变化批次。
    /// 应在 UI 线程或串行调度上下文内调用。
    /// </summary>
    public AddonWatchNotificationUpdate HandleBatch(AddonWatchBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (_currentNormalizedInstallRoot is null
            || !OperationTargetGuard.PathsEqual(_currentNormalizedInstallRoot, batch.NormalizedInstallRoot))
        {
            return CreateIgnored("install-mismatch");
        }

        // 1) 判断 addonlist.txt 变动是否已经反映在管理器本轮已加载的基线中（同 SHA-256 的延迟自写批次忽略；
        //    若外部改写为其他内容（含回退回旧 SHA1）或被删除，摘要不再匹配仍会准确提示）。
        var batchSha = NormalizeSha256(batch.AddonListSha256);
        var addonListAlreadyLoaded = batch.HasAddonListChange
            && batchSha is not null
            && _lastLoadedAddonListSha256 is not null
            && string.Equals(batchSha, _lastLoadedAddonListSha256, StringComparison.OrdinalIgnoreCase);
        var effectiveAddonListChange = batch.HasAddonListChange && !addonListAlreadyLoaded;

        // 2) 判断 VPK 变动是否全部属于管理器自身生成的补丁文件（覆盖补丁 / VMT 修复补丁）
        var vpkOnlySelfManaged = batch.HasVpkChanges
            && (batch.OnlySelfManagedVpkChanges || batch.OnlySelfManagedPatch);
        var effectiveVpkChanges = batch.HasVpkChanges && !vpkOnlySelfManaged;

        var effectiveOverflow = batch.HasOverflowRescan;
        var effectiveSourceWarning = batch.HasSourceWarning;

        if (!effectiveVpkChanges
            && !effectiveAddonListChange
            && !effectiveOverflow
            && !effectiveSourceWarning)
        {
            var reason = (addonListAlreadyLoaded, vpkOnlySelfManaged || batch.OnlySelfManagedPatch) switch
            {
                (true, true) => "self-managed-patch-and-loaded-addonlist",
                (true, false) => "already-loaded-addonlist",
                (false, true) => "self-managed-patch",
                _ => "empty-batch",
            };
            return CreateIgnored(reason);
        }

        _hasVpkChanges |= effectiveVpkChanges;
        _hasAddonListChange |= effectiveAddonListChange;
        _hasOverflowRescan |= effectiveOverflow;
        _hasSourceWarning |= effectiveSourceWarning;
        _pendingBatchCount++;
        if (batch.Sequence > _lastBatchSequence)
        {
            _lastBatchSequence = batch.Sequence;
        }

        // 严格脱敏：绝不输出完整本地路径、Steam 账号或 MOD 名称
        var sanitizedLog =
            $"[watch] batch=#{batch.Sequence} vpk={(effectiveVpkChanges ? 1 : 0)} addonlist={(effectiveAddonListChange ? 1 : 0)} " +
            $"overflow={(effectiveOverflow ? 1 : 0)} srcWarn={(effectiveSourceWarning ? 1 : 0)} " +
            $"groups={batch.StableGroupKeys.Count} changed={batch.ChangedPaths.Count} deleted={batch.DeletedPaths.Count}";

        return new AddonWatchNotificationUpdate
        {
            Accepted = true,
            HasPendingNotification = HasPendingNotification,
            BannerText = BannerText,
            HasSourceWarning = _hasSourceWarning,
            SanitizedDiagnosticLine = sanitizedLog,
        };
    }

    /// <summary>用户完成一次完整刷新后清除待刷新横幅，并记录本轮已加载的 addonlist.txt 基线 SHA-256。</summary>
    public void ClearAfterRefresh(string? loadedAddonListSha256 = null)
    {
        _lastLoadedAddonListSha256 = NormalizeSha256(loadedAddonListSha256);
        ResetNotificationState();
    }

    /// <summary>用户手动隐藏当前横幅；若之后再发生新外部变化仍会重新提示。</summary>
    public void DismissBanner(bool keepListChange = false) => ResetNotificationState(keepListChange);

    /// <summary>隐藏专用清单提醒后，仍保留同一批次中的其他变化。</summary>
    public void DismissListChange()
    {
        _hasAddonListChange = false;
        if (!HasPendingNotification) _pendingBatchCount = 0;
    }

    private void ResetNotificationState(bool keepListChange = false)
    {
        _hasVpkChanges = false;
        if (!keepListChange) _hasAddonListChange = false;
        _hasOverflowRescan = false;
        _hasSourceWarning = false;
        if (!HasPendingNotification) _pendingBatchCount = 0;
    }

    private AddonWatchNotificationUpdate CreateIgnored(string reason) => new()
    {
        Accepted = false,
        IgnoredReason = reason,
        HasPendingNotification = HasPendingNotification,
        BannerText = BannerText,
        HasSourceWarning = _hasSourceWarning,
    };

    public string FormatBanner(bool english, bool gameActive, bool listNoticeVisible)
    {
        if (!HasPendingNotification) return string.Empty;

        // During mounting, a list rewrite alone is expected. Live sampling handles
        // missing and re-enabled items. Keep the pending change for the exit review.
        var details = new List<string>(4);
        if (HasVpkChanges) details.Add(english ? "VPK files changed" : "addons VPK 变动");
        if (HasAddonListChange && !gameActive && !listNoticeVisible)
            details.Add(english ? "addonlist.txt changed" : "addonlist.txt 外部更新");
        if (HasOverflowRescan) details.Add(english ? "a full rescan is needed" : "大量文件变化待重扫");
        if (HasSourceWarning) details.Add(english
            ? "some folders were unavailable and no uninstall was assumed"
            : "部分来源目录曾暂时不可访问（未视为卸载）");
        if (details.Count == 0) return string.Empty;

        if (english)
        {
            var action = gameActive ? "Refresh after exiting the game." : "Refresh to review changes.";
            return $"Game folder changes ({string.Join(", ", details)}). {action} Your draft and selection are preserved.";
        }
        var prompt = gameActive ? "请在退出游戏后刷新" : "点击刷新";
        return $"检测到游戏目录文件变化，{prompt}（{string.Join("、", details)}。当前草稿与选中项已保留）";
    }

    private static string? NormalizeSha256(string? sha256) =>
        string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim();
}
