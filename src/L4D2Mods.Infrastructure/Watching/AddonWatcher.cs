using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Optimization;

namespace L4D2Mods.Infrastructure.Watching;

/// <summary>
/// 面向桌面端与上层协调器的结构化文件变化批次（C4）。
/// 已完成短时高频事件合并、分卷组整组稳态门控与自写补丁识别，不依赖轮询日志文件。
/// </summary>
public sealed record AddonWatchBatch
{
    public required string NormalizedInstallRoot { get; init; }
    public required long Sequence { get; init; }
    public required DateTimeOffset DetectedUtc { get; init; }
    public required bool HasVpkChanges { get; init; }
    public required bool HasAddonListChange { get; init; }

    /// <summary>批次发出时监听器观测到的 addonlist.txt SHA-256（文件不存在时为 null），供协调器过滤已加载基线的延迟自写批次。</summary>
    public string? AddonListSha256 { get; init; }

    public required bool HasOverflowRescan { get; init; }
    public required bool HasSourceWarning { get; init; }
    public string? WarningMessage { get; init; }

    /// <summary>仅包含管理器自身生成的补丁文件（覆盖补丁 / VMT 修复补丁）变化且无其他外部变化时为 true，便于 UI 忽略自写噪音。</summary>
    public required bool OnlySelfManagedPatch { get; init; }

    /// <summary>批次内 VPK 路径变化（不含 addonlist/溢出/源告警维度）是否全部属于管理器自写补丁文件。</summary>
    public bool OnlySelfManagedVpkChanges { get; init; }

