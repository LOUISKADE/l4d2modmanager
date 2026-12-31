using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Core.Environment;
using L4D2Mods.Desktop.Behaviors;
using L4D2Mods.Desktop.Coordinators;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Verification;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== DATA DIRECTORY & ENVIRONMENT HEALTH ====================
    public string DataRootPathText => _workDirectory;

    public string DataRootModeText => _usesCustomDataRoot ? Loc.Pick("指定工作目录", "Custom work directory") : AppDataPaths.ResolveRoot().Mode switch
    {
        "portable" => Loc.Pick("便携模式 (portable_data)", "Portable Mode (portable_data)"),
        "env-override" => Loc.Pick("环境变量覆盖目录", "Environment Override"),
        _ => Loc.Pick("标准用户目录 (%LOCALAPPDATA%)", "Standard User Data (%LOCALAPPDATA%)"),
    };

    public string? DataRootWarningText => !_usesCustomDataRoot && AppDataPaths.ResolveRoot().Warning is { } warning
        ? Loc.Pick(warning, "Portable data is not writable. Check permissions before saving changes.")
        : null;
    public bool HasDataRootWarning => !string.IsNullOrWhiteSpace(DataRootWarningText);
    public Tone DataRootHealthTone => HasDataRootWarning ? Tone.Pending : Tone.Neutral;
    public string DataRootHealthBadgeText => HasDataRootWarning
        ? Loc.Pick("目录受限", "Restricted")
        : Loc.Pick("当前目录", "In use");

    private bool HasUnverifiedAccess => _targetGuard.GameDirectoryWriteCapability == WriteCapability.Unknown;

    public Tone WriteCapabilityTone => !HasInstallation || HasUnverifiedAccess
        ? Tone.Neutral
        : (IsGameDirectoryReadOnly ? Tone.Pending : Tone.Ok);

    public string WriteCapabilityBadgeText => !HasInstallation
        ? Loc.Pick("未定位", "Not Found")
        : HasUnverifiedAccess ? Loc.Pick("未测写权限", "Not tested")
        : (IsGameDirectoryReadOnly ? Loc.Pick("只读受限", "Read-Only") : Loc.Pick("可写正常", "Writable"));

    partial void OnHasInstallationChanged(bool value)
    {
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
    }

    partial void OnIsGameDirectoryReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        var path = DataRootPathText;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
            _shellService.RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"无法打开数据目录：{ex.Message}", $"Could not open the data folder — {ex.Message}"), "error");
        }
    }

    // ==================== DIAGNOSTICS, CAPABILITIES & CRASH MONITOR (PCL2-STYLE) ====================
    public ObservableCollection<CapabilityRowViewModel> Capabilities { get; } = new();
    public ObservableCollection<string> DiagnosticLogs { get; } = new();

    [ObservableProperty] private ScanPerformanceTelemetry? _latestScanTelemetry;
    [ObservableProperty] private MemoryBudgetReport? _latestMemoryBudget;
    [ObservableProperty] private bool _launchInDebugMode = false;
    [ObservableProperty] private bool _isCrashDialogOpen;
    [ObservableProperty] private CrashDiagnosisReport? _latestCrashReport;
    [ObservableProperty] private bool _isCrashRawLogExpanded;

    partial void OnLaunchInDebugModeChanged(bool value) => OnLaunchOptionsChanged();

    public string MemoryBudgetHeadline => LatestMemoryBudget is { } b
        ? Loc.Pick($"启用 {b.EnabledVpkCount} 个 VPK · {b.EnabledTotalBytes / 1073741824d:F2} GiB · 大型贴图 {b.OversizedTextureCount} 张",
            $"{b.EnabledVpkCount} enabled VPKs · {b.EnabledTotalBytes / 1073741824d:F2} GiB · {b.OversizedTextureCount} large textures")
        : Loc.Pick("尚未评估游戏负载", "Load estimate unavailable");

    public string MemoryBudgetAdvice => LatestMemoryBudget is not { } b
        ? Loc.Pick("刷新模组库后，可查看启用包体积、超大贴图与文件异常。", "Refresh the library to check enabled files, large textures and file issues.")
        : (b.RiskLevel switch
        {
            MemoryRiskLevel.HighRisk => Loc.Pick("游戏为 32 位。建议先减少高分辨率贴图和模型，再测试换图。", "Try fewer high-resolution textures and models, then test map changes in the 32-bit game."),
            MemoryRiskLevel.Caution when b.EnabledVpkCount >= 65 => Loc.Pick("启用包较多。可尝试合并外观与音效包，减少游戏挂载的文件数。", "Consider bundling cosmetic and audio mods to reduce the number of files the game mounts."),
            MemoryRiskLevel.Caution when b.BrokenOrPlaceholderCount == 0 => Loc.Pick("建议精简大型贴图和模型，再测试换图。", "Try fewer large textures and models before changing maps."),
            _ => Loc.Pick("此估算基于文件体积和数量，实际内存占用随场景变化。", "This estimate uses file sizes and counts. Actual memory use varies by scene."),
        }) + (b.BrokenOrPlaceholderCount > 0
            ? Loc.Pick($" 库内有 {b.BrokenOrPlaceholderCount} 项无法按 VPK 读取，请查看各项原因。",
                $" {b.BrokenOrPlaceholderCount} library items could not be read as VPKs. Review their details.")
            : string.Empty);

    private ModItemViewModel[] BrokenDraftTargets()
    {
        if (LatestMemoryBudget is not { BrokenModKeys.Count: > 0 } budget) return [];
        var keys = budget.BrokenModKeys.ToHashSet(StringComparer.Ordinal);
        // Retain the user's explicit exclusions when proposing draft changes.
        return _allMods.Where(m => m.DraftEnabled && m.HasEffectiveProblem && keys.Contains(m.StableKey)).ToArray();
    }

    public bool HasBrokenOrPlaceholderMods => BrokenDraftTargets().Length > 0;
    public string MemoryBudgetBadgeText => LatestMemoryBudget?.RiskLevel switch
    {
        MemoryRiskLevel.HighRisk => Loc.Pick("内存高风险", "High RAM Risk"),
        MemoryRiskLevel.Caution => Loc.Pick("负载偏高", "Elevated Load"),
        MemoryRiskLevel.Healthy => Loc.Pick("健康可控", "Healthy"),
        _ => Loc.Pick("未体检", "Pending"),
    };

    public Tone MemoryBudgetTone => LatestMemoryBudget?.RiskLevel switch
    {
        MemoryRiskLevel.HighRisk => Tone.Danger,
        MemoryRiskLevel.Caution => Tone.Pending,
        MemoryRiskLevel.Healthy => Tone.Ok,
        _ => Tone.Neutral,
    };

    partial void OnLatestMemoryBudgetChanged(MemoryBudgetReport? value)
    {
        OnPropertyChanged(nameof(MemoryBudgetHeadline));
        OnPropertyChanged(nameof(MemoryBudgetAdvice));
        OnPropertyChanged(nameof(HasBrokenOrPlaceholderMods));
        OnPropertyChanged(nameof(MemoryBudgetBadgeText));
        OnPropertyChanged(nameof(MemoryBudgetTone));
    }

    [RelayCommand]
    private async Task CleanupBrokenPlaceholdersAsync()
    {
        if (!CanChangeWorkspace() || _installation is not { } installation || !HasTrustedSnapshot) return;
        var budget = LatestMemoryBudget;
        var targets = BrokenDraftTargets();
        if (targets.Length == 0)
        {
            ShowToast(Loc.Pick("草稿中没有可停用的异常包。", "No flagged mods are enabled in this draft."));
            return;
        }

        var names = string.Join(Environment.NewLine, targets.Select(m => m.DisplayName));
        var result = await ConfirmLocalizedAsync(() => new ConfirmRequest
        {
            Title = Loc.Pick($"将 {targets.Length} 个异常包标记为待停用？", $"Stage {targets.Length} flagged mods for disabling?"),
            Message = Loc.Pick("只更新草稿。已选的其他改动会保留，不会删除文件或写入游戏。请核对全部待应用项后，再点击「应用更改」。",
                "Only the draft will change. Existing edits stay in place. No files will be deleted or written to the game. Review all pending changes before applying."),
            DetailText = names,
            PrimaryButtonText = Loc.Pick("标记为待停用", "Stage changes"),
            CancelButtonText = Loc.Pick("取消", "Cancel"),
            DefaultFocus = ConfirmDefaultFocus.Cancel,
            Tone = Tone.Pending,
        });
        if (result != ConfirmResult.Primary) return;
        if (IsBusy || !HasTrustedSnapshot || !ReferenceEquals(installation, _installation)
            || !ReferenceEquals(budget, LatestMemoryBudget) || !targets.SequenceEqual(BrokenDraftTargets()))
        {
            ShowToast(Loc.Pick("库或草稿已变化，请重新核对异常包。", "The library or draft changed. Review flagged mods again."), "warning");
            return;
        }

        if (!CanChangeWorkspace()) return;
        foreach (var mod in targets) mod.SetDraftSilent(false);
        if (!TryRecalculatePending()) return;
        ShowToast(Loc.Pick($"已将 {targets.Length} 个异常包标记为待停用。请核对全部 {PendingChangeCount} 项改动后再应用。",
            $"Staged {targets.Length} flagged mods. Review all pending changes ({PendingChangeCount}) before applying."), "info");
    }

    public string LatestScanPerformanceSummary => LatestScanTelemetry is { } scan
        ? Loc.Pick($"扫描 {scan.TotalMods} 项 · {scan.TotalMs:F0} ms · 复用 {scan.IndexReused} · 重建 {scan.IndexRebuilt} · 跳过 {scan.SkippedMods}",
            $"{scan.TotalMods} mods · {scan.TotalMs:F0} ms · {scan.IndexReused} reused · {scan.IndexRebuilt} rebuilt · {scan.SkippedMods} skipped")
        : Loc.Pick("尚未执行扫描", "No scan yet");
    public string LaunchArgsSummary => Loc.Pick($"生效参数　{EffectiveLaunchArgsPreview}", $"Launch options  {EffectiveLaunchArgsPreview}");
    public bool HasLatestCrashReport => LatestCrashReport is not null;
    public bool HasCrashSuspects => LatestCrashReport is not null && LatestCrashReport.SuspectMods.Count > 0;
    private CrashDiagnosisReport? CurrentDiagnosis => LatestCrashReport is { } report
        ? CrashAnalyzer.ConsistentDiagnosis(report) : null;

    public Tone LatestCrashTone => CurrentDiagnosis switch
    {
        null => Tone.Neutral,
        { IsAbnormalExit: true } => Tone.Danger,
        { PrimaryCauseTitle: CrashAnalyzer.MemoryWarningTitle } => Tone.Pending,
        { KeyErrorLines.Count: > 0 } or { SuspectMods.Count: > 0 } => Tone.Pending,
        { ExitCode: null } => Tone.Neutral,
        _ => Tone.Ok,
    };

    public string LatestCrashBadgeText => LatestCrashTone switch
    {
        Tone.Danger => Loc.Pick("异常退出", "Abnormal exit"),
        Tone.Pending when CurrentDiagnosis?.PrimaryCauseTitle == CrashAnalyzer.MemoryWarningTitle =>
            Loc.Pick("内存压力提示", "Memory warning"),
        Tone.Pending => Loc.Pick("日志有告警", "Warnings"),
        Tone.Ok => Loc.Pick("正常退出", "Normal exit"),
        _ => HasLatestCrashReport ? Loc.Pick("未见致命错误", "No fatal error found") : Loc.Pick("无记录", "None"),
    };

    // The analyzer also writes the original text to technical reports. Only project the
    // display fields here. Unknown messages, paths, user titles and raw lines stay intact.
    public CrashDiagnosisReport? DisplayedCrashReport => LatestCrashReport is { } report ? DescribeCrash(report) : null;

    internal static CrashDiagnosisReport DescribeCrash(CrashDiagnosisReport report)
    {
        report = CrashAnalyzer.ConsistentDiagnosis(report);
        if (!Loc.IsEnglish) return report;
        var (title, explanation, advice) = report.PrimaryCauseTitle switch
        {
            "地图实体数超出引擎上限 (ED_Alloc)" =>
                ("Entity limit reached (ED_Alloc)", "The map or a script tried to spawn more entities than the engine could allocate.",
                    "Try disabling spawn or effects scripts, then test a different map."),
            "32 位进程内存耗尽闪退 (OOM)" =>
                ("Possible memory exhaustion", "The logs or process measurements suggest memory pressure in the 32-bit game.",
                    "Test a smaller set of high-resolution textures and models."),
            CrashAnalyzer.MemoryWarningTitle =>
                ("Memory warning", "High memory usage or a memory warning was detected. There is no clear evidence of an abnormal exit.",
                    "If the game stutters, try fewer high-resolution models or textures and compare the next peak reading."),
            "3D 模型渲染异常 (studiorender.dll)" or "模型文件数据异常" =>
                ("Possible model rendering error", "The game reported a problem rendering model data.",
                    "Temporarily disable recent character or weapon replacements one at a time."),
            "贴图材质 / DX9 渲染崩溃" =>
                ("Material or DirectX 9 error", "The rendering module reported an error. Check texture files and video memory.",
                    "Check material paths and retest recent texture packs one at a time."),
            "玩法脚本 / 服务端逻辑报错" =>
                ("Gameplay or server script error", "The game reported a script or server error.",
                    "Check script paths and line numbers, then retest recent gameplay scripts one at a time."),
            "联机一致性校验未通过 (sv_consistency)" =>
                ("Server consistency check failed", "Check which file the server named in the rejection message.",
                    "Try joining with an unmodified multiplayer loadout."),
            "游戏引擎报错，异常退出" =>
                ("Game engine error", "The log records an engine error. The exact cause of the abnormal exit is unknown.",
                    "Check the last console errors and recent mod changes, then retest the same map."),
            "游戏正常退出（发现非致命资源告警）" =>
                ("Resource warnings", "The log includes warnings about game assets. No fatal exit was detected.",
                    "Review the matching files and retest one change at a time on the same map."),
            "未检测到致命崩溃特征" =>
                ("No fatal error detected", "The available records contain no clear evidence of a crash.",
                    "If the game closed unexpectedly, enable Debug Log and reproduce the issue."),
            var text when text.StartsWith("游戏异常退出（", StringComparison.Ordinal) =>
                ("Unexpected exit", $"Exit code {report.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} · Exception {report.FaultingExceptionCode ?? "unknown"}.",
                    "Review the log and export a redacted report. Matching paths alone cannot identify the cause."),
            _ => (report.PrimaryCauseTitle, report.PrimaryCauseExplanation, report.SuggestedAction),
        };
        return report with
        {
            PrimaryCauseTitle = title,
            PrimaryCauseExplanation = explanation,
            SuggestedAction = advice,
            SuspectMods = report.SuspectMods.Select(mod =>
                mod.ResourceWarnings is { Count: > 0 }
                    ? mod with { Reason = ResourceWarning.FormatGroup(mod.ResourceWarnings, english: true) }
                    : mod.Reason.StartsWith("游戏拒绝加载这个 VPK", StringComparison.Ordinal)
                    ? mod with { Reason = "The game rejected this VPK. Check the file in the library and consider staging it off." }
                    : mod.Reason.StartsWith("崩溃前引擎报错提到的 ", StringComparison.Ordinal) ||
                      mod.Reason.StartsWith("该 MOD 提供了日志告警中的 ", StringComparison.Ordinal)
                    ? mod with { Reason = $"Files also mentioned in the log — {mod.MatchedPaths.Count}. Check the files before disabling this mod." }
                    : mod).ToArray(),
        };
    }

    public string CrashPhysicalMemory => LatestCrashReport is { PeakWorkingSetMb: > 0 } report
        ? $"{report.PeakWorkingSetMb:F0} MB" : "—";
    public string CrashVirtualMemory => LatestCrashReport is { PeakVirtualMemoryMb: > 0 } report
        ? $"{report.PeakVirtualMemoryMb:F0} MB" : "—";
    public string CrashFaultModule => LatestCrashReport?.FaultingModule ?? Loc.Pick("未捕获", "Unknown");
    public string CrashAdvice => DisplayedCrashReport is { } report
        ? Loc.Pick($"建议　{report.SuggestedAction}", report.SuggestedAction)
        : string.Empty;

    public string LatestCrashCapturedTimeText => LatestCrashReport is null
        ? Loc.Pick("尚未捕获", "Not captured")
        : LatestCrashReport.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public string LatestCrashRawLogText
    {
        get
        {
            if (LatestCrashReport is null)
            {
                return string.Empty;
            }

            var prefix = LatestCrashReport.IsConsoleSampled
                ? Loc.Pick("日志已分段取样。条数仅代表已读取的部分。", "Sampled log. Counts cover only the sections read.") + Environment.NewLine
                : "";
            if (LatestCrashReport.KeyErrorLines.Count > 0)
            {
                return prefix + string.Join(Environment.NewLine, LatestCrashReport.KeyErrorLines);
            }

            if (LatestCrashReport.ConsoleLogTail.Count > 0)
            {
                return prefix + string.Join(Environment.NewLine, LatestCrashReport.ConsoleLogTail.TakeLast(40));
            }

            return prefix + Loc.Pick("未捕获到 console.log 报错行。可开启诊断日志后重试。", "No errors captured in console.log. Enable Debug Log and retry.");
        }
    }

    public string CrashRawLogToggleText => IsCrashRawLogExpanded
        ? Loc.Pick("收起原始日志", "Hide Raw Log")
        : Loc.Pick("展开原始日志", "Show Raw Log");

    public string LatestCrashHeadline => LatestCrashReport is null
        ? Loc.Pick(
            "暂无崩溃或诊断记录（游戏异常退出时会自动弹窗，也可随时点击下方手动扫描）",
            "No crash or diagnostic report yet (auto-captures on abnormal exit, or click Scan Logs below)")
        : $"[{LatestCrashReport.CapturedUtc.ToLocalTime():MM-dd HH:mm}] {DisplayedCrashReport!.PrimaryCauseTitle}" +
          (LatestCrashReport.FaultingModule is not null ? $" · {Loc.Pick("故障模块", "Faulting Module")} {LatestCrashReport.FaultingModule}" : string.Empty);

    partial void OnLatestScanTelemetryChanged(ScanPerformanceTelemetry? value) =>
        OnPropertyChanged(nameof(LatestScanPerformanceSummary));

    partial void OnIsCrashDialogOpenChanged(bool value)
    {
        IsCrashRawLogExpanded = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
    }

    partial void OnLatestCrashReportChanging(CrashDiagnosisReport? value) => IsCrashRawLogExpanded = false;

    partial void OnIsCrashRawLogExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(CrashRawLogToggleText));

    partial void OnLatestCrashReportChanged(CrashDiagnosisReport? value)
    {
        OnPropertyChanged(nameof(DisplayedCrashReport));
        OnPropertyChanged(nameof(CrashPhysicalMemory));
        OnPropertyChanged(nameof(CrashVirtualMemory));
        OnPropertyChanged(nameof(CrashFaultModule));
        OnPropertyChanged(nameof(CrashAdvice));
        OnPropertyChanged(nameof(HasLatestCrashReport));
        OnPropertyChanged(nameof(HasCrashSuspects));
        OnPropertyChanged(nameof(LatestCrashHeadline));
        OnPropertyChanged(nameof(LatestCrashTone));
        OnPropertyChanged(nameof(LatestCrashBadgeText));
        OnPropertyChanged(nameof(LatestCrashCapturedTimeText));
        OnPropertyChanged(nameof(LatestCrashRawLogText));
    }

    [RelayCommand]
    private void ToggleCrashRawLog() => IsCrashRawLogExpanded = !IsCrashRawLogExpanded;

    // ==================== DIAGNOSTICS & EXTERNAL SHELL COMMANDS ====================
    [RelayCommand]
    private async Task ChooseGameFolderAsync()
    {
        if (IsBusy) return;
        var folder = _fileDialogService.PickFolder(Loc.Pick("选择 Left 4 Dead 2 安装目录（或 left4dead2 子目录）", "Choose Left 4 Dead 2 or its left4dead2 subfolder"));
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await LoadAndIndexAsync(folder);
        }
    }

    [ObservableProperty] private bool _isVerifyingIndex;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task VerifyLibraryIndexAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || _installation is null) return;
        IsVerifyingIndex = true;
        try
        {
            await LoadAndIndexInternalAsync(_installation.InstallRoot, skipPreFlush: false,
                triggerBackgroundWorkshopSync: false, verifyDigests: true, cancellationToken: cancellationToken);
        }
        finally { IsVerifyingIndex = false; }
    }

    [RelayCommand]
    private async Task RunWriteCheckAsync()
    {
        if (_installation is null || IsBusy) return;
        if (IsGameRunning || IsLaunchPending || !SteamLocator.IsGameConfirmedStopped())
        {
            ShowLocalizedToast("请确认游戏已退出，再测试写入权限。", "Exit the game before testing write access.", "warning");
            return;
        }
        var installation = _installation;
        var (cap, problem) = await Task.Run(() => GameProbe.ProbeWriteCapability(installation.AddonsRoot));
        if (!ReferenceEquals(_installation, installation)) return;
        _targetGuard.UpdateGameDirectoryWriteCapability(installation, cap, problem);
        SyncWriteCapabilityDisplay();
        OnPropertyChanged(nameof(WriteCapabilityTone));
        OnPropertyChanged(nameof(WriteCapabilityBadgeText));
        LoadCapabilities();
        if (problem is not null) DiagnosticLogs.Add($"[write-check] {problem}");
        ShowToast(cap == WriteCapability.Writable ? Loc.Pick("addons 目录读写权限正常。", "The addons folder passed the write test.") : WriteCapabilityText,
            cap == WriteCapability.Writable ? "success" : "warning");
    }

    [RelayCommand]
    private void OpenWorkshopPage(string? workshopId)
    {
        if (string.IsNullOrWhiteSpace(workshopId)) return;
        try
        {
            _shellService.OpenUri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}");
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"无法打开浏览器：{ex.Message}", $"Could not open the browser — {ex.Message}"), "error");
        }
    }

    [RelayCommand]
    private void OpenInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            _shellService.RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"无法打开资源管理器：{ex.Message}", $"Could not open Explorer — {ex.Message}"), "error");
        }
    }

    // ==================== CRASH DIAGNOSIS COMMANDS ====================
    [RelayCommand]
    private async Task RunManualCrashDiagnosisAsync()
    {
        if (_installation is null || IsBusy) return;
        var lease = BeginBusy("crash-diagnosis", Loc.Pick("正在分析 console.log、Windows 崩溃事件与本机 VPK 索引…", "Checking console.log, Windows events and the local VPK index…"));

        try
        {
            var inst = _installation;
            var titles = _allMods.ToDictionary(m => m.StableKey, m => m.DisplayName, StringComparer.Ordinal);
            var report = await Task.Run(() =>
                _crashAnalyzer.Analyze(inst, exitCode: null, peakWorkingSetMb: 0, peakVirtualMb: 0,
                    DateTimeOffset.UtcNow.AddHours(-2), TimeSpan.Zero, titles));

            LatestCrashReport = report;
            IsCrashDialogOpen = true;
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"崩溃诊断异常：{ex.GetType().Name}: {ex.Message}", $"Could not analyze the logs — {ex.Message}"), "error");
        }
        finally
        {
            EndBusy(ref lease);
        }
    }

    [RelayCommand]
    private void OpenCrashDialog()
    {
        if (LatestCrashReport is not null)
        {
            IsCrashDialogOpen = true;
        }
        else
        {
            ShowToast(Loc.Pick("目前还没有已保存的诊断报告，请先点击「扫描当前日志」。", "Use Scan Logs to create a diagnostic report first."), "info");
        }
    }

    [RelayCommand]
    private void CloseCrashDialog() => IsCrashDialogOpen = false;

    [RelayCommand]
    private Task ExportLatestCrashReportAsync() => ExportCrashAsync(false);

    [RelayCommand]
    private Task ExportFullCrashReportAsync() => ExportCrashAsync(true);

    private async Task ExportCrashAsync(bool includePrivateDetails)
    {
        if (LatestCrashReport is null)
        {
            if (_installation is not null)
            {
                await RunManualCrashDiagnosisAsync();
            }

            if (LatestCrashReport is null) return;
        }

        var report = LatestCrashReport;
        if (includePrivateDetails)
        {
            var choice = await ConfirmLocalizedAsync(() => new ConfirmRequest
            {
                Title = Loc.Pick("导出含原始日志的完整报告？", "Export a report with raw logs?"),
                Message = Loc.Pick("压缩包可能包含电脑用户名、本机路径、Steam 账号、MOD 名称和聊天内容。仅在本机排查时使用，分享前请检查。",
                    "Raw logs can contain usernames, paths, Steam IDs, mod names and chat. Review the files before sharing."),
                PrimaryButtonText = Loc.Pick("导出完整报告", "Export full report"),
                CancelButtonText = Loc.Pick("取消", "Cancel"),
                DefaultFocus = ConfirmDefaultFocus.Cancel,
                Tone = Tone.Pending,
            });
            if (choice != ConfirmResult.Primary) return;
        }
        var targetPath = _fileDialogService.PickSaveFile(
            title: includePrivateDetails ? Loc.Pick("导出完整报告", "Export full report") : Loc.Pick("导出脱敏报告", "Export redacted report"),
            defaultFileName: includePrivateDetails ? "safehouse-full-private.zip" : "safehouse-diagnostic.zip",
            filter: Loc.Pick("诊断报告压缩包 (*.zip)|*.zip", "Diagnostic report (*.zip)|*.zip"));

        if (string.IsNullOrWhiteSpace(targetPath)) return;

        try
        {
            await Task.Run(() => _crashAnalyzer.ExportReportZip(report, targetPath, includePrivateDetails));
            ShowToast(includePrivateDetails
                ? Loc.Pick("已导出含原始日志的报告，分享前请检查隐私。", "Full report saved. Check it for private information before sharing.")
                : Loc.Pick("已导出脱敏报告，不含原始日志和文件路径。", "Redacted report saved without raw logs or file paths."), "success");
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"导出报告失败：{ex.Message}", $"Could not export report — {ex.Message}"), "error");
        }
    }

    [RelayCommand]
    private void CopyCrashSummary()
    {
        if (LatestCrashReport is null) return;
        try
        {
            var text = _crashAnalyzer.FormatPlainTextSummary(LatestCrashReport);
            _shellService.SetClipboardText(text);
            ShowToast(Loc.Pick("已复制脱敏摘要，不含日志、路径及 MOD 名称。", "Redacted summary copied without logs, paths or mod names."), "success");
        }
        catch (Exception ex)
        {
            ShowToast(Loc.Pick($"复制失败：{ex.Message}", $"Could not copy — {ex.Message}"), "error");
        }
    }

    // ==================== RUNTIME ENVIRONMENT READINESS (v3.5) ====================
    private void LoadCapabilities()
    {
        EnsureAppearanceSubscriptions();
        Capabilities.Clear();

        // 1. 游戏目录与 addonlist.txt 状态
        if (_installation is null)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("未定位", "Not Found"),
                Usable = false,
                Evidence = "installation",
                CustomBadgeText = Loc.Pick("未定位目录", "Not Detected"),
                CustomBadgeTone = Tone.Pending,
                Note = Loc.Pick(
                    "尚未检测到 Left 4 Dead 2 安装目录；点击上方「更改目录…」手动指定即可使用全部功能。",
                    "Left 4 Dead 2 folder not detected yet; click 'Change Folder…' above to select it manually."),
            });
        }
        else if (_baselineDocument?.Problem is { } listProblem)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("清单异常", "List Issue"),
                Usable = false,
                Evidence = _baselineDocument.Path,
                CustomBadgeText = Loc.Pick("清单异常", "List Issue"),
                CustomBadgeTone = Tone.Danger,
                Note = Loc.Pick(
                    $"addonlist.txt 读取异常：{listProblem}",
                    $"addonlist.txt issue: {listProblem}"),
                ActionLabel = Loc.Pick("检查并修复", "Repair list"),
                ActionCommand = RepairAddonListCommand,
            });
        }
        else if (HasUnverifiedAccess)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = "unknown",
                Usable = false,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = WriteCapabilityBadgeText,
                CustomBadgeTone = Tone.Neutral,
                Note = Loc.Pick("已找到游戏。扫描不会写入目录，点击「测写权限」可检查 addons 的写入权限。", "Game detected. Scanning is read-only. Use Test Write to check the addons folder."),
                ActionLabel = Loc.Pick("测写权限", "Test Write"),
                ActionCommand = RunWriteCheckCommand,
            });
        }
        else if (IsGameDirectoryReadOnly)
        {
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("只读", "Read-Only"),
                Usable = false,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = Loc.Pick("目录只读", "Read-Only"),
                CustomBadgeTone = Tone.Pending,
                Note = Loc.Pick(
                    "游戏目录当前无写入权限，仅支持只读查看；检查文件夹权限或关闭占用后点击「测写权限」。",
                    "Game folder is currently read-only; check folder permissions and click 'Test Write'."),
                ActionLabel = Loc.Pick("重新测写", "Retest Write"),
                ActionCommand = RunWriteCheckCommand,
            });
        }
        else
        {
            var buildSuffix = string.IsNullOrWhiteSpace(BuildIdText) || BuildIdText == "—"
                ? string.Empty
                : $" · Build {BuildIdText}";
            Capabilities.Add(new CapabilityRowViewModel
            {
                Code = "L4D2",
                Name = Loc.Pick("游戏目录与配置", "Game Directory & Config"),
                Status = Loc.Pick("正常", "OK"),
                Usable = true,
                Evidence = _installation.InstallRoot,
                CustomBadgeText = Loc.Pick("已就绪", "Ready"),
                CustomBadgeTone = Tone.Ok,
                Note = Loc.Pick(
                    $"已定位游戏目录{buildSuffix}，支持安全快照写入与 UTF-8/BOM 严格防乱码保护。",
                    $"Game folder detected{buildSuffix} with atomic snapshot writes and strict UTF-8/BOM protection."),
            });
        }

        // 2. 分区文件系统与 NTFS 硬链接支持（本地化免热加载插件前置条件）
        var fsFormat = TryGetDriveFormat(_installation?.InstallRoot);
        var isNtfs = string.Equals(fsFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "NTFS",
            Name = Loc.Pick("硬链接免热加载支持", "NTFS Hardlink Support"),
            Status = string.IsNullOrWhiteSpace(fsFormat) ? "—" : fsFormat,
            Usable = isNtfs,
            Evidence = fsFormat ?? "unknown",
            CustomBadgeText = isNtfs
                ? Loc.Pick("支持 (NTFS)", "NTFS Ready")
                : (string.IsNullOrWhiteSpace(fsFormat)
                    ? Loc.Pick("待定位目录", "Pending")
                    : Loc.Pick($"不支持 ({fsFormat})", $"Unsupported ({fsFormat})")),
            CustomBadgeTone = isNtfs ? Tone.Ok : (string.IsNullOrWhiteSpace(fsFormat) ? Tone.Neutral : Tone.Pending),
            Note = isNtfs
                ? Loc.Pick(
                    "游戏分区为 NTFS。建立硬链接失败时会使用副本，需额外磁盘空间。",
                    "Game drive uses NTFS. If linking fails, staging requires space for a copy.")
                : (string.IsNullOrWhiteSpace(fsFormat)
                    ? Loc.Pick("定位游戏目录后自动检测分区是否支持 NTFS 硬链接。", "Automatically checked once the game folder is located.")
                    : Loc.Pick(
                        $"当前分区格式为 {fsFormat}，不支持 NTFS 硬链接；仍可正常使用 VPK 合包加速与冲突混搭。",
                        $"Drive format is {fsFormat} (hardlinks unavailable); VPK bundling and conflict mixing still work normally.")),
        });

        // 3. Steamworks 官方接口运行库与 Steam 客户端状态
        var hasSteamApiDll = File.Exists(Path.Combine(AppContext.BaseDirectory, "steam_api64.dll"))
                             || File.Exists(Path.Combine(AppContext.BaseDirectory, "Native", "win-x64", "steam_api64.dll"));
        var verifiedSteamSession = CanUseAccountSubscriptions;

        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "STEAM",
            Name = Loc.Pick("Steamworks 工坊接口", "Steamworks Workshop Bridge"),
            Status = hasSteamApiDll
                ? (verifiedSteamSession ? "online" : "standby")
                : "offline",
            Usable = hasSteamApiDll && verifiedSteamSession,
            Evidence = hasSteamApiDll ? "steam_api64.dll" : "missing",
            CustomBadgeText = hasSteamApiDll
                ? (verifiedSteamSession ? Loc.Pick("已检测到", "Detected") : Loc.Pick("待确认会话", "Check sign-in"))
                : Loc.Pick("仅离线模式", "Offline Only"),
            CustomBadgeTone = hasSteamApiDll ? (verifiedSteamSession ? Tone.Ok : Tone.Patched) : Tone.Neutral,
            Note = hasSteamApiDll
                ? (verifiedSteamSession
                    ? Loc.Pick(
                        "已检测到接口文件和 Steam 会话，订阅与退订仍需 Steam 确认账号和连接状态。",
                        "Steam session and library found. Account and connection are checked when used.")
                    : Loc.Pick(
                        "已内置 steam_api64.dll；本地管理随时可用，需要工坊订阅或云端退订时启动 Steam 即可。",
                        "steam_api64.dll bundled; start Steam whenever you need Workshop subscribe or cloud unsubscribe."))
                : Loc.Pick(
                    "当前源码构建未附带 steam_api64.dll；本地扫描、冲突混搭、硬链接/合包与离线分享均不受影响。",
                    "Source build without steam_api64.dll; local scanning, conflict mixing, staging/bundling, and offline sharing work fully."),
        });

        // 4. 索引库与安全运行引擎
        Capabilities.Add(new CapabilityRowViewModel
        {
            Code = "ENGINE",
            Name = Loc.Pick("索引缓存与进程检测", "Index & process checks"),
            Status = IsReadOnlyMode ? "read-only" : !HasTrustedSnapshot ? "pending" : "active",
            Usable = HasTrustedSnapshot && !IsReadOnlyMode,
            Evidence = "SQLite v4",
            CustomBadgeText = IsReadOnlyMode ? Loc.Pick("只读降级", "Read-Only") : !HasTrustedSnapshot ? Loc.Pick("等待扫描", "Pending scan") : Loc.Pick("运行正常", "Active"),
            CustomBadgeTone = IsReadOnlyMode ? Tone.Pending : !HasTrustedSnapshot ? Tone.Neutral : Tone.Ok,
            Note = _indexFault is not null
                ? DescribeIndexFallback(_indexFault, HasTrustedSnapshot, null).Text
                : IsReadOnlyMode
                ? Loc.Pick(
                    "当前索引库处于只读降级模式，请检查上方数据目录写入权限。",
                    "Index database is in read-only fallback mode; check data directory write permissions above.")
                : !HasTrustedSnapshot ? Loc.Pick("库扫描完成后可查看索引使用情况。", "Index status is available after the library scan.")
                : Loc.Pick(
                    $"SQLite v4 热缓存已启用（当前已索引 {TotalModCount} 项 MOD），仅查询游戏进程状态，不注入游戏。",
                    $"SQLite v4 warm cache active ({TotalModCount} indexed mods), read-only process checks without injection."),
        });
    }

    private static string? TryGetDriveFormat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            return new DriveInfo(root).DriveFormat;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "l4d2-pack" : cleaned;
    }
}
