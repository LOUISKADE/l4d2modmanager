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
/// C4 增量文件监听的保守提醒协调器（零 WPF 依赖，可直接单测）。
/// 阶段一策略：外部目录变化仅显示清晰的「检测到游戏目录文件变化，点击刷新」横幅，
/// 绝不自动应用草稿、绝不自动退订、绝不将瞬时缺源误判为卸载；
/// 同时过滤自写补丁文件与已反映在当前已加载基线中的同 SHA-256 <c>addonlist.txt</c> 延迟批次，防止假阳性横幅或自触发重扫循环。
/// </summary>
public sealed class AddonWatchNotificationCoordinator
{
    private string? _currentNormalizedInstallRoot;
    private string? _lastLoadedAddonListSha256;
    private bool _hasPendingNotification;
    private bool _hasVpkChanges;
    private bool _hasAddonListChange;
    private bool _hasOverflowRescan;
    private bool _hasSourceWarning;
    private int _pendingBatchCount;
    private long _lastBatchSequence;
    private string _bannerText = string.Empty;

    public string? CurrentNormalizedInstallRoot => _currentNormalizedInstallRoot;
    public string? LastLoadedAddonListSha256 => _lastLoadedAddonListSha256;
    public bool HasPendingNotification => _hasPendingNotification;
    public bool HasVpkChanges => _hasVpkChanges;
    public bool HasAddonListChange => _hasAddonListChange;
    public bool HasOverflowRescan => _hasOverflowRescan;
    public bool HasSourceWarning => _hasSourceWarning;
    public int PendingBatchCount => _pendingBatchCount;
    public long LastBatchSequence => _lastBatchSequence;
    public string BannerText => _bannerText;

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

        _hasPendingNotification = true;
        _hasVpkChanges |= effectiveVpkChanges;
        _hasAddonListChange |= effectiveAddonListChange;
        _hasOverflowRescan |= effectiveOverflow;
        _hasSourceWarning |= effectiveSourceWarning;
        _pendingBatchCount++;
        if (batch.Sequence > _lastBatchSequence)
        {
            _lastBatchSequence = batch.Sequence;
        }

        _bannerText = BuildBannerText();

        // 严格脱敏：绝不输出完整本地路径、Steam 账号或 MOD 名称
        var sanitizedLog =
            $"[watch] batch=#{batch.Sequence} vpk={(effectiveVpkChanges ? 1 : 0)} addonlist={(effectiveAddonListChange ? 1 : 0)} " +
            $"overflow={(effectiveOverflow ? 1 : 0)} srcWarn={(effectiveSourceWarning ? 1 : 0)} " +
            $"groups={batch.StableGroupKeys.Count} changed={batch.ChangedPaths.Count} deleted={batch.DeletedPaths.Count}";

        return new AddonWatchNotificationUpdate
        {
            Accepted = true,
            HasPendingNotification = _hasPendingNotification,
            BannerText = _bannerText,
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
    public void DismissBanner() => ResetNotificationState();

    private void ResetNotificationState()
    {
        _hasPendingNotification = false;
        _hasVpkChanges = false;
        _hasAddonListChange = false;
        _hasOverflowRescan = false;
        _hasSourceWarning = false;
        _pendingBatchCount = 0;
        _bannerText = string.Empty;
    }

    private AddonWatchNotificationUpdate CreateIgnored(string reason) => new()
    {
        Accepted = false,
        IgnoredReason = reason,
        HasPendingNotification = _hasPendingNotification,
        BannerText = _bannerText,
        HasSourceWarning = _hasSourceWarning,
    };

    private string BuildBannerText()
    {
        var details = new List<string>(3);
        if (_hasVpkChanges)
        {
            details.Add("addons VPK 变动");
        }

        if (_hasAddonListChange)
        {
            details.Add("addonlist.txt 外部更新");
        }

        if (_hasOverflowRescan)
        {
            details.Add("大量文件变化待重扫");
        }

        if (_hasSourceWarning)
        {
            details.Add("部分来源目录曾暂时不可访问（未视为卸载）");
        }

        var detailText = details.Count > 0
            ? $"（{string.Join("、", details)}；当前草稿与选中项已保留）"
            : "（当前草稿与选中项已保留）";

        return $"检测到游戏目录文件变化，点击刷新{detailText}";
    }

    private static string? NormalizeSha256(string? sha256) =>
        string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim();
}