    public IReadOnlyList<string> StableGroupKeys { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ChangedPaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeletedPaths { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 文件系统稳定性监听引擎：
/// - CLI 探针模式：传入 <c>outputPath</c> 时持续写入只追加 JSONL 时间线（向后兼容）；
/// - 桌面增量模式：<c>outputPath</c> 为 null 时零日志写盘，通过 <see cref="OnBatchReady"/> 推送稳态合并批次；
/// - 来源完整性防误删：<c>addons\</c> 或 <c>addons\workshop\</c> 瞬时不可访问/枚举失败时，绝不把瞬时缺源误判为卸载；
/// - 拆卷分组稳态门控：同一组 <c>_dir.vpk</c> 与 <c>_NNN.vpk</c> 全部稳定后再合并发出一次批次。
///
/// 只读：除 CLI 模式下写自己的 JSONL 输出文件外，绝不修改游戏目录。
/// </summary>
public sealed class AddonWatcher : IAsyncDisposable
{
    /// <summary>超过此大小的文件不算全量摘要，只记大小与修改时间。</summary>
    private const long MaxHashBytes = 128L * 1024 * 1024;

    private const string AddonListKey = "__addonlist.txt";
    private const string AddonListFileName = "addonlist.txt";

    private static readonly Regex SplitVolumeSuffixRegex = new(@"^(?<base>.+)_(?:dir|\d{3})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly GameInstallation _installation;
    private readonly string _normalizedInstallRoot;
    private readonly string? _outputPath;
    private readonly TimeSpan _reconcileInterval;
    private readonly TimeSpan _pollInterval;
    private readonly int _stableRoundsRequired;
    private readonly AddonListReader _addonListReader = new();

    private readonly ConcurrentQueue<RawEvent> _events = new();
    private readonly object _watchersGate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly Dictionary<string, FileState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _createdPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = new();
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _addonListSync = new();

    private StreamWriter? _writer;
    private int _sequence;
    private long _batchSequence;
    private DateTimeOffset _startedUtc;
    private int _reconcileRound;
    private IReadOnlyList<string> _lastAddonListKeys = Array.Empty<string>();
    private string? _lastAddonListSha;
    private string? _notifiedAddonListSha;
    private int _unchangedListRounds;
    private long _listAcknowledgement;
    private int _addonListChangeCount;
    private int _lastReconcileFileCount = -1;

    private int _overflowPending;
    private bool _addonListDirtyForBatch;
    private bool _overflowDirtyForBatch;
    private string? _sourceWarningForBatch;
    private TimeSpan _lastOverflowReconcile = TimeSpan.MinValue;
    private bool _hadWorkshopFiles;

    public AddonWatcher(
        GameInstallation installation,
        string? outputPath = null,
        TimeSpan? reconcileInterval = null,
        TimeSpan? pollInterval = null,
        int stableRoundsRequired = 2)
    {
        ArgumentNullException.ThrowIfNull(installation);
        _installation = installation;
        _normalizedInstallRoot = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        _outputPath = string.IsNullOrWhiteSpace(outputPath) ? null : outputPath;
        _reconcileInterval = reconcileInterval ?? TimeSpan.FromSeconds(10);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _stableRoundsRequired = Math.Max(1, stableRoundsRequired);
    }

    /// <summary>Console 上的实时摘要（CLI 模式 JSONL 落盘，桌面模式可不设）。</summary>
    public Action<string>? Live { get; init; }

    /// <summary>完成初始基线快照并挂上文件系统监听器后完成，供控制器精确等待就绪。</summary>
    internal Task ReadyTask => _readyTcs.Task;

    /// <summary>
    /// 桌面增量监听回调：仅在变更文件组稳定、或 addonlist/溢出/源异常需要通知时串行触发。
    /// 回调执行期间到达的新文件系统事件会安全排队并在下一批次合并，绝不丢失。
    /// </summary>
    public Func<AddonWatchBatch, CancellationToken, Task>? OnBatchReady { get; init; }

    /// <summary>
    /// 同步管理器已完成加载的 addonlist.txt 基线摘要（线程安全）。
    /// 既消除自写配置刷新后因轮询延迟引发的假阳性横幅，又能准确捕获后续外部工具将其改写或回退到旧内容。
    /// </summary>
    public void AcknowledgeLoadedAddonListSha256(string? sha256)
    {
        var normalized = string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim();
        var shouldRecheckDisk = false;
        lock (_addonListSync)
        {
            ++_listAcknowledgement;
            shouldRecheckDisk = !string.Equals(_lastAddonListSha, normalized, StringComparison.OrdinalIgnoreCase);
            _lastAddonListSha = _notifiedAddonListSha = normalized;
            _unchangedListRounds = 0;
            _addonListDirtyForBatch = false;
        }

        if (shouldRecheckDisk)
        {
            _events.Enqueue(new RawEvent(AddonListKey, "changed"));
        }
    }

    /// <summary>模拟/注入监听器缓冲区溢出，供测试确定性触发受控重扫。</summary>
    internal void NotifyWatcherErrorForTest(string? message = null)
    {
        Interlocked.Exchange(ref _overflowPending, 1);
        Live?.Invoke($"[watch] 监听器错误（injected）: {message ?? "buffer overflow"}；即将执行受控重扫。");
    }

    public async Task<WatchSummary> RunAsync(CancellationToken cancellationToken = default)
    {
        _startedUtc = DateTimeOffset.UtcNow;
        _clock.Reset();

        StreamWriter? ownedWriter = null;
        if (_outputPath is not null)
        {
            var outputDir = Path.GetDirectoryName(Path.GetFullPath(_outputPath));
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            ownedWriter = new StreamWriter(_outputPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            _writer = ownedWriter;
        }

        try
        {
            TakeInitialSnapshot();
            AttachWatchers();
            _clock.Start();
            _readyTcs.TrySetResult();

            string? initialSha;
            int initialKeyCount;
            lock (_addonListSync)
            {
                initialSha = _lastAddonListSha;
                initialKeyCount = _lastAddonListKeys.Count;
            }

            await WriteAsync(new WatchEvent
            {
                Kind = "watch-start",
                GameRoot = _installation.InstallRoot,
                GameDataRoot = _installation.GameDataRoot,
                FileCount = _states.Count - 1,
                AddonListSha256 = initialSha,
                AddonListKeys = initialKeyCount,
                ReconcileSeconds = (int)_reconcileInterval.TotalSeconds,
                Note = "只读观测；不写入游戏目录。",
            });

            Live?.Invoke($"[watch] 基线 {_states.Count - 1} 个文件，addonlist {initialKeyCount} 条。开始观察…");

            var lastReconcile = TimeSpan.Zero;

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_pollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Confirm once per subsequent poll. Multiple filesystem events in
                // one drain are not independent observations of a stable file.
                bool pendingList;
                lock (_addonListSync) pendingList = _addonListDirtyForBatch;
                if (pendingList && OnBatchReady is not null)
                    await HandleAddonListChangeAsync("verify", confirm: true);
                await DrainAsync();

                var hadOverflow = Interlocked.Exchange(ref _overflowPending, 0) == 1;
                if (hadOverflow)
                {
                    var minCooldown = _pollInterval;
                    if (_lastOverflowReconcile == TimeSpan.MinValue || _clock.Elapsed - _lastOverflowReconcile >= minCooldown)
                    {
                        _overflowDirtyForBatch = true;
                        await ReconcileAsync(isOverflowRescan: true);
                        _lastOverflowReconcile = _clock.Elapsed;
                        lastReconcile = _clock.Elapsed;
                    }
                    else
                    {
                        // 退避冷却中：延迟到下一周期再重扫，避免高频错误引发死循环
                        Interlocked.Exchange(ref _overflowPending, 1);
                    }
                }
                else
                {
                    await AdvancePendingStabilityAsync();

                    if (_clock.Elapsed - lastReconcile >= _reconcileInterval)
                    {
                        await ReconcileAsync(isOverflowRescan: false);
                        lastReconcile = _clock.Elapsed;
                    }
                }

                await FlushReadyBatchAsync(cancellationToken);
            }

            await DrainAsync();
            await ReconcileAsync(isOverflowRescan: false);

            _clock.Stop();
            var summary = BuildSummary();

            await WriteAsync(new WatchEvent
            {
                Kind = "watch-stop",
                DurationSeconds = (int)_clock.Elapsed.TotalSeconds,
                FileCount = _states.Count - 1,
                Note = summary.CreatedCount > 0 || summary.AddonListChangeCount > 0
                    ? "观察期内有变化，见 created / stable / addonlist-changed 事件。"
                    : "观察期内无文件级变化。",
            });

            return summary;
        }
        finally
        {
            _readyTcs.TrySetResult();
            DisposeWatchers();
            _writer = null;
            if (ownedWriter is not null)
            {
                await ownedWriter.DisposeAsync();
            }
        }
    }

    private WatchSummary BuildSummary()
    {
        int addonListChangeCount;
        lock (_addonListSync)
        {
            addonListChangeCount = _addonListChangeCount;
        }

        return new WatchSummary
        {
            StartedUtc = _startedUtc,
            DurationSeconds = (int)_clock.Elapsed.TotalSeconds,
            FinalFileCount = _states.Values.Count(s => !s.Deleted && s.RelativePath != AddonListKey),
            CreatedCount = _states.Values.Count(s => s.FirstSeenRound > 0 && s.RelativePath != AddonListKey),
            StableCount = _states.Values.Count(s => s.StableHash is not null && s.RelativePath != AddonListKey),
            IncompleteCount = _states.Values.Count(s => s.FirstSeenRound > 0 && !s.Stable && !s.Deleted && s.RelativePath != AddonListKey),
            ChangedCount = _states.Values.Count(s => s.ChangeCount > 0),
            AddonListChangeCount = addonListChangeCount,
            OutputPath = _outputPath ?? string.Empty,
            Sequence = _sequence,
            CreatedPaths = _createdPaths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>启动时枚举一次，作为「观察前状态」基线。已存在的文件不算新增。</summary>
    private void TakeInitialSnapshot()
    {
        foreach (var directory in EnumerateAddonDirectories())
        {
            _directories.TryAdd(ToRelative(directory.FullName), 0);
        }

        var enumResult = EnumerateAddonFilesWithCompleteness();
        foreach (var file in enumResult.Files)
        {
            var relative = ToRelative(file.FullName);
            if (IsManagerTempPath(relative))
            {
                continue;
            }

            if (IsWorkshopRelativePath(relative))
            {
                _hadWorkshopFiles = true;
            }

            _states[relative] = new FileState
            {
                RelativePath = relative,
                Bytes = file.Length,
                LastWriteUtc = file.LastWriteTimeUtc,
                FirstSeenRound = 0,
                Stable = true,
                EverStable = true,
                UnchangedRounds = _stableRoundsRequired,
            };
        }

        var addonList = _addonListReader.Read(_installation.AddonListPath);
        var initialSha = addonList.Exists ? addonList.Sha256 : null;
        var initialKeys = addonList.Entries.Select(e => e.NormalizedKey).ToArray();
        lock (_addonListSync)
        {
            if (_listAcknowledgement == 0) _lastAddonListSha = _notifiedAddonListSha = initialSha;
            else _events.Enqueue(new RawEvent(AddonListKey, "changed"));
            _lastAddonListKeys = initialKeys;
        }

        _states[AddonListKey] = new FileState
        {
            RelativePath = AddonListKey,
            Bytes = addonList.RawBytes.Length,
            LastWriteUtc = addonList.Exists ? File.GetLastWriteTimeUtc(_installation.AddonListPath) : DateTime.MinValue,
            FirstSeenRound = 0,
            Stable = true,
            EverStable = true,
            UnchangedRounds = _stableRoundsRequired,
            StableHash = initialSha,
        };
    }

    private void AttachWatchers()
    {
        DisposeWatchers();

        // 1) addons 递归（含 workshop 子目录）
        if (Directory.Exists(_installation.AddonsRoot))
        {
            TryAttach(_installation.AddonsRoot, includeSubdirectories: true, label: "addons");
        }
        else
        {
            Live?.Invoke($"[watch] addons 目录不存在: {_installation.AddonsRoot}");
        }

        // 2) 数据根目录，只为了看 addonlist.txt（不递归，避免把整个游戏目录都盯上）
        if (Directory.Exists(_installation.GameDataRoot))
        {
            TryAttach(_installation.GameDataRoot, includeSubdirectories: false, label: "gameData");
        }
    }

    private void TryAttach(string root, bool includeSubdirectories, string label)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
                EnableRaisingEvents = false,
            };

            watcher.Created += (_, e) => Enqueue(e.FullPath, "created");
            watcher.Changed += (_, e) => Enqueue(e.FullPath, "changed");
            watcher.Deleted += (_, e) => Enqueue(e.FullPath, "deleted");
            watcher.Renamed += (_, e) =>
            {
                Enqueue(e.OldFullPath, "renamed-from");
                Enqueue(e.FullPath, "renamed-to");
            };
            watcher.Error += (_, e) =>
            {
                Interlocked.Exchange(ref _overflowPending, 1);
                Live?.Invoke($"[watch] 监听器错误（{label}）: {e.GetException().Message}；即将执行受控重扫。");
            };

            watcher.EnableRaisingEvents = true;
            lock (_watchersGate)
            {
                _watchers.Add(watcher);
            }

            Live?.Invoke($"[watch] 监听 {root}{(includeSubdirectories ? "（含子目录）" : "")}");
        }
        catch (Exception ex)
        {
            watcher?.Dispose();
            Interlocked.Exchange(ref _overflowPending, 1);
            Live?.Invoke($"[watch] 无法挂载监听器（{label}）: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DisposeWatchers()
    {
        List<FileSystemWatcher> snapshot;
        lock (_watchersGate)
        {
            if (_watchers.Count == 0)
            {
                return;
            }

            snapshot = new List<FileSystemWatcher>(_watchers);
            _watchers.Clear();
        }

        foreach (var watcher in snapshot)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>把绝对路径归一成「相对 addons 的路径」，addonlist.txt 用固定键。</summary>
    private void Enqueue(string fullPath, string kind)
    {
        string key;
        if (IsAddonListFile(fullPath))
        {
            key = AddonListKey;
        }
        else
        {
            key = ToRelative(fullPath);
            if (key.StartsWith("..", StringComparison.Ordinal))
            {
                // 数据根下的其他文件与我们无关
                return;
            }

            if (IsManagerTempPath(key))
            {
                return;
            }
        }

        // 目录不是「文件事件」：FileSystemWatcher 对目录的新建/删除也会触发，
        // 不排掉就会在时间线上出现假的 created/deleted。
        if (key != AddonListKey)
        {
            if (Directory.Exists(fullPath))
            {
                _directories.TryAdd(key, 0);
                return;
            }

            if (_directories.ContainsKey(key))
            {
                return;
            }
        }

        _events.Enqueue(new RawEvent(key, kind));
    }

    private bool IsAddonListFile(string fullPath)
    {
        if (!Path.GetFileName(fullPath).Equals(AddonListFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(fullPath)) ?? string.Empty);
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_installation.GameDataRoot));
        return string.Equals(dir, expected, StringComparison.OrdinalIgnoreCase);
    }

    private async Task DrainAsync()
    {
        if (_events.IsEmpty)
        {
            return;
        }

        // 同一路径在这一批里合并，避免大文件写入或短时百次突发刷屏
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (_events.TryDequeue(out var raw))
        {
            if (merged.TryGetValue(raw.Key, out var existing))
            {
                merged[raw.Key] = existing == "created" ? "created" : raw.Kind;
            }
            else
            {
                merged[raw.Key] = raw.Kind;
            }
        }

        foreach (var (key, kind) in merged)
        {
            if (key == AddonListKey)
            {
                await HandleAddonListChangeAsync("watcher");
                continue;
            }

            await EmitFileEventAsync(key, kind, "watcher");
        }
    }

    private async Task EmitFileEventAsync(string relative, string kind, string source)
    {
        if (_directories.ContainsKey(relative) || IsManagerTempPath(relative))
        {
            return;
        }

        var absolute = Path.Combine(_installation.AddonsRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        var exists = File.Exists(absolute);

        if (!_states.TryGetValue(relative, out var state))
        {
            if (Directory.Exists(absolute))
            {
                _directories.TryAdd(relative, 0);
                return;
            }

            // 瞬时不存在的临时文件改名来源（例如 temp.part 已立刻改名为 123.vpk）：若不是基线文件且从未存在，忽略噪音
            if (!exists && kind is "deleted" or "renamed-from")
            {
                return;
            }

            state = new FileState
            {
                RelativePath = relative,
                FirstSeenRound = _reconcileRound + 1,
            };
            _states[relative] = state;
            if (IsWorkshopRelativePath(relative))
            {
                _hadWorkshopFiles = true;
            }

            kind = "created";
            _createdPaths.Add(relative);
            Live?.Invoke($"[watch] 出现 {relative}");
        }

        if (!exists)
        {
            if (state.Deleted)
            {
                return;
            }

            state.Deleted = true;
            state.Stable = true;
            // 若该文件只是从未稳定过的非 VPK 临时文件（如 Steam 下载临时改名），不触发误删通知
            state.DirtyForBatch = state.FirstSeenRound == 0 || state.EverStable || IsVpkPath(relative);

            await WriteAsync(new WatchEvent
            {
                Kind = kind.StartsWith("renamed", StringComparison.Ordinal) ? "renamed-from" : "deleted",
                RelativePath = relative,
                Source = source,
            });
            Live?.Invoke($"[watch] 删除 {relative}");
            return;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(absolute);
            if (!info.Exists)
            {
                return;
            }

            _ = info.Length;
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        state.Deleted = false;
        state.Bytes = info.Length;
        state.LastWriteUtc = info.LastWriteTimeUtc;
        state.ChangeCount++;
        state.UnchangedRounds = 0;
        state.Stable = false;
        state.DirtyForBatch = true;

        await WriteAsync(new WatchEvent
        {
            Kind = kind.StartsWith("renamed", StringComparison.Ordinal) ? "changed" : kind,
            RelativePath = relative,
            Source = source,
            Bytes = info.Length,
            MtimeUtc = info.LastWriteTimeUtc,
            Stable = false,
            Note = "大小仍在变化，等连续两轮核对不变后再算摘要。",
        });
    }

    private async Task AdvancePendingStabilityAsync()
    {
        foreach (var (relative, state) in _states)
        {
            if (relative == AddonListKey || state.Deleted || state.Stable)
            {
                continue;
            }

            var absolute = Path.Combine(_installation.AddonsRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(absolute))
            {
                // 文件在稳态前被删除/改名：标记删除并交由批次/核对收口
                state.Deleted = true;
                state.Stable = true;
                state.DirtyForBatch = state.FirstSeenRound == 0 || state.EverStable || IsVpkPath(relative);
                continue;
            }

            FileInfo info;
            long len;
            DateTime mtime;
            try
            {
                info = new FileInfo(absolute);
                len = info.Length;
                mtime = info.LastWriteTimeUtc;
            }
            catch
            {
                // 文件正被独占写入，保持不稳定
                state.UnchangedRounds = 0;
                continue;
            }

            if (state.Bytes != len || state.LastWriteUtc != mtime)
            {
                state.Bytes = len;
                state.LastWriteUtc = mtime;
                state.UnchangedRounds = 0;
                state.Stable = false;
                state.ChangeCount++;
                state.DirtyForBatch = true;
                continue;
            }

            state.UnchangedRounds++;
            if (state.UnchangedRounds >= _stableRoundsRequired)
            {
                await MarkFileStableAsync(relative, state, info);
            }
        }
    }

    private async Task MarkFileStableAsync(string relative, FileState state, FileInfo file)
    {
        state.Stable = true;
        state.StableSince = _clock.Elapsed;
        state.EverStable = true;
        if (_writer is not null)
        {
            state.StableHash = TryHash(file);
        }

        await WriteAsync(new WatchEvent
        {
            Kind = "stable",
            RelativePath = relative,
            Bytes = file.Length,
            MtimeUtc = file.LastWriteTimeUtc,
            Sha256 = state.StableHash,
            Stable = true,
            Note = state.StableHash is null
                ? "超过摘要上限或跳过摘要，仅记录大小与时间。"
                : state.ChangeCount > 0
                    ? $"暂未继续写入（此前变化 {state.ChangeCount} 次，连续 {state.UnchangedRounds} 轮不变）。不表示内容已完整，正文校验需另行确认。"
                    : "暂未继续写入。不表示内容已完整。",
        });
        Live?.Invoke($"[watch] 稳定 {relative} ({file.Length} 字节, {(state.StableHash is null ? "未算摘要" : state.StableHash[..16] + "…")})");
    }

    private async Task HandleAddonListChangeAsync(string source, bool confirm = false)
    {
        long acknowledged;
        lock (_addonListSync) acknowledged = _listAcknowledgement;
        var doc = _addonListReader.Read(_installation.AddonListPath);
        if (doc.Problem is not null)
        {
            // addonlist.txt 处于半写/可读性异常时不误触发配置变更批次，等待下轮核对
            lock (_addonListSync) _unchangedListRounds = 0;
            return;
        }

        var keys = doc.Entries.Select(e => e.NormalizedKey).ToArray();
        var currentSha = doc.Exists ? doc.Sha256 : null;

        string[] added;
        string[] removed;
        lock (_addonListSync)
        {
            if (acknowledged != _listAcknowledgement)
            {
                // A UI refresh won the race with this read. Recheck the disk
                // before treating the old sample as an external rollback.
                _events.Enqueue(new RawEvent(AddonListKey, "changed"));
                return;
            }
            if (string.Equals(currentSha, _lastAddonListSha, StringComparison.OrdinalIgnoreCase))
            {
                if (confirm && _addonListDirtyForBatch) ++_unchangedListRounds;
                _lastAddonListKeys = keys;
                return;
            }

            added = keys.Except(_lastAddonListKeys, StringComparer.Ordinal).ToArray();
            removed = _lastAddonListKeys.Except(keys, StringComparer.Ordinal).ToArray();
            _addonListChangeCount++;
            _unchangedListRounds = 0;
            _addonListDirtyForBatch = !string.Equals(currentSha, _notifiedAddonListSha, StringComparison.OrdinalIgnoreCase);
            _lastAddonListSha = currentSha;
            _lastAddonListKeys = keys;
        }

        await WriteAsync(new WatchEvent
        {
            Kind = "addonlist-changed",
            Source = source,
            Bytes = doc.RawBytes.Length,
            Sha256 = currentSha,
            EntryCount = doc.Entries.Count,
            AddedKeys = added,
            RemovedKeys = removed,
            MtimeUtc = doc.Exists ? File.GetLastWriteTimeUtc(_installation.AddonListPath) : null,
            Note = added.Length > 0
                ? "游戏/Steam 自动追加了条目 —— 这是 D 实验的关键证据。"
                : removed.Length > 0
                    ? "条目被移除。"
                    : "内容变化但条目集合未变（可能顺序或启停值变化）。",
        });

        Live?.Invoke($"[watch] addonlist 变化：+{added.Length} / -{removed.Length}，共 {doc.Entries.Count} 条");

        _states[AddonListKey].Bytes = doc.RawBytes.Length;
        _states[AddonListKey].StableHash = currentSha;
        _states[AddonListKey].ChangeCount++;
    }

    private async Task ReconcileAsync(bool isOverflowRescan)
    {
        _reconcileRound++;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AddonListKey };
        var backfilled = 0;

        foreach (var directory in EnumerateAddonDirectories())
        {
            _directories.TryAdd(ToRelative(directory.FullName), 0);
        }

        var enumResult = EnumerateAddonFilesWithCompleteness();
        if (!enumResult.LocalComplete || (!enumResult.WorkshopComplete && _hadWorkshopFiles))
        {
            _sourceWarningForBatch = !enumResult.LocalComplete
                ? "addons 目录暂时不可访问或枚举失败，已跳过删除判定以防误判卸载。"
                : "workshop 目录暂时不可访问或枚举失败，已跳过工坊文件删除判定以防误判卸载。";
            Live?.Invoke($"[watch] {_sourceWarningForBatch}");
        }

        // 若目录之前缺失但现已恢复且监听器为空，受控补挂监听器
        bool watchersEmpty;
        lock (_watchersGate)
        {
            watchersEmpty = _watchers.Count == 0;
        }

        if (enumResult.LocalComplete && watchersEmpty)
        {
            AttachWatchers();
        }

        foreach (var file in enumResult.Files)
        {
            var relative = ToRelative(file.FullName);
            if (IsManagerTempPath(relative))
            {
                continue;
            }

            seen.Add(relative);
            if (IsWorkshopRelativePath(relative))
            {
                _hadWorkshopFiles = true;
            }

            if (!_states.TryGetValue(relative, out var state))
            {
                state = new FileState
                {
                    RelativePath = relative,
                    Bytes = file.Length,
                    LastWriteUtc = file.LastWriteTimeUtc,
                    FirstSeenRound = _reconcileRound,
                    UnchangedRounds = 0,
                    Stable = false,
                    DirtyForBatch = true,
                };
                _states[relative] = state;
                _createdPaths.Add(relative);

                await WriteAsync(new WatchEvent
                {
                    Kind = "created",
                    RelativePath = relative,
                    Source = isOverflowRescan ? "overflow-reconcile" : "reconcile",
                    Bytes = file.Length,
                    MtimeUtc = file.LastWriteTimeUtc,
                    Stable = false,
                    Note = "监听器未报告该文件，由定期核对补录。",
                });
                Live?.Invoke($"[watch] 补录 {relative} ({file.Length} 字节)");
                backfilled++;
                continue;
            }

            if (state.Deleted)
            {
                state.Deleted = false;
                state.Bytes = file.Length;
                state.LastWriteUtc = file.LastWriteTimeUtc;
                state.UnchangedRounds = 0;
                state.Stable = false;
                state.ChangeCount++;
                state.DirtyForBatch = true;
                continue;
            }

            var sizeChanged = state.Bytes != file.Length;
            var timeChanged = state.LastWriteUtc != file.LastWriteTimeUtc;

            if (sizeChanged || timeChanged)
            {
                state.Bytes = file.Length;
                state.LastWriteUtc = file.LastWriteTimeUtc;
                state.UnchangedRounds = 0;
                state.Stable = false;
                state.ChangeCount++;
                state.DirtyForBatch = true;
                continue;
            }

            state.UnchangedRounds++;

            if (!state.Stable && state.UnchangedRounds >= _stableRoundsRequired)
            {
                await MarkFileStableAsync(relative, state, file);
            }
        }

        // addonlist.txt 定期核对（防止 watcher 漏事件）
        var addonList = _addonListReader.Read(_installation.AddonListPath);
        if (addonList.Problem is null)
        {
            var addonListSha = addonList.Exists ? addonList.Sha256 : null;
            string? lastSha;
            lock (_addonListSync)
            {
                lastSha = _lastAddonListSha;
            }

            if (!string.Equals(addonListSha, lastSha, StringComparison.OrdinalIgnoreCase))
            {
                await HandleAddonListChangeAsync(isOverflowRescan ? "overflow-reconcile" : "reconcile");
            }
        }

        // 消失的文件：严格遵守来源完整性，目录不可访问时绝不误判为卸载/删除！
        foreach (var (relative, state) in _states)
        {
            if (relative == AddonListKey || seen.Contains(relative) || state.Deleted)
            {
                continue;
            }

            var sourceComplete = IsWorkshopRelativePath(relative)
                ? enumResult.WorkshopComplete
                : enumResult.LocalComplete;
            if (!sourceComplete)
            {
                continue;
            }

            state.Deleted = true;
            state.Stable = true;
            state.DirtyForBatch = state.FirstSeenRound == 0 || state.EverStable || IsVpkPath(relative);
            await WriteAsync(new WatchEvent
            {
                Kind = "deleted",
                RelativePath = relative,
                Source = isOverflowRescan ? "overflow-reconcile" : "reconcile",
                Note = "定期核对发现文件已不存在。",
            });
            Live?.Invoke($"[watch] 消失 {relative}");
        }

        var liveCount = seen.Count - 1;
        if (backfilled > 0 || liveCount != _lastReconcileFileCount)
        {
            await WriteAsync(new WatchEvent
            {
                Kind = "reconcile",
                Source = isOverflowRescan ? "overflow-reconcile" : "reconcile",
                FileCount = liveCount,
                ReconcileRound = _reconcileRound,
                Note = backfilled > 0 ? $"补录 {backfilled} 个监听器漏掉的文件。" : "文件总数变化。",
            });
        }

        _lastReconcileFileCount = liveCount;
    }

    private async Task FlushReadyBatchAsync(CancellationToken cancellationToken)
    {
        if (OnBatchReady is null || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // 按逻辑分卷组聚合：只有当该组全部非删除成员都已稳定时，才把整组一起纳入批次
        var groupUnstable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirtyByGroup = new Dictionary<string, List<FileState>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relative, state) in _states)
        {
            if (relative == AddonListKey)
            {
                continue;
            }

            var groupKey = ComputeLogicalGroupKey(relative);
            if (!state.Deleted && !state.Stable)
            {
                groupUnstable.Add(groupKey);
            }

            if (state.DirtyForBatch)
            {
                if (!dirtyByGroup.TryGetValue(groupKey, out var list))
                {
                    list = new List<FileState>();
                    dirtyByGroup[groupKey] = list;
                }

                list.Add(state);
            }
        }

        var readyGroupKeys = new List<string>();
        var changedPaths = new List<string>();
        var deletedPaths = new List<string>();

        foreach (var (groupKey, members) in dirtyByGroup.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (groupUnstable.Contains(groupKey))
            {
                // 同组内仍有分卷未稳定，整组延后到下一轮一起发出
                continue;
            }

            // Steam 分卷可能跨轮到达。最后一卷稳定后再短暂合并通知，
            // 但不永久等待 _dir（残缺包也必须能被报告）。
            if (members.Any(m => !m.Deleted
                && SplitVolumeSuffixRegex.IsMatch(Path.GetFileNameWithoutExtension(m.RelativePath))
                && _clock.Elapsed - m.StableSince < TimeSpan.FromMilliseconds(450)))
                continue;

            readyGroupKeys.Add(groupKey);
            foreach (var member in members)
            {
                if (member.Deleted)
                {
                    deletedPaths.Add(member.RelativePath);
                }
                else
                {
                    changedPaths.Add(member.RelativePath);
                }

                member.DirtyForBatch = false;
            }
        }

        bool hasAddonList;
        string? batchAddonListSha;
        lock (_addonListSync)
        {
            hasAddonList = _addonListDirtyForBatch && _unchangedListRounds >= _stableRoundsRequired;
            batchAddonListSha = _lastAddonListSha;
            if (hasAddonList)
            {
                _notifiedAddonListSha = batchAddonListSha;
                _addonListDirtyForBatch = false;
            }
        }

        var hasOverflow = _overflowDirtyForBatch;
        var warning = _sourceWarningForBatch;
        var hasSourceWarning = !string.IsNullOrWhiteSpace(warning);
        var hasVpkChanges = changedPaths.Count > 0 || deletedPaths.Count > 0;

        if (!hasVpkChanges && !hasAddonList && !hasOverflow && !hasSourceWarning)
        {
            return;
        }

        _overflowDirtyForBatch = false;
        _sourceWarningForBatch = null;

        changedPaths.Sort(StringComparer.OrdinalIgnoreCase);
        deletedPaths.Sort(StringComparer.OrdinalIgnoreCase);

        var allPaths = changedPaths.Concat(deletedPaths).ToList();
        var onlySelfManagedVpkChanges = allPaths.Count > 0 && allPaths.All(IsSelfManagedPatchPath);
        var onlySelfManaged = !hasAddonList
                              && !hasOverflow
                              && !hasSourceWarning
                              && onlySelfManagedVpkChanges;

        var batch = new AddonWatchBatch
        {
            NormalizedInstallRoot = _normalizedInstallRoot,
            Sequence = ++_batchSequence,
            DetectedUtc = DateTimeOffset.UtcNow,
            HasVpkChanges = hasVpkChanges,
            HasAddonListChange = hasAddonList,
            AddonListSha256 = batchAddonListSha,
            HasOverflowRescan = hasOverflow,
            HasSourceWarning = hasSourceWarning,
            WarningMessage = warning,
            OnlySelfManagedPatch = onlySelfManaged,
            OnlySelfManagedVpkChanges = onlySelfManagedVpkChanges,
            StableGroupKeys = readyGroupKeys,
            ChangedPaths = changedPaths,
            DeletedPaths = deletedPaths,
        };

        try
        {
            await OnBatchReady(batch, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 取消退出时静默收口
        }
    }

    private FileEnumerationResult EnumerateAddonFilesWithCompleteness()
    {
        if (!Directory.Exists(_installation.AddonsRoot))
        {
            return new FileEnumerationResult(Array.Empty<FileInfo>(), LocalComplete: false, WorkshopComplete: false);
        }

        var files = new List<FileInfo>();
        var localComplete = true;
        var workshopExists = Directory.Exists(_installation.WorkshopAddonsRoot);
        var workshopComplete = false;

        try
        {
            var addonsDir = new DirectoryInfo(_installation.AddonsRoot);
            files.AddRange(addonsDir.GetFiles("*", SearchOption.TopDirectoryOnly));

            foreach (var subDir in addonsDir.GetDirectories("*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }))
            {
                if (subDir.Name.Equals("workshop", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    files.AddRange(subDir.GetFiles("*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    }));
                }
                catch (Exception ex)
                {
                    localComplete = false;
                    Live?.Invoke($"[watch] 子目录枚举失败 ({subDir.Name}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            localComplete = false;
            Live?.Invoke($"[watch] addons 枚举失败: {ex.GetType().Name}: {ex.Message}");
        }

        if (workshopExists)
        {
            try
            {
                var workshopFiles = new DirectoryInfo(_installation.WorkshopAddonsRoot).GetFiles("*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                });
                files.AddRange(workshopFiles);
                workshopComplete = true;
            }
            catch (Exception ex)
            {
                workshopComplete = false;
                Live?.Invoke($"[watch] workshop 枚举失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return new FileEnumerationResult(files, localComplete, workshopComplete);
    }

    private IEnumerable<DirectoryInfo> EnumerateAddonDirectories()
    {
        if (!Directory.Exists(_installation.AddonsRoot))
        {
            yield break;
        }

        DirectoryInfo[] directories;
        try
        {
            directories = new DirectoryInfo(_installation.AddonsRoot).GetDirectories("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            });
        }
        catch (Exception ex)
        {
            Live?.Invoke($"[watch] 目录枚举失败: {ex.GetType().Name}: {ex.Message}");
            yield break;
        }

        foreach (var directory in directories)
        {
            yield return directory;
        }
    }

    internal static string ComputeLogicalGroupKey(string relativePath)
    {
        var norm = relativePath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (!norm.EndsWith(".vpk", StringComparison.Ordinal))
        {
            return norm;
        }

        var slash = norm.LastIndexOf('/');
        var dirPrefix = slash >= 0 ? norm[..(slash + 1)] : string.Empty;
        var fileNameNoExt = Path.GetFileNameWithoutExtension(slash >= 0 ? norm[(slash + 1)..] : norm);
        var match = SplitVolumeSuffixRegex.Match(fileNameNoExt);
        var baseName = match.Success ? match.Groups["base"].Value : fileNameNoExt;
        return dirPrefix + baseName;
    }

    internal static bool IsSelfManagedPatchPath(string relativePath) =>
        SafehousePluginService.IsManagedPluginFileName(relativePath);

    internal static bool IsManagerTempPath(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath.Replace('\\', '/'));
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
               && (fileName.StartsWith(".l4d2mods-", StringComparison.OrdinalIgnoreCase)
                   || fileName.StartsWith(ConflictOverrideService.StagedPatchPrefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWorkshopRelativePath(string relativePath) =>
        relativePath.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase);

    private static bool IsVpkPath(string relativePath) =>
        relativePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

    private string ToRelative(string fullPath)
    {
        try
        {
            return Path.GetRelativePath(_installation.AddonsRoot, fullPath).Replace('\\', '/');
        }
        catch
        {
            return Path.GetFileName(fullPath);
        }
    }

    private static string? TryHash(FileInfo file)
    {
        if (file.Length > MaxHashBytes)
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(file.FullName);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return null;
        }
    }

    private async Task WriteAsync(WatchEvent e)
    {
        if (_writer is null)
        {
            return;
        }

        e.Sequence = ++_sequence;
        e.Timestamp = DateTimeOffset.Now;
        e.ElapsedSeconds = Math.Round(_clock.Elapsed.TotalSeconds, 3);
        await _writer.WriteLineAsync(JsonSerializer.Serialize(e, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public ValueTask DisposeAsync()
    {
        DisposeWatchers();
        return ValueTask.CompletedTask;
    }

    private sealed class FileState
    {
        public required string RelativePath { get; init; }
        public long Bytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public int FirstSeenRound { get; init; }
        public bool Stable { get; set; }
        public TimeSpan StableSince { get; set; }
        public bool EverStable { get; set; }
        public bool Deleted { get; set; }
        public bool DirtyForBatch { get; set; }
        public int ChangeCount { get; set; }
        public int UnchangedRounds { get; set; }
        public string? StableHash { get; set; }
    }

    private readonly record struct RawEvent(string Key, string Kind);
    private readonly record struct FileEnumerationResult(IReadOnlyList<FileInfo> Files, bool LocalComplete, bool WorkshopComplete);
}

/// <summary>一次 watch 运行的摘要。</summary>
public sealed record WatchSummary
{
    public required DateTimeOffset StartedUtc { get; init; }
    public required int DurationSeconds { get; init; }
    public required int FinalFileCount { get; init; }
    public required int CreatedCount { get; init; }
    public required int StableCount { get; init; }
    public required int IncompleteCount { get; init; }
    public required int ChangedCount { get; init; }
    public required int AddonListChangeCount { get; init; }
    public required string OutputPath { get; init; }
    public required int Sequence { get; init; }
    public IReadOnlyList<string> CreatedPaths { get; init; } = Array.Empty<string>();
}

/// <summary>JSONL 时间线中的一行。</summary>
public sealed class WatchEvent
{
    public int Sequence { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public double ElapsedSeconds { get; set; }
    public required string Kind { get; init; }
    public string? RelativePath { get; init; }
    public string? Source { get; init; }
    public long? Bytes { get; init; }
    public DateTime? MtimeUtc { get; init; }
    public string? Sha256 { get; init; }
    public bool? Stable { get; init; }
    public string? GameRoot { get; init; }
    public string? GameDataRoot { get; init; }
    public int? FileCount { get; init; }
    public int? ReconcileRound { get; init; }
    public int? ReconcileSeconds { get; init; }
    public string? AddonListSha256 { get; init; }
    public int? AddonListKeys { get; init; }
    public int? EntryCount { get; init; }
    public string[]? AddedKeys { get; init; }
    public string[]? RemovedKeys { get; init; }
    public double? DurationSeconds { get; init; }
    public string? Note { get; init; }
}
