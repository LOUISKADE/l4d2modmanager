using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;

namespace L4D2Mods.Desktop.Coordinators;

/// <summary>
/// 不可变快照版本标识：覆盖安装切换、库重新载入与有效草稿变化三个维度。
/// 任意维度变化都会立即使在途或已完成的草稿预检结果失效。
/// </summary>
public readonly record struct DraftSnapshotVersion(
    string NormalizedInstallRoot,
    long LibraryGeneration,
    long DraftGeneration);

/// <summary>后台草稿预检启动前捕获的完全不可变输入快照（后台任务绝不读取可变 VM/集合）。</summary>
public sealed record ConflictPreviewSnapshot
{
    public required long RequestId { get; init; }
    public required DraftSnapshotVersion SnapshotVersion { get; init; }
    public required GameInstallation Installation { get; init; }
    public required IReadOnlyDictionary<string, bool> EnabledOverrides { get; init; }
    public required IReadOnlyDictionary<string, string> TitleByKey { get; init; }
    public required bool PatchModDraftEnabled { get; init; }
}

/// <summary>当前界面正在消费的唯一冲突报告上下文（摘要、仅冲突筛选、详情卡片与覆盖补丁判定均源于此）。</summary>
public sealed record ActiveConflictReportState
{
    public required ConflictReportSource Source { get; init; }
    public required ConflictReport Report { get; init; }
    public required IReadOnlyDictionary<string, List<string>> PathsByMod { get; init; }
    public required DraftSnapshotVersion CapturedVersion { get; init; }

    /// <summary>
    /// 覆盖补丁在该报告中是否生效：
    /// 磁盘报告按补丁的 DiskEnabled 判定，草稿报告按预检快照捕获的 PatchModDraftEnabled 判定。
    /// </summary>
    public required bool PatchModEnabledInReport { get; init; }

    /// <summary>草稿预检完成后草稿又发生变化时立即置 true，清除旧绿色成功状态并提示重新预检。</summary>
    public bool IsStale { get; init; }

    public int SkippedMods => Report.SkippedMods;
    public bool HasUncheckedMods => Report.HasUncheckedMods;
}

public enum DraftPreviewOutcome
{
    Applied = 0,
    DiscardedStale = 1,
    Cancelled = 2,
    Failed = 3,
}

public sealed record DraftPreviewRunResult
{
    public required DraftPreviewOutcome Outcome { get; init; }
    public ActiveConflictReportState? AppliedState { get; init; }
    public string? ToastMessage { get; init; }
    public string ToastSeverity { get; init; } = "info";
    public Exception? Error { get; init; }
}

public sealed record ConflictBannerPresentation
{
    public required bool IsVisible { get; init; }
    public required string Text { get; init; }
    public required string BackgroundHex { get; init; }
    public required string ForegroundHex { get; init; }
    public required string EmptyStateText { get; init; }
    public required string EmptyStateGlyph { get; init; }
    public required string EmptyStateGlyphFg { get; init; }
    public required bool IsStaleDraftPreview { get; init; }
}

/// <summary>
/// A2 草稿冲突预检协调器：
/// - 显式单调请求号 + 快照版本（安装/库重载/草稿有效变化）；
/// - 后台预检仅接收不可变快照，返回时严格校验请求号与版本；
/// - 取消或丢弃旧结果时仅释放自身 BusyLease，绝不清除新任务的 IsBusy；
/// - 预检成功后再改草稿立即标记「草稿已变化，请重新预检」；
/// - 严格分离磁盘报告与草稿报告（含补丁生效状态与忽略后保持报告来源不变）；
/// - 未检查包（SkippedMods > 0）绝不宣称无冲突或给绿色成功态。
/// </summary>
public sealed class DraftConflictPreviewCoordinator
{
    public const string PreviewBusyCategory = "draft-preview";
    public const string StaleDraftBannerMessage = "草稿已变化，请重新预检（当前展示的是旧预检结果，仅供参考）";

    private readonly object _gate = new();
    private string _normalizedInstallRoot = string.Empty;
    private long _libraryGeneration;
    private long _draftGeneration;
    private long _latestRequestId;
    private CancellationTokenSource? _activePreviewCts;

    public ActiveConflictReportState? ActiveReport { get; private set; }

    public DraftSnapshotVersion CurrentVersion
    {
        get
        {
            lock (_gate)
            {
                return new DraftSnapshotVersion(_normalizedInstallRoot, _libraryGeneration, _draftGeneration);
            }
        }
    }

    public bool IsDraftPreviewActive => ActiveReport?.Source == ConflictReportSource.DraftPreview;
    public bool IsDraftPreviewStale => ActiveReport is { Source: ConflictReportSource.DraftPreview, IsStale: true };
    public int UncheckedModCount => ActiveReport?.SkippedMods ?? 0;

    /// <summary>开始加载新目录或刷新库时：取消在途旧预检并推进库版本，防止旧结果回写。</summary>
    public void BeginLibraryTransition(string? nextInstallRoot)
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _normalizedInstallRoot = string.IsNullOrWhiteSpace(nextInstallRoot)
                ? string.Empty
                : GameInstallation.NormalizeInstallRoot(nextInstallRoot);
            _libraryGeneration++;
            _latestRequestId++;
            toCancel = _activePreviewCts;
            _activePreviewCts = null;
        }

        SafeCancel(toCancel);
    }

    /// <summary>清空无快照状态的冲突报告，同时使所有在途预检失效。</summary>
    public void ClearReport(string? installRoot)
    {
        BeginLibraryTransition(installRoot);
        ActiveReport = null;
    }

    /// <summary>库扫描完成后提交磁盘报告（补丁状态按磁盘 DiskEnabled 判定）。</summary>
    public ActiveConflictReportState CommitDiskReport(
        GameInstallation installation,
        ConflictReport report,
        IReadOnlyDictionary<string, List<string>> pathsByMod,
        bool patchModDiskEnabled)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(pathsByMod);

        CancellationTokenSource? toCancel;
        DraftSnapshotVersion version;
        lock (_gate)
        {
            _normalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
            _libraryGeneration++;
            _latestRequestId++;
            version = new DraftSnapshotVersion(_normalizedInstallRoot, _libraryGeneration, _draftGeneration);
            toCancel = _activePreviewCts;
            _activePreviewCts = null;
        }

        SafeCancel(toCancel);

        ActiveReport = new ActiveConflictReportState
        {
            Source = ConflictReportSource.Disk,
            Report = report,
            PathsByMod = pathsByMod,
            CapturedVersion = version,
            PatchModEnabledInReport = patchModDiskEnabled,
            IsStale = false,
        };
        return ActiveReport;
    }

    /// <summary>
    /// 草稿发生有效变化（单项切换、批量启停、套用方案到草稿、放弃草稿、保留单项等）时调用：
    /// 1. 递增草稿版本并取消在途旧预检；
    /// 2. 若当前展示的是草稿预检报告，立即标为过期（IsStale = true），返回 true 提示 UI 刷新状态。
    /// </summary>
    public bool NotifyEffectiveDraftChanged()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _draftGeneration++;
            _latestRequestId++;
            toCancel = _activePreviewCts;
            _activePreviewCts = null;
        }

        SafeCancel(toCancel);

        if (ActiveReport is { Source: ConflictReportSource.DraftPreview } current)
        {
            var becameStale = !current.IsStale;
            ActiveReport = current with { IsStale = true };
            return becameStale || current.IsStale;
        }

        return false;
    }

    /// <summary>显式取消当前在途的草稿预检（例如用户点取消或切目录）。</summary>
    public void CancelActivePreview()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _latestRequestId++;
            toCancel = _activePreviewCts;
            _activePreviewCts = null;
        }

        SafeCancel(toCancel);
    }

    /// <summary>
    /// 捕获不可变快照并异步执行草稿冲突预检。
    /// 返回时严格校验请求编号与快照版本；旧结果或取消任务绝不污染当前状态或清除新任务的 IsBusy。
    /// </summary>
    public async Task<DraftPreviewRunResult> RunPreviewAsync(
        GameInstallation installation,
        IReadOnlyDictionary<string, bool> currentDraftOverrides,
        IReadOnlyDictionary<string, string> currentTitleByKey,
        bool patchModDraftEnabled,
        IConflictAnalyzer analyzer,
        BusyOperationCoordinator busyCoordinator,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(currentDraftOverrides);
        ArgumentNullException.ThrowIfNull(currentTitleByKey);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(busyCoordinator);

        var normalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);

        // 1) 在进入异步前同步捕获完全不可变的请求快照，后台不触碰任何可变状态。
        var overridesCopy = new Dictionary<string, bool>(currentDraftOverrides, StringComparer.Ordinal);
        var titlesCopy = new Dictionary<string, string>(currentTitleByKey, StringComparer.Ordinal);

        ConflictPreviewSnapshot request;
        CancellationTokenSource? previousCts;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken);

        lock (_gate)
        {
            if (!string.IsNullOrEmpty(_normalizedInstallRoot)
                && !string.Equals(_normalizedInstallRoot, normalizedInstallRoot, StringComparison.Ordinal))
            {
                cts.Dispose();
                return new DraftPreviewRunResult
                {
                    Outcome = DraftPreviewOutcome.DiscardedStale,
                };
            }

            if (string.IsNullOrEmpty(_normalizedInstallRoot))
            {
                _normalizedInstallRoot = normalizedInstallRoot;
            }

            previousCts = _activePreviewCts;
            _activePreviewCts = cts;
            var requestId = ++_latestRequestId;
            var version = new DraftSnapshotVersion(_normalizedInstallRoot, _libraryGeneration, _draftGeneration);

            request = new ConflictPreviewSnapshot
            {
                RequestId = requestId,
                SnapshotVersion = version,
                Installation = installation,
                EnabledOverrides = overridesCopy,
                TitleByKey = titlesCopy,
                PatchModDraftEnabled = patchModDraftEnabled,
            };
        }

        SafeCancel(previousCts);

        var lease = busyCoordinator.Acquire(PreviewBusyCategory, "正在按当前草稿配置预检冲突…");
        try
        {
            var report = await analyzer.AnalyzeAsync(
                request.Installation,
                request.EnabledOverrides,
                request.TitleByKey,
                cts.Token).ConfigureAwait(true);

            if (!IsRequestCurrent(request, cts.Token))
            {
                return new DraftPreviewRunResult
                {
                    Outcome = DraftPreviewOutcome.DiscardedStale,
                };
            }

            // 延续 Codex 基线优化：在后台线程构建按 MOD 分组的冲突路径索引，不阻塞 UI 线程。
            var pathsByMod = await Task.Run(() => report.BuildResourcePathsByMod(), cts.Token).ConfigureAwait(true);

            if (!IsRequestCurrent(request, cts.Token))
            {
                return new DraftPreviewRunResult
                {
                    Outcome = DraftPreviewOutcome.DiscardedStale,
                };
            }

            var applied = new ActiveConflictReportState
            {
                Source = ConflictReportSource.DraftPreview,
                Report = report,
                PathsByMod = pathsByMod,
                CapturedVersion = request.SnapshotVersion,
                PatchModEnabledInReport = request.PatchModDraftEnabled,
                IsStale = false,
            };
            ActiveReport = applied;

            var (message, severity) = FormatPreviewCompletionToast(report);
            return new DraftPreviewRunResult
            {
                Outcome = DraftPreviewOutcome.Applied,
                AppliedState = applied,
                ToastMessage = message,
                ToastSeverity = severity,
            };
        }
        catch (OperationCanceledException)
        {
            return new DraftPreviewRunResult
            {
                Outcome = DraftPreviewOutcome.Cancelled,
            };
        }
        catch (Exception ex)
        {
            if (!IsRequestCurrent(request, CancellationToken.None))
            {
                return new DraftPreviewRunResult
                {
                    Outcome = DraftPreviewOutcome.DiscardedStale,
                };
            }

            return new DraftPreviewRunResult
            {
                Outcome = DraftPreviewOutcome.Failed,
                Error = ex,
                ToastMessage = $"草稿预检异常：{ex.GetType().Name}: {ex.Message}",
                ToastSeverity = "error",
            };
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activePreviewCts, cts))
                {
                    _activePreviewCts = null;
                }
            }

            cts.Dispose();
            busyCoordinator.Release(lease);
        }
    }

    public ConflictBannerPresentation BuildBannerPresentation()
    {
        var active = ActiveReport;
        if (active is null)
        {
            return new ConflictBannerPresentation
            {
                IsVisible = false,
                Text = string.Empty,
                BackgroundHex = "#1A1816",
                ForegroundHex = "#9E968B",
                EmptyStateText = "当前没有待处理的资源冲突，或请在左侧选择一条冲突",
                EmptyStateGlyph = "OK",
                EmptyStateGlyphFg = "#8BC34A",
                IsStaleDraftPreview = false,
            };
        }

        if (active.Source == ConflictReportSource.DraftPreview && active.IsStale)
        {
            var extra = active.HasUncheckedMods
                ? $"；且旧预检曾有 {active.SkippedMods} 个启用包未能检查"
                : string.Empty;
            return new ConflictBannerPresentation
            {
                IsVisible = true,
                Text = $"注意：{StaleDraftBannerMessage}{extra}",
                BackgroundHex = "#33240A",
                ForegroundHex = "#FBBF24",
                EmptyStateText = "草稿已变化，请点击「按当前草稿重检」重新预检",
                EmptyStateGlyph = "WARN",
                EmptyStateGlyphFg = "#FBBF24",
                IsStaleDraftPreview = true,
            };
        }

        if (active.HasUncheckedMods)
        {
            var sourceLabel = active.Source == ConflictReportSource.DraftPreview ? "草稿预检报告" : "磁盘配置报告";
            return new ConflictBannerPresentation
            {
                IsVisible = true,
                Text = $"注意：{sourceLabel}：有 {active.SkippedMods} 个启用包未能检查（坏包或缺失分卷），无法确认无冲突（已检 {active.Report.AnalyzedMods}/{active.Report.EnabledMods} 个启用包）",
                BackgroundHex = "#33240A",
                ForegroundHex = "#FBBF24",
                EmptyStateText = $"注意：有 {active.SkippedMods} 个启用包未能检查，不能确认无冲突（请先检查坏包或缺失分卷）",
                EmptyStateGlyph = "WARN",
                EmptyStateGlyphFg = "#FBBF24",
                IsStaleDraftPreview = false,
            };
        }

        if (active.Source == ConflictReportSource.DraftPreview)
        {
            return new ConflictBannerPresentation
            {
                IsVisible = true,
                Text = $"当前展示：未提交草稿预检报告（已检查全部 {active.Report.AnalyzedMods} 个启用包，尚未写入 addonlist.txt）",
                BackgroundHex = "#0E293D",
                ForegroundHex = "#7DD3FC",
                EmptyStateText = "草稿预检未发现待处理的资源冲突（尚未写入磁盘）",
                EmptyStateGlyph = "OK",
                EmptyStateGlyphFg = "#8BC34A",
                IsStaleDraftPreview = false,
            };
        }

        return new ConflictBannerPresentation
        {
            IsVisible = true,
            Text = $"当前展示：磁盘当前配置报告（已检查全部 {active.Report.AnalyzedMods} 个启用包）",
            BackgroundHex = "#1A1816",
            ForegroundHex = "#9E968B",
            EmptyStateText = "当前没有待处理的资源冲突，或请在左侧选择一条冲突",
            EmptyStateGlyph = "OK",
            EmptyStateGlyphFg = "#8BC34A",
            IsStaleDraftPreview = false,
        };
    }

    public static (string Message, string Severity) FormatPreviewCompletionToast(ConflictReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var skipped = report.SkippedMods;
        var differing = report.DifferingCount;
        var ms = report.Elapsed.TotalMilliseconds;

        if (skipped > 0)
        {
            var msg = differing > 0
                ? $"草稿预检完成：发现 {differing} 条不同内容冲突，另有 {skipped} 个启用包未能检查，无法确认其余包无冲突（{ms:F0} ms）。"
                : $"草稿预检未完整完成：已检包未发现冲突，但有 {skipped} 个启用包未能检查，不能宣称无冲突（{ms:F0} ms）。";
            return (msg, "warning");
        }

        if (differing > 0)
        {
            return ($"草稿预检完成：发现 {differing} 条不同内容冲突（已检查全部 {report.AnalyzedMods} 个启用包，{ms:F0} ms）。", "warning");
        }

        return ($"草稿预检完成：未发现不同内容冲突（已检查全部 {report.AnalyzedMods} 个启用包，{ms:F0} ms）。", "success");
    }

    private bool IsRequestCurrent(ConflictPreviewSnapshot request, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return false;
        }

        lock (_gate)
        {
            return request.RequestId == _latestRequestId
                   && request.SnapshotVersion == new DraftSnapshotVersion(_normalizedInstallRoot, _libraryGeneration, _draftGeneration);
        }
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
