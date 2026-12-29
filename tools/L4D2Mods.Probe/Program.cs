using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Indexing;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Discovery;
using L4D2Mods.Infrastructure.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Lobby;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Startup;
using L4D2Mods.Infrastructure.Verification;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Watching;

namespace L4D2Mods.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 0)
        {
            return Usage();
        }

        var command = args[0].ToLowerInvariant();
        var options = ParseOptions(args.Skip(1).ToArray());
        if (options.Has("game-root") && string.IsNullOrWhiteSpace(options.Last("game-root")))
        {
            Console.Error.WriteLine("--game-root 后必须指定有效的游戏目录。");
            return 3;
        }

        try
        {
            return command switch
            {
                "doctor" => RunDoctor(options),
                "scan" => RunScan(options),
                "watch" => RunWatch(options),
                "prefetch" => RunPrefetch(options),
                "index" => RunIndex(options),
                "query" => RunQuery(options),
                "logfeed" => RunLogFeed(options),
                "dtrial" => RunDtrial(options),
                "rtrial" => RunRtrial(options),
                "plan" => RunPlan(options),
                "apply" => RunApply(options),
                "conflicts" => RunConflicts(options),
                "export" => RunExport(options),
                "inspect-pack" => RunInspectPack(options),
                "import-plan" => RunImportPlan(options),
                "import" => RunImport(options),
                "scopes" => RunScopes(options),
                "status" => RunStatus(options),
                "help" or "--help" or "-h" => Usage(),
                _ => Unknown(command),
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"未处理异常: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int Usage()
    {
        Console.WriteLine("""
            L4D2Mods.Probe — M0 只读探针（普通扫描永不写入游戏目录）

            用法:
              probe doctor [--json] [--game-root <路径>]
                  运行时、Steam/游戏检测、读写能力、账号可信度、D/P/R 能力表。

              probe scan --game-root <路径> [--json]
                  扫描 addons 与 addons/workshop，输出条目数、来源计数、缺件与读取失败。

              probe watch --game-root <路径> --output <JSONL 文件> [--duration <秒>] [--reconcile <秒>]
                  D 实验：游戏关闭状态下记录 addons/workshop 的文件事件、落盘稳定性，
                  以及 addonlist.txt 是否被自动追加条目。默认一直跑到 Ctrl+C。

              probe prefetch --item <工坊ID[,ID…]> [--game-root <路径>] [--json]
                  P 实验的本地一侧：判定该 ID 在本机是否已有完整文件、摘要、是否被 addonlist 引用。
                  不联网、不启动 Steam、不调用 SteamCMD；没有下载通道时明确报告 missing。

              probe index --game-root <路径> [--db <库路径>] [--verify] [--json]
                  增量索引：只解析指纹（名字+大小+mtime）变过的包，其余复用库里的结果。
                  --verify 额外读每个包的 VPK 目录并比目录摘要，能抓到「同长度同 mtime 换版」，
                  代价是每个包都要打开一次（实测能给出耗时）。
                  默认库位置 %LocalAppData%\L4D2ModManager\catalog.db。

              probe query [--db <库路径>] [--game-root <路径>] [--filter <文本>]
                          [--source workshop|local] [--enabled true|false] [--json]
                  从库里读列表，不碰磁盘，也不读 VPK。

              probe logfeed [--game-root <路径> | --steam-root <路径> | --log <日志文件>]
                            [--app 550] [--tail <行数>] [--json]
                  解析 Steam\logs\workshop_log.txt：AppID 550 的订阅列表请求、变化与条目数。
                  这是 D 实验里比 VPK 落盘更早的信号 —— Steam 会周期性拉订阅列表，
                  无论游戏是否在运行。

              probe dtrial --game-root <路径> [--steam-root <路径>] [--duration <秒>]
                           [--poll <秒>] [--output <JSONL>] [--json]
                  D 实验执行器：同时观察 L1（workshop_log.txt 的订阅列表变化）与
                  L3（addons/workshop 新文件落盘），直接给判定：
                  d-confirmed / d-list-only / d-file-only / d-not-observed。

              probe rtrial --phase before --state <基线JSON> [--game-root <路径>]
              probe rtrial --phase after  --state <基线JSON> [--json]
                  R 实验执行器：启动前拍一次基线（文件 stat / addonlist / 日志偏移），
                  玩完退后再对照，判定 r-reused / r-content-changed / r-rewritten /
                  r-steam-download。L4D2 工坊不走 Steam 标准管线，判据以文件层为主。

              probe plan --game-root <路径> --plan <方案JSON> [--baseline <基线JSON>] [--json]
                  方案 dry-run：与磁盘现状做三方合并，算出会改什么、有哪些冲突。
                  **绝不写盘**，只输出计划与新内容摘要。

              probe apply --game-root <路径> --plan <方案JSON> [--commit]
                          [--work-dir <快照与journal目录>] [--no-game-check]
              probe apply --revert <journal文件>
                  真写路径：快照 → 暂存 → 校验 → 原子替换 → 读回。**默认只预览**，
                  必须显式 --commit 才写盘。游戏运行中默认拒绝。

              probe conflicts --game-root <路径> [--limit <条数>] [--json]
                  F06：找出多个**启用**包覆盖同一资源路径的冲突。
                  只读 VPK 目录；CRC 与长度都相同视为「同内容」可折叠，否则才是真冲突。

              probe export --game-root <路径> --out <文件> [--name <名称>]
                           [--with-files] [--max-bytes <MB>] [--mode coop] [--json]
                  导出联机包。默认只写纯清单（*.l4d2mods.json）；
                  加 --with-files 生成 ZIP（*.l4d2pack），载荷按 SHA-256 去重。

              probe inspect-pack <文件> [--max-bytes <MB>] [--json]
                  校验联机包：格式/版本/AppID、条目键重复、依赖缺失与成环、
                  成员名安全（绝对路径/父级跳出/保留名/大小写重名）、载荷摘要与大小。
                  **不落地任何文件**。

              probe import-plan --pack <文件> --game-root <路径> [--max-bytes <MB>] [--json]
                  导入规划：读包 → 按 ID/文件名匹配本地 → 只在包声明了摘要时才真算本地 SHA-256。
                  输出每条是「复用 / 可导入 / 需下载 / 版本差异」。**只算不写。**

              probe import --pack <文件> --game-root <路径> [--commit]
                           [--max-bytes <MB>] [--work-dir <目录>] [--no-game-check]
                  导入落地：先放文件（临时文件 → 校验 → 重命名），再写配置。
                  **默认只预览**；--commit 才真做。已存在同内容会复用，不同内容拒绝覆盖。

              probe scopes --game-root <路径> [--json]
                  F09：按包内资源路径给出联机分类 all / personal / review。
                  **本版不产出 host** —— 判「仅服务端执行」需要作者说明或双机实测；
                  证据等级一律 heuristic，路径只是线索，不是结论。

              probe status [--dir <证据目录>] [--json]
                  从 docs/verification 的证据文件反推 D/P/R 能力状态与里程碑回执。
                  **没有证据就是 not-tested**，不因为代码写了就标可用。

              probe help
                  显示本说明。

            说明:
              --game-root 可指向真实安装的 left4dead2 目录，也可指向临时测试库。
              索引库同一时刻只允许一个写入者：拿不到写锁的进程降级为只读。
              未实现: diff / inspect-pack / verify-run。
            """);
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知命令: {command}");
        Console.Error.WriteLine();
        Usage();
        return 2;
    }

    private static int RunDoctor(OptionBag options)
    {
        var gameProbe = new GameProbe();
        var result = gameProbe.Detect(options.Last("game-root"));

        var payload = new DoctorReport
        {
            Schema = "probe.doctor.v1",
            GeneratedUtc = DateTimeOffset.UtcNow,
            Runtime = new RuntimeInfo
            {
                DotnetVersion = Environment.Version.ToString(),
                OsDescription = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ProcessArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                Is64BitProcess = Environment.Is64BitProcess,
            },
            Steam = new SteamInfo
            {
                Root = result.SteamRoot,
                LibraryCount = result.Candidates.Select(c => c.SteamLibraryRoot)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(),
                Libraries = result.Candidates.Select(c => c.SteamLibraryRoot)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            },
            Game = new GameInfo
            {
                Found = result.Preferred is not null,
                CandidateCount = result.Candidates.Count,
                InstallRoot = result.Preferred?.InstallRoot,
                GameDataRoot = result.Preferred?.GameDataRoot,
                BuildId = result.Preferred?.BuildId,
                ManifestValid = result.Preferred?.ManifestValid ?? false,
                WriteCapability = result.Preferred?.WriteCapability ?? WriteCapability.Unknown,
                WriteProblem = result.Preferred?.WriteProblem,
                GameRunning = result.GameRunState,
            },
            Account = new AccountInfo
            {
                SteamId64 = result.Account.SteamId64 is { } id ? GameProbe.MaskSteamId(id) : null,
                Confidence = result.Account.Confidence,
                Evidence = result.Account.Evidence,
            },
            Candidates = result.Candidates.Select(c => new CandidateInfo
            {
                Library = c.SteamLibraryRoot,
                InstallRoot = c.InstallRoot,
                GameDataRoot = c.GameDataRoot,
                BuildId = c.BuildId,
                ManifestValid = c.ManifestValid,
                IsUsable = c.IsUsable,
            }).ToList(),
            Capabilities = new CapabilityInfo
            {
                SubscriptionDiscovery = "unknown",
                Prefetch = "local-only",
                GameReuse = "unknown",
                Notes = "D 与 R 尚未实测；P 只实现本地判定（PrefetchInspector），没有任何下载通道被验证。本报告不声称任何通道可用。",
            },
            Diagnostics = result.Diagnostics.ToList(),
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            Console.WriteLine($"运行时        : .NET {payload.Runtime.DotnetVersion} / {payload.Runtime.OsDescription}");
            Console.WriteLine($"Steam 根      : {payload.Steam.Root ?? "未找到"}");
            Console.WriteLine($"Steam 库      : {payload.Steam.LibraryCount} 个");
            foreach (var lib in payload.Steam.Libraries)
            {
                Console.WriteLine($"                {lib}");
            }

            Console.WriteLine($"游戏          : {(payload.Game.Found ? payload.Game.InstallRoot : "未找到")}");
            Console.WriteLine($"数据目录      : {payload.Game.GameDataRoot ?? "-"}");
            Console.WriteLine($"build         : {payload.Game.BuildId ?? "未知"}");
            Console.WriteLine($"写能力        : {payload.Game.WriteCapability}{(payload.Game.WriteProblem is null ? "" : " — " + payload.Game.WriteProblem)}");
            Console.WriteLine($"游戏进程      : {payload.Game.GameRunning}");
            Console.WriteLine($"账号          : {payload.Account.SteamId64 ?? "未知"} ({payload.Account.Confidence}, {payload.Account.Evidence})");
            Console.WriteLine($"能力 D/P/R    : {payload.Capabilities.SubscriptionDiscovery} / {payload.Capabilities.Prefetch} / {payload.Capabilities.GameReuse}");
            Console.WriteLine();
            Console.WriteLine("诊断:");
            foreach (var line in payload.Diagnostics)
            {
                Console.WriteLine($"  - {line}");
            }
        }

        return 0;
    }

    private static int RunScan(OptionBag options)
    {
        var installation = ResolveInstallation(options, out var detection);
        if (installation is null)
        {
            return 3;
        }

        var scanner = new ModScanner();
        var result = scanner.Scan(installation);

        var payload = new ScanReport
        {
            Schema = "probe.scan.v1",
            GameRoot = installation.InstallRoot,
            GameDataRoot = installation.GameDataRoot,
            BuildId = installation.BuildId,
            ElapsedMs = (long)result.Elapsed.TotalMilliseconds,
            StartedUtc = result.StartedUtc,
            TotalCount = result.Mods.Count,
            WorkshopCount = result.WorkshopCount,
            LocalCount = result.LocalCount,
            EnabledCount = result.EnabledCount,
            FailedCount = result.FailedCount,
            Diagnostics = result.Diagnostics.ToList(),
            Mods = result.Mods.Select(m => new ModReport
            {
                StableKey = m.StableKey,
                Source = m.Source.ToString(),
                WorkshopId = m.WorkshopId,
                DisplayName = m.DisplayName,
                AddonListKey = m.AddonListKey,
                Shape = m.Shape.ToString(),
                Enabled = m.Enabled,
                TotalBytes = m.TotalBytes,
                Preview = m.PreviewImagePath,
                Problem = m.Problem,
                Members = m.Members.Select(x => new MemberReport
                {
                    Name = x.RelativeName,
                    Role = x.Role,
                    Bytes = x.Bytes,
                }).ToList(),
                Vpk = m.Vpk is null ? null : new VpkReport
                {
                    EntryCount = m.Vpk.EntryCount,
                    HasMissions = m.Vpk.HasMissions,
                    TopLevel = m.Vpk.TopLevelCounts.OrderByDescending(kv => kv.Value).Take(8)
                        .ToDictionary(kv => kv.Key, kv => kv.Value),
                    Error = m.Vpk.Error,
                },
            }).ToList(),
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            Console.WriteLine($"安装           : {payload.GameRoot}");
            Console.WriteLine($"数据目录       : {payload.GameDataRoot}");
            Console.WriteLine($"build          : {payload.BuildId ?? "未知"}");
            Console.WriteLine($"条目           : {payload.TotalCount} 个（工坊 {payload.WorkshopCount} / 本地 {payload.LocalCount}，启用 {payload.EnabledCount}）");
            Console.WriteLine($"读取失败       : {payload.FailedCount}");
            Console.WriteLine($"耗时           : {payload.ElapsedMs} ms");
            Console.WriteLine();

            foreach (var m in payload.Mods.Take(20))
            {
                var flag = m.Enabled switch { true => "[开]", false => "[关]", _ => "[?]" };
                Console.WriteLine($"{flag} {m.DisplayName}");
                Console.WriteLine($"     {m.Source}/{m.Shape} {m.TotalBytes / 1024.0 / 1024.0:F2} MB, entries={m.Vpk?.EntryCount ?? 0}{(m.Problem is null ? "" : "  ! " + m.Problem)}");
            }

            if (payload.Mods.Count > 20)
            {
                Console.WriteLine($"... 其余 {payload.Mods.Count - 20} 项省略（--json 可看全部）");
            }

            if (payload.Diagnostics.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("诊断:");
                foreach (var line in payload.Diagnostics)
                {
                    Console.WriteLine($"  - {line}");
                }
            }
        }

        _ = detection;
        return 0;
    }

    private static int RunWatch(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var output = options.Last("output");
        if (string.IsNullOrWhiteSpace(output))
        {
            output = Path.Combine("docs", "verification", $"watch-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl");
        }

        var durationSeconds = options.Int("duration", 0);
        var reconcileSeconds = Math.Max(2, options.Int("reconcile", 10));

        if (installation.IsUsable is false)
        {
            Console.Error.WriteLine("游戏数据目录不可用，拒绝观察。");
            return 4;
        }

        using var cts = new CancellationTokenSource();
        if (durationSeconds > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(durationSeconds));
        }

        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.Error.WriteLine("收到中断，正在收尾…");
        };
        Console.CancelKeyPress += handler;

        try
        {
            var watcher = new AddonWatcher(installation, output, TimeSpan.FromSeconds(reconcileSeconds))
            {
                Live = Console.WriteLine,
            };

            Console.WriteLine($"观测目录 : {installation.AddonsRoot}");
            Console.WriteLine($"数据目录 : {installation.GameDataRoot}");
            Console.WriteLine($"输出     : {Path.GetFullPath(output)}");
            Console.WriteLine($"时长     : {(durationSeconds > 0 ? durationSeconds + " 秒" : "直到 Ctrl+C")}");
            Console.WriteLine($"核对周期 : {reconcileSeconds} 秒");
            Console.WriteLine();

            var summary = watcher.RunAsync(cts.Token).GetAwaiter().GetResult();

            Console.WriteLine();
            Console.WriteLine("=== 观测摘要 ===");
            Console.WriteLine($"时长          : {summary.DurationSeconds} 秒");
            Console.WriteLine($"结束文件数    : {summary.FinalFileCount}");
            Console.WriteLine($"新增          : {summary.CreatedCount}");
            Console.WriteLine($"落盘稳定      : {summary.StableCount}");
            Console.WriteLine($"未完成        : {summary.IncompleteCount}");
            Console.WriteLine($"有变化次数    : {summary.ChangedCount}");
            Console.WriteLine($"addonlist 变化: {summary.AddonListChangeCount}");
            Console.WriteLine($"事件总数      : {summary.Sequence}");

            if (options.Has("json"))
            {
                Console.WriteLine();
                Console.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
            }

            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static int RunPrefetch(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var rawItems = string.Join(",", options.All("item"));
        var items = rawItems.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0)
        {
            Console.Error.WriteLine("需要 --item <工坊ID>，可用逗号分隔多个。");
            return 2;
        }

        var inspector = new PrefetchInspector();
        var states = items.Select(id => inspector.Inspect(installation, id)).ToList();

        var payload = new PrefetchReport
        {
            Schema = "probe.prefetch.v1",
            GameDataRoot = installation.GameDataRoot,
            GeneratedUtc = DateTimeOffset.UtcNow,
            Capability = new PrefetchCapability
            {
                DownloadChannel = "none",
                Note = "本命令只做本地判定。没有任何下载通道经真实复验，P 仍为未验证。",
            },
            Items = states.Select(s => new PrefetchItem
            {
                WorkshopId = s.WorkshopId,
                Status = s.Status,
                PrimaryPath = s.PrimaryPath,
                PackageShape = s.PackageShape,
                Bytes = s.Bytes,
                LastWriteUtc = s.LastWriteUtc,
                Sha256 = s.Sha256,
                VpkEntryCount = s.VpkEntryCount,
                VpkError = s.VpkError,
                Enabled = s.Enabled,
                AddonListKey = s.AddonListKey,
                Members = s.Members.ToList(),
                Notes = s.Notes.ToList(),
            }).ToList(),
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            foreach (var s in states)
            {
                var mark = s.Status switch
                {
                    "present" => "[有]",
                    "corrupt" => "[坏]",
                    _ => "[缺]",
                };

                Console.WriteLine($"{mark} {s.WorkshopId}  {s.Status}");
                if (s.PrimaryPath is not null)
                {
                    Console.WriteLine($"     {s.PackageShape}  {s.Bytes / 1024.0 / 1024.0:F2} MB  entries={s.VpkEntryCount?.ToString() ?? "-"}  enabled={s.Enabled?.ToString() ?? "未列出"}");
                    Console.WriteLine($"     {s.PrimaryPath}");
                    Console.WriteLine($"     sha256={s.Sha256 ?? "(未算)"}");
                }

                foreach (var note in s.Notes)
                {
                    Console.WriteLine($"     · {note}");
                }

                Console.WriteLine();
            }

            var present = states.Count(s => s.Status == "present");
            var corrupt = states.Count(s => s.Status == "corrupt");
            var missing = states.Count(s => s.Status == "missing");
            Console.WriteLine($"合计 {states.Count}：有 {present} / 坏 {corrupt} / 缺 {missing}");
            Console.WriteLine("下载通道：none（未验证）。缺件的条目需先在 Steam 订阅，或走另行验证的 P 通道。");
        }

        return 0;
    }

    private static int RunIndex(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var dbPath = options.Last("db") ?? IndexStore.DefaultDatabasePath;

        IndexStore store;
        try
        {
            // index 是写操作：拿不到写锁就直接失败，绝不并发写
            store = new IndexStore(dbPath, requireWriteAccess: true);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 5;
        }

        using var storeScope = store;
        store.Initialize();

        var installId = store.EnsureInstallation(installation);
        var indexer = new IncrementalIndexer(store);
        var verify = options.Has("verify");
        var result = indexer.Index(installation, verify);
        var summary = store.Summarize(installId);

        var payload = new IndexReport
        {
            Schema = "probe.index.v1",
            DbPath = Path.GetFullPath(dbPath),
            GameRoot = installation.InstallRoot,
            GameDataRoot = installation.GameDataRoot,
            ElapsedMs = (long)result.Elapsed.TotalMilliseconds,
            VerifyDigests = verify,
            Inspected = result.Inspected,
            ParseSucceeded = result.ParseSucceeded,
            ParseFailed = result.ParseFailed,
            Reused = result.Reused,
            DigestVerified = result.DigestVerified,
            DigestBaselineEstablished = result.DigestBaselineEstablished,
            DigestMismatched = result.DigestMismatched,
            Added = result.Added,
            Updated = result.Updated,
            Removed = result.Removed,
            RejectedStaleWrites = result.RejectedStaleWrites,
            Total = result.Total,
            Summary = ToSummaryReport(summary),
            Diagnostics = result.Diagnostics.ToList(),
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            Console.WriteLine($"库               : {payload.DbPath}");
            Console.WriteLine($"安装             : {payload.GameRoot}");
            Console.WriteLine($"耗时             : {payload.ElapsedMs} ms");
            Console.WriteLine($"解析尝试/成功/失败: {payload.Inspected} / {payload.ParseSucceeded} / {payload.ParseFailed}");
            Console.WriteLine($"复用             : {payload.Reused}");
            Console.WriteLine($"目录复核/基线/不一致: {payload.DigestVerified} / {payload.DigestBaselineEstablished} / {payload.DigestMismatched}{(verify ? "" : "（未启用 --verify）")}");
            Console.WriteLine($"新增/更新/删除    : {payload.Added} / {payload.Updated} / {payload.Removed}");
            Console.WriteLine($"被拒旧写         : {payload.RejectedStaleWrites}");
            Console.WriteLine($"库内合计         : {payload.Summary.Total}（工坊 {payload.Summary.Workshop} / 本地 {payload.Summary.Local}，启用 {payload.Summary.Enabled}，坏 {payload.Summary.Broken}）");
            Console.WriteLine($"总字节           : {payload.Summary.TotalBytes / 1024.0 / 1024.0:F1} MB");

            foreach (var line in payload.Diagnostics)
            {
                Console.WriteLine($"  · {line}");
            }
        }

        return 0;
    }

    private static int RunQuery(OptionBag options)
    {
        var dbPath = options.Last("db") ?? IndexStore.DefaultDatabasePath;
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"库不存在: {dbPath}；先跑 probe index。");
            return 3;
        }

        using var store = new IndexStore(dbPath);
        store.Initialize();

        long installId;
        var gameRoot = options.Last("game-root");
        if (!string.IsNullOrWhiteSpace(gameRoot))
        {
            var probe = new GameProbe();
            var detection = probe.Detect(gameRoot, probeWriteCapability: false);
            if (detection.Preferred is null)
            {
                Console.Error.WriteLine("--game-root 无法解析成安装。");
                return 3;
            }

            var foundId = store.TryFindInstallationId(detection.Preferred.InstallRoot);
            if (!foundId.HasValue)
            {
                Console.Error.WriteLine($"库里尚无 {detection.Preferred.InstallRoot} 的索引记录；先跑 probe index。");
                return 3;
            }

            installId = foundId.Value;
        }
        else
        {
            var installations = store.ListInstallations();
            if (installations.Count == 0)
            {
                Console.Error.WriteLine("库里没有任何安装记录；先跑 probe index。");
                return 3;
            }

            installId = installations[0].Id;
        }

        var source = options.Last("source")?.ToLowerInvariant() switch
        {
            "workshop" => ModSource.Workshop,
            "local" => ModSource.Local,
            _ => (ModSource?)null,
        };

        var enabledRaw = options.Last("enabled")?.ToLowerInvariant();
        bool? enabled = enabledRaw switch { "true" or "1" => true, "false" or "0" => false, _ => null };

        var mods = store.Query(installId, options.Last("filter"), source, enabled);
        var summary = store.Summarize(installId);

        var payload = new QueryReport
        {
            Schema = "probe.query.v1",
            DbPath = Path.GetFullPath(dbPath),
            InstallationId = installId,
            Summary = ToSummaryReport(summary),
            Items = mods.Select(m => new QueryItem
            {
                StableKey = m.StableKey,
                DisplayName = m.DisplayName,
                Source = m.Source.ToString(),
                Shape = m.Shape.ToString(),
                Enabled = m.Enabled,
                TotalBytes = m.TotalBytes,
                EntryCount = m.EntryCount,
                HasMissions = m.HasMissions,
                Preview = m.PreviewPath,
                Problem = m.Problem,
                Members = m.Members.Count,
                IndexedUtc = m.IndexedUtc,
            }).ToList(),
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            var s = payload.Summary;
            Console.WriteLine($"库 {payload.DbPath}");
            Console.WriteLine($"合计 {s.Total}（工坊 {s.Workshop} / 本地 {s.Local}，启用 {s.Enabled}，未列出 {s.Unlisted}，坏 {s.Broken}）");
            Console.WriteLine($"总字节 {s.TotalBytes / 1024.0 / 1024.0:F1} MB，索引时间 {s.LastIndexedUtc:yyyy-MM-dd HH:mm:ss zzz}");
            Console.WriteLine();

            foreach (var item in payload.Items.Take(25))
            {
                var flag = item.Enabled switch { true => "[开]", false => "[关]", _ => "[?]" };
                Console.WriteLine($"{flag} {item.DisplayName}");
                Console.WriteLine($"     {item.Source}/{item.Shape} {item.TotalBytes / 1024.0 / 1024.0:F2} MB  entries={item.EntryCount}  {item.StableKey}{(item.Problem is null ? "" : "  ! " + item.Problem)}");
            }

            if (payload.Items.Count > 25)
            {
                Console.WriteLine($"... 其余 {payload.Items.Count - 25} 项省略（--json 看全部）");
            }
        }

        return 0;
    }

    private static IndexSummaryReport ToSummaryReport(IndexSummary s) => new()
    {
        Total = s.Total,
        Workshop = s.Workshop,
        Local = s.Local,
        Enabled = s.Enabled,
        Unlisted = s.Unlisted,
        Broken = s.Broken,
        TotalBytes = s.TotalBytes,
        LastIndexedUtc = s.LastIndexedUtc,
    };

    /// <summary>
    /// D 实验执行器：把 L1（工坊日志的订阅列表变化）与 L3（文件落盘）
    /// 放在同一时间轴上观察，一条命令出结论。
    /// </summary>
    /// <summary>
    /// R 实验执行器：启动前拍基线，玩完退出后对照，看游戏有没有重写/重下已有 VPK。
    /// L4D2 的工坊内容不走 Steam 标准 workshop 管线，所以判据以文件层为主。
    /// </summary>
    /// <summary>
    /// 方案 dry-run：读方案 JSON，与磁盘现状做三方合并，算出「会改什么」。
    /// **本命令绝不写盘** —— 只输出计划与新内容的摘要。
    /// </summary>
    /// <summary>
    /// 真写路径：快照 → 暂存 → 校验 → 原子替换 → 读回。默认**拒绝**，必须显式 --commit。
    /// 也支持 --revert <journal> 回滚。
    /// </summary>
    /// <summary>F06：找出多个启用包覆盖同一资源路径的冲突。只读 VPK 目录。</summary>
    /// <summary>导出联机包：纯清单（.json）或带文件（.l4d2pack）。</summary>
    private static int RunExport(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var withFiles = options.Has("with-files");
        var outPath = options.Last("out")
                      ?? Path.Combine("artifacts", $"pack-{DateTime.Now:yyyyMMdd-HHmmss}{(withFiles ? ".l4d2pack" : ".l4d2mods.json")}");

        var name = options.Last("name") ?? $"L4D2 联机包 {DateTime.Now:MM-dd HH:mm}";
        var maxBytes = (long)options.Int("max-bytes", 0) * 1024 * 1024;
        if (maxBytes <= 0)
        {
            maxBytes = 4096L * 1024 * 1024;   // 默认 4 GB 上限
        }

        var exporter = new ModPackExporter();
        var result = exporter.Export(installation, outPath, name, withFiles, maxBytes, options.Last("mode"));

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
            return result.Success ? 0 : 1;
        }

        Console.WriteLine($"导出         : {(result.Success ? "成功" : "失败")}");
        Console.WriteLine($"输出         : {Path.GetFullPath(result.OutputPath)}");
        Console.WriteLine($"带文件       : {(result.WithFiles ? "是" : "否（纯清单）")}");
        Console.WriteLine($"条目 / 载荷  : {result.ItemCount} / {result.MemberCount}");
        Console.WriteLine($"声明总量     : {result.TotalBytes / 1024.0 / 1024.0:F1} MB");
        if (result.Error is not null)
        {
            Console.WriteLine($"错误         : {result.Error}");
        }

        foreach (var line in result.Log)
        {
            Console.WriteLine($"  · {line}");
        }

        return result.Success ? 0 : 1;
    }

    /// <summary>校验联机包：格式、键、依赖、成员名安全、载荷摘要。不落地任何文件。</summary>
    /// <summary>导入规划：读包 → 匹配本地 → 出计划。只算不写。</summary>
    /// <summary>导入落地：先放文件，再写配置。默认预览，--commit 才真做。</summary>
    /// <summary>F09：按包内资源路径给出联机分类（启发式，不猜 host）。</summary>
    /// <summary>汇总证据文件，给出 D/P/R 与里程碑状态。没有证据就是 not-tested。</summary>
    private static int RunStatus(OptionBag options)
    {
        var dir = options.Last("dir") ?? Path.Combine("docs", "verification");
        var report = new StatusReporter().Build(dir);

        if (options.Has("json"))
        {
            Console.WriteLine(StatusReporter.Serialize(report));
            return 0;
        }

        Console.WriteLine($"证据目录     : {report.VerificationDirectory}");
        Console.WriteLine($"生成时间     : {report.GeneratedUtc:yyyy-MM-dd HH:mm:ss} UTC");
        Console.WriteLine($"证据文件     : {report.EvidenceFiles.Count} 份");
        Console.WriteLine();

        Console.WriteLine("=== 能力状态（只认证据） ===");
        foreach (var cap in report.Capabilities)
        {
            var mark = cap.Promotable ? "可用" : "不可用";
            Console.WriteLine($"{cap.Code} {cap.Name,-8} {cap.State,-14} [{mark}]");
            Console.WriteLine($"    证据：{cap.Evidence}");
            if (cap.Detail is not null)
            {
                Console.WriteLine($"    说明：{cap.Detail}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== 里程碑 ===");
        foreach (var m in report.Milestones)
        {
            var mark = m.HasReport ? "有回执" : "无回执";
            Console.WriteLine($"{m.Id}  {m.Title,-22} [{mark}]");
            foreach (var note in m.Notes)
            {
                Console.WriteLine($"      · {note}");
            }
        }

        if (report.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("=== 提醒 ===");
            foreach (var w in report.Warnings)
            {
                Console.WriteLine($"  ! {w}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("说明：本命令从证据文件反推状态，不会因为「代码写了」就把能力标成可用。");

        return 0;
    }
    private static int RunScopes(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var report = new LobbyClassifier().Classify(installation);

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.scopes.v1",
                totalMods = report.TotalMods,
                enabledMods = report.EnabledMods,
                allCount = report.AllCount,
                hostCount = report.HostCount,
                personalCount = report.PersonalCount,
                reviewCount = report.ReviewCount,
                items = report.Items.Select(i => new
                {
                    key = i.StableKey,
                    title = i.Title,
                    scope = i.Scope,
                    evidenceLevel = i.EvidenceLevel,
                    reason = i.Reason,
                    joinAction = i.JoinAction,
                    hostAction = i.HostAction,
                    evidences = i.Evidences.Select(e => new { kind = e.Kind, entryCount = e.EntryCount, samples = e.Samples }),
                }),
                diagnostics = report.Diagnostics,
            }, JsonOptions));
            return 0;
        }

        Console.WriteLine($"启用条目     : {report.EnabledMods} / {report.TotalMods}");
        Console.WriteLine($"all          : {report.AllCount}");
        Console.WriteLine($"host         : {report.HostCount}（本版不产出：需要作者说明或双机实测）");
        Console.WriteLine($"personal     : {report.PersonalCount}");
        Console.WriteLine($"review       : {report.ReviewCount}");
        Console.WriteLine();

        foreach (var group in report.Items.GroupBy(i => i.Scope).OrderBy(g => g.Key))
        {
            Console.WriteLine($"--- {group.Key} ({group.Count()}) ---");
            foreach (var item in group.Take(10))
            {
                Console.WriteLine($"  {item.Title}");
                Console.WriteLine($"      {item.Reason}");
            }

            if (group.Count() > 10)
            {
                Console.WriteLine($"  ... 其余 {group.Count() - 10} 条省略");
            }

            Console.WriteLine();
        }

        foreach (var d in report.Diagnostics)
        {
            Console.WriteLine($"  · {d}");
        }

        return 0;
    }
    private static int RunImport(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var packPath = options.Last("pack") ?? options.PositionalFirst;
        if (string.IsNullOrWhiteSpace(packPath))
        {
            Console.Error.WriteLine("用法：probe import --pack <文件> --game-root <路径> [--commit] [--max-bytes N] [--no-game-check]");
            return 2;
        }

        var commit = options.Has("commit");
        var maxBytes = (long)options.Int("max-bytes", 0) * 1024 * 1024;
        var workDir = options.Last("work-dir") ?? AddonListApplier.DefaultWorkDirectory;

        var installer = new ModPackInstaller(workDir);
        var result = installer.Install(
            packPath,
            installation,
            commit,
            maxBytes,
            requireGameStopped: !options.Has("no-game-check"));

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.import.v1",
                packPath = Path.GetFullPath(packPath),
                commit,
                result.Success,
                result.Stage,
                result.Error,
                result.FilesCopied,
                result.BytesCopied,
                result.ConfigChanges,
                result.RolledBack,
                result.JournalPath,
                steps = result.Steps.Select(s => new { s.Kind, s.Target, s.Source, s.Success, s.Note }),
                log = result.Log,
            }, JsonOptions));
            return result.Success ? 0 : 1;
        }

        Console.WriteLine($"模式         : {(commit ? "真写" : "预览（未写盘）")}");
        Console.WriteLine($"包           : {Path.GetFullPath(packPath)}");
        Console.WriteLine($"结果         : {(result.Success ? "成功" : "失败")}");
        Console.WriteLine($"阶段         : {result.Stage}");
        Console.WriteLine($"文件 / 字节  : {result.FilesCopied} 个 / {result.BytesCopied / 1024.0 / 1024.0:F1} MB");
        Console.WriteLine($"配置变更     : {result.ConfigChanges}");
        if (result.Error is not null)
        {
            Console.WriteLine($"错误         : {result.Error}");
        }

        if (result.JournalPath is not null)
        {
            Console.WriteLine($"journal      : {result.JournalPath}");
        }

        Console.WriteLine();
        foreach (var s in result.Steps)
        {
            var mark = s.Success ? "✓" : "✗";
            Console.WriteLine($"  {mark} [{s.Kind}] {Path.GetFileName(s.Target)}{(s.Note is null ? "" : "  — " + s.Note)}");
        }

        if (result.RolledBack)
        {
            Console.WriteLine();
            Console.WriteLine("已回滚本轮新建的文件。");
        }

        return result.Success ? 0 : 1;
    }
    private static int RunImportPlan(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var packPath = options.Last("pack") ?? options.PositionalFirst;
        if (string.IsNullOrWhiteSpace(packPath))
        {
            Console.Error.WriteLine("用法：probe import-plan --pack <文件> --game-root <路径> [--max-bytes N] [--json]");
            return 2;
        }

        var maxBytes = (long)options.Int("max-bytes", 0) * 1024 * 1024;
        var plan = new ModPackImporter().BuildPlan(packPath, installation, maxBytes);

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.import-plan.v1",
                packPath = Path.GetFullPath(plan.PackPath),
                gameDataRoot = plan.GameDataRoot,
                packName = plan.Manifest?.Name,
                itemCount = plan.Items.Count,
                reuseCount = plan.ReuseCount,
                importCount = plan.ImportCount,
                needDownloadCount = plan.NeedDownloadCount,
                versionDiffersCount = plan.VersionDiffersCount,
                blockedCount = plan.BlockedCount,
                bytesToWrite = plan.BytesToWrite,
                items = plan.Items.Select(i => new
                {
                    key = i.Key,
                    title = i.Title,
                    action = i.Action.ToString(),
                    reason = i.Reason,
                    localPath = i.LocalPath,
                    payload = i.PayloadPath,
                    packSha256 = i.PackSha256,
                    localSha256 = i.LocalSha256,
                    bytes = i.Bytes,
                }),
                diagnostics = plan.Diagnostics,
                issues = plan.Issues.Select(i => new { i.Severity, i.Code, i.Message, i.ItemKey }),
            }, JsonOptions));
            return 0;
        }

        Console.WriteLine($"包           : {Path.GetFullPath(plan.PackPath)}");
        if (plan.Manifest is not null)
        {
            Console.WriteLine($"清单         : {plan.Manifest.Name}，revision {plan.Manifest.Revision}，{plan.Manifest.Items.Count} 条");
        }

        Console.WriteLine($"目标         : {plan.GameDataRoot}");
        Console.WriteLine();
        Console.WriteLine($"复用         : {plan.ReuseCount}");
        Console.WriteLine($"可导入       : {plan.ImportCount}（需写 {plan.BytesToWrite / 1024.0 / 1024.0:F1} MB）");
        Console.WriteLine($"需下载       : {plan.NeedDownloadCount}");
        Console.WriteLine($"版本差异     : {plan.VersionDiffersCount}");
        Console.WriteLine($"超限阻止     : {plan.BlockedCount}");
        Console.WriteLine();

        foreach (var group in plan.Items.GroupBy(i => i.Action).OrderBy(g => g.Key))
        {
            Console.WriteLine($"--- {group.Key} ({group.Count()}) ---");
            foreach (var item in group.Take(8))
            {
                Console.WriteLine($"  {item.Title}");
                Console.WriteLine($"      {item.Reason}");
            }

            if (group.Count() > 8)
            {
                Console.WriteLine($"  ... 其余 {group.Count() - 8} 条省略");
            }

            Console.WriteLine();
        }

        foreach (var issue in plan.Issues)
        {
            Console.WriteLine($"  {issue}");
        }

        foreach (var d in plan.Diagnostics)
        {
            Console.WriteLine($"  · {d}");
        }

        return 0;
    }
    private static int RunInspectPack(OptionBag options)
    {
        var path = options.Last("path") ?? options.PositionalFirst;
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("用法：probe inspect-pack <文件> [--max-bytes N] [--json]");
            return 2;
        }

        var maxBytes = (long)options.Int("max-bytes", 0) * 1024 * 1024;
        var inspection = new ModPackInspector().Inspect(path, maxBytes);

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.inspect-pack.v1",
                path = Path.GetFullPath(path),
                isZip = inspection.IsZip,
                ok = inspection.Ok,
                errorCount = inspection.ErrorCount,
                warningCount = inspection.WarningCount,
                itemsWithPayload = inspection.ItemsWithPayload,
                itemsWithoutPayload = inspection.ItemsWithoutPayload,
                declaredBytes = inspection.DeclaredBytes,
                actualPayloadBytes = inspection.ActualPayloadBytes,
                manifest = inspection.Manifest,
                issues = inspection.Issues.Select(i => new { i.Severity, i.Code, i.Message, i.ItemKey }),
            }, JsonOptions));
            return inspection.Ok ? 0 : 1;
        }

        Console.WriteLine($"文件         : {Path.GetFullPath(path)}");
        Console.WriteLine($"容器         : {(inspection.IsZip ? "ZIP (.l4d2pack)" : "纯清单 (.json)")}");
        Console.WriteLine($"结论         : {(inspection.Ok ? "通过" : "不通过")}");
        Console.WriteLine($"问题         : 错误 {inspection.ErrorCount} / 警告 {inspection.WarningCount}");

        if (inspection.Manifest is not null)
        {
            var m = inspection.Manifest;
            Console.WriteLine($"清单         : {m.Name}，revision {m.Revision}，{m.Items.Count} 条");
            Console.WriteLine($"附带文件条目 : {inspection.ItemsWithPayload}，仅引用 {inspection.ItemsWithoutPayload}");
            Console.WriteLine($"声明 / 实际  : {inspection.DeclaredBytes / 1024.0 / 1024.0:F1} MB / {inspection.ActualPayloadBytes / 1024.0 / 1024.0:F1} MB");
        }

        foreach (var issue in inspection.Issues)
        {
            Console.WriteLine($"  {issue}");
        }

        return inspection.Ok ? 0 : 1;
    }
    private static int RunConflicts(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var limit = options.Int("limit", 50);
        var analyzer = new ConflictAnalyzer();
        var report = analyzer.Analyze(installation);

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.conflicts.v1",
                totalMods = report.TotalMods,
                enabledMods = report.EnabledMods,
                analyzedMods = report.AnalyzedMods,
                totalEntries = report.TotalEntries,
                identicalCount = report.IdenticalCount,
                differingCount = report.DifferingCount,
                resourceConflictCount = report.ResourceConflicts,
                metadataOverlapCount = report.MetadataOverlaps,
                conflictCount = report.Conflicts.Count,
                elapsedMs = (long)report.Elapsed.TotalMilliseconds,
                conflicts = report.Conflicts.Take(limit).Select(c => new
                {
                    path = c.EntryPath,
                    topLevel = c.TopLevel,
                    sameContent = c.SameContent,
                    isMetadata = c.IsMetadata,
                    providers = c.Providers.Select(p => new
                    {
                        key = p.StableKey,
                        name = p.DisplayName,
                        crc = p.Crc32.ToString("X8"),
                        length = p.Length,
                    }),
                }),
                diagnostics = report.Diagnostics,
            }, JsonOptions));
            return 0;
        }

        Console.WriteLine($"包           : {report.TotalMods} 个，启用 {report.EnabledMods} 个，成功解析 {report.AnalyzedMods} 个");
        Console.WriteLine($"条目         : {report.TotalEntries}");
        Console.WriteLine($"资源冲突     : {report.ResourceConflicts}（内容不同 {report.DifferingCount} / 目录摘要相同 {report.IdenticalCount}）");
        Console.WriteLine($"元数据重叠   : {report.MetadataOverlaps}（addoninfo / addonimage，已折叠，不影响游戏内表现）");
        Console.WriteLine($"耗时         : {report.Elapsed.TotalMilliseconds:F0} ms");
        Console.WriteLine();

        var shown = report.Conflicts.Where(x => !x.IsMetadata).ToList();

        if (shown.Count == 0)
        {
            Console.WriteLine("没有发现资源文件层面的同路径覆盖。");
        }
        else
        {
            foreach (var c in shown.Take(limit))
            {
                var tag = c.SameContent ? "[同内容]" : "[内容不同]";
                Console.WriteLine($"{tag} {c.EntryPath}   ({c.TopLevel})");
                foreach (var p in c.Providers)
                {
                    Console.WriteLine($"      {p.DisplayName,-28} crc={p.Crc32:X8} len={p.Length}");
                }
            }

            if (shown.Count > limit)
            {
                Console.WriteLine($"... 其余 {shown.Count - limit} 条省略（--limit 或 --json）");
            }
        }

        foreach (var d in report.Diagnostics)
        {
            Console.WriteLine($"  · {d}");
        }

        return 0;
    }
    private static int RunApply(OptionBag options)
    {
        var revertPath = options.Last("revert");
        var workDir = options.Last("work-dir") ?? AddonListApplier.DefaultWorkDirectory;
        var applier = new AddonListApplier(workDir);

        if (!string.IsNullOrWhiteSpace(revertPath))
        {
            var revert = applier.Revert(revertPath);
            Console.WriteLine($"回滚         : {(revert.Success ? "成功" : "失败")}");
            Console.WriteLine($"阶段         : {revert.Stage}");
            if (revert.Error is not null)
            {
                Console.WriteLine($"错误         : {revert.Error}");
            }

            foreach (var line in revert.Log)
            {
                Console.WriteLine($"  · {line}");
            }

            return revert.Success ? 0 : 1;
        }

        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var planPath = options.Last("plan");
        if (string.IsNullOrWhiteSpace(planPath) || !File.Exists(planPath))
        {
            Console.Error.WriteLine("需要 --plan <方案 JSON>。");
            return 2;
        }

        PlanFile? plan;
        try
        {
            plan = JsonSerializer.Deserialize<PlanFile>(File.ReadAllText(planPath), JsonOptions);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"方案无法解析：{ex.GetType().Name}: {ex.Message}");
            return 2;
        }

        if (plan is null || plan.Items.Count == 0)
        {
            Console.Error.WriteLine("方案里没有条目。");
            return 2;
        }

        var desired = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in plan.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.Key))
            {
                desired[item.Key] = item.Enabled;
            }
        }

        var current = new AddonListReader().Read(installation.AddonListPath);
        var merge = new AddonListMerger().Compute(null, current, desired);
        var edit = new AddonListEditor().Compute(current, merge.Effective);

        if (!options.Has("commit"))
        {
            Console.WriteLine("=== 预览（未写盘） ===");
            Console.WriteLine($"方案       : {plan.Name ?? "(未命名)"}，{desired.Count} 项");
            Console.WriteLine($"将改动     : {merge.ChangeCount} 项，冲突 {merge.ConflictCount}");
            Console.WriteLine($"原文件     : {current.RawBytes.Length} 字节, sha256={Trunc(current.Sha256)}");
            Console.WriteLine(edit.Changed
                ? $"新内容     : {edit.Bytes.Length} 字节, sha256={Trunc(edit.NewSha256)}"
                : "新内容     : 无变化，不需要写");

            foreach (var d in merge.Decisions.Where(x => x.Outcome != MergeOutcome.AlreadyMatches))
            {
                Console.WriteLine($"  {d.Describe()}");
            }

            Console.WriteLine();
            Console.WriteLine("要真正写入，加 --commit。");
            return 0;
        }

        // 真写：先拿写锁（防另一个管理器实例同时改）
        using var writeLock = WriteLock.TryAcquire(Path.Combine(workDir, "apply"), "probe-apply");
        if (!writeLock.IsHeld)
        {
            Console.Error.WriteLine($"另一个进程正在写：{writeLock.OwnerInfo}");
            return 5;
        }

        var result = applier.Apply(installation, edit, requireGameStopped: !options.Has("no-game-check"));

        Console.WriteLine("=== 写入结果 ===");
        Console.WriteLine($"结果       : {(result.Success ? "成功" : "失败")}");
        Console.WriteLine($"阶段       : {result.Stage}");
        Console.WriteLine($"操作 ID    : {result.OperationId}");
        Console.WriteLine($"journal    : {result.JournalPath}");
        if (result.SnapshotPath is not null)
        {
            Console.WriteLine($"快照       : {result.SnapshotPath}");
        }

        Console.WriteLine($"sha256     : {Trunc(result.BeforeSha256)} → {Trunc(result.AfterSha256)}");
        if (result.Error is not null)
        {
            Console.WriteLine($"错误       : {result.Error}");
        }

        foreach (var line in result.Log)
        {
            Console.WriteLine($"  · {line}");
        }

        if (!result.Success && result.RolledBack)
        {
            Console.WriteLine();
            Console.WriteLine("已按快照回滚；如需人工确认，用 --revert 指定 journal。");
        }

        return result.Success ? 0 : 1;
    }
    private static int RunPlan(OptionBag options)
    {
        var installation = ResolveInstallation(options, out _);
        if (installation is null)
        {
            return 3;
        }

        var planPath = options.Last("plan");
        if (string.IsNullOrWhiteSpace(planPath) || !File.Exists(planPath))
        {
            Console.Error.WriteLine("需要 --plan <方案 JSON>。格式：{ \"name\": \"...\", \"items\": [ { \"key\": \"workshop\\\\123.vpk\", \"enabled\": true } ] }");
            return 2;
        }

        PlanFile? plan;
        try
        {
            plan = JsonSerializer.Deserialize<PlanFile>(File.ReadAllText(planPath), JsonOptions);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"方案文件无法解析：{ex.GetType().Name}: {ex.Message}");
            return 2;
        }

        if (plan is null || plan.Items.Count == 0)
        {
            Console.Error.WriteLine("方案里没有条目。");
            return 2;
        }

        var desired = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in plan.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.Key))
            {
                desired[item.Key] = item.Enabled;
            }
        }

        var current = new AddonListReader().Read(installation.AddonListPath);

        AddonListDocument? baseline = null;
        var baselinePath = options.Last("baseline");
        if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
        {
            var baselinePlan = JsonSerializer.Deserialize<PlanFile>(File.ReadAllText(baselinePath), JsonOptions);
            if (baselinePlan is not null)
            {
                var sb = new System.Text.StringBuilder("\"AddonList\"\n{\n");
                foreach (var item in baselinePlan.Items)
                {
                    sb.Append($"\t\"{item.Key}\"\t\t\"{(item.Enabled ? 1 : 0)}\"\n");
                }

                sb.Append("}\n");

                var temp = Path.Combine(Path.GetTempPath(), $"baseline-{Guid.NewGuid():N}.txt");
                File.WriteAllText(temp, sb.ToString(), new System.Text.UTF8Encoding(false));
                try
                {
                    baseline = new AddonListReader().Read(temp);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
        }

        var merge = new AddonListMerger().Compute(baseline, current, desired);
        var edit = new AddonListEditor().Compute(current, merge.Effective);

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "probe.plan.v1",
                planName = plan.Name,
                addonListPath = current.Path,
                currentSha256 = current.Sha256,
                currentEntries = current.Entries.Count,
                baselineMissing = merge.BaselineMissing,
                changeCount = merge.ChangeCount,
                conflictCount = merge.ConflictCount,
                willWrite = edit.Changed,
                newSha256 = edit.NewSha256,
                newBytes = edit.Bytes.Length,
                decisions = merge.Decisions.Select(d => new
                {
                    d.Key,
                    baseline = d.Baseline,
                    current = d.Current,
                    desired = d.Desired,
                    outcome = d.Outcome.ToString(),
                    d.Note,
                }),
                changes = edit.Changes.Select(ch => new
                {
                    ch.Key,
                    from = ch.From,
                    to = ch.To,
                    kind = ch.Kind.ToString(),
                }),
                warnings = edit.Warnings,
            }, JsonOptions));
            return 0;
        }

        Console.WriteLine($"方案           : {plan.Name ?? "(未命名)"}，{desired.Count} 项");
        Console.WriteLine($"配置文件       : {current.Path}");
        Console.WriteLine($"当前状态       : {current.Entries.Count} 条, sha256={Trunc(current.Sha256)}");
        Console.WriteLine($"基线           : {(merge.BaselineMissing ? "无（按纯差异）" : "有")}");
        Console.WriteLine($"将改动         : {merge.ChangeCount} 项，冲突 {merge.ConflictCount} 项");
        Console.WriteLine();

        foreach (var d in merge.Decisions.Where(x => x.Outcome != MergeOutcome.AlreadyMatches))
        {
            Console.WriteLine($"  {d.Describe()}");
            if (d.Note is not null && d.Outcome is MergeOutcome.Conflict or MergeOutcome.KeepExternal)
            {
                Console.WriteLine($"      · {d.Note}");
            }
        }

        var unchanged = merge.Decisions.Count(x => x.Outcome == MergeOutcome.AlreadyMatches);
        if (unchanged > 0)
        {
            Console.WriteLine($"  （{unchanged} 项已是目标值，不需要动）");
        }

        foreach (var w in edit.Warnings)
        {
            Console.WriteLine($"  ! {w}");
        }

        Console.WriteLine();
        if (edit.Changed)
        {
            Console.WriteLine($"结果           : 会产生新内容 {edit.Bytes.Length} 字节，sha256={Trunc(edit.NewSha256)}");
            Console.WriteLine("               本命令是 dry-run，**没有写盘**。");
        }
        else
        {
            Console.WriteLine("结果           : 配置已符合方案，无需改动。");
        }

        return 0;
    }

    private sealed class PlanFile
    {
        public string? Name { get; set; }
        public List<PlanItem> Items { get; set; } = new();
    }

    private sealed class PlanItem
    {
        public string Key { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
    }
    private static int RunRtrial(OptionBag options)
    {
        var installation = ResolveInstallation(options, out var detection);
        if (installation is null || detection is null)
        {
            return 3;
        }

        var phase = (options.Last("phase") ?? "before").ToLowerInvariant();
        var steamRoot = options.Last("steam-root") ?? detection.SteamRoot;
        var statePath = options.Last("state")
                        ?? Path.Combine("docs", "verification", $"rtrial-{DateTime.Now:yyyyMMdd-HHmmss}.json");

        var trial = new StartupTrial();

        if (phase == "before")
        {
            var baseline = trial.Capture(installation, steamRoot);
            var dir = Path.GetDirectoryName(Path.GetFullPath(statePath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(statePath, StartupTrial.Serialize(baseline), new System.Text.UTF8Encoding(false));

            Console.WriteLine($"基线已保存: {Path.GetFullPath(statePath)}");
            Console.WriteLine($"时间         : {baseline.CapturedUtc:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine($"安装         : {baseline.InstallRoot}");
            Console.WriteLine($"build        : {baseline.BuildId ?? "未知"}");
            Console.WriteLine($"文件数       : {baseline.Files.Count}");
            Console.WriteLine($"addonlist    : {baseline.AddonListEntryCount} 条, sha256={Trunc(baseline.AddonListSha256)}");
            Console.WriteLine($"日志偏移     : workshop={baseline.WorkshopLogOffset}, content={baseline.ContentLogOffset}");
            Console.WriteLine($"游戏运行中   : {(baseline.GameRunning ? "是（建议先退出再拍基线）" : "否")}");
            Console.WriteLine();
            Console.WriteLine("现在去启动 L4D2，进主菜单待一会儿，再退出。");
            Console.WriteLine($"退出后用同一份基线对照：probe rtrial --phase after --state \"{statePath}\"");
            return 0;
        }

        if (phase != "after")
        {
            Console.Error.WriteLine("--phase 只接受 before 或 after。");
            return 2;
        }

        if (!File.Exists(statePath))
        {
            Console.Error.WriteLine($"基线文件不存在: {statePath}；先跑 --phase before。");
            return 3;
        }

        var loaded = StartupTrial.Deserialize<StartupBaseline>(File.ReadAllText(statePath));
        if (loaded is null)
        {
            Console.Error.WriteLine("基线文件无法解析。");
            return 3;
        }

        var result = trial.Compare(installation, steamRoot, loaded);

        if (options.Has("json"))
        {
            Console.WriteLine(StartupTrial.Serialize(result));
            return 0;
        }

        Console.WriteLine("=== R 实验结论 ===");
        Console.WriteLine($"判定         : {result.Verdict}");
        Console.WriteLine($"说明         : {result.VerdictNote}");
        Console.WriteLine($"基线 → 对照  : {result.BaselineUtc:MM-dd HH:mm:ss} → {result.ComparedUtc:MM-dd HH:mm:ss}（{result.ElapsedSeconds} 秒）");
        Console.WriteLine($"build        : {result.BuildIdBefore ?? "?"} → {result.BuildIdAfter ?? "?"}");
        Console.WriteLine($"文件数       : {result.FilesBefore} → {result.FilesAfter}");
        Console.WriteLine($"新增 / 消失  : {result.AddedFiles.Count} / {result.RemovedFiles.Count}");
        Console.WriteLine($"大小变化     : {result.SizeChangedFiles.Count}");
        Console.WriteLine($"仅时间变化   : {result.TimeOnlyChangedFiles.Count}");
        Console.WriteLine($"addonlist    : {(result.AddonListBefore == result.AddonListAfter ? "未变" : "变了")}");
        Console.WriteLine($"workshop 日志: {result.NewWorkshopLogEvents.Count} 条新事件");
        Console.WriteLine($"content 下载 : {result.SteamDownloadLines.Count} 条");

        foreach (var p in result.SizeChangedFiles.Take(8))
        {
            Console.WriteLine($"    ~ {p}");
        }

        foreach (var p in result.TimeOnlyChangedFiles.Take(8))
        {
            Console.WriteLine($"    t {p}");
        }

        foreach (var d in result.Diagnostics)
        {
            Console.WriteLine($"  · {d}");
        }

        return 0;
    }

    private static string Trunc(string? value) =>
        string.IsNullOrEmpty(value) ? "-" : value.Length <= 12 ? value : value[..12];
    private static int RunDtrial(OptionBag options)
    {
        var installation = ResolveInstallation(options, out var detection);
        if (installation is null || detection is null)
        {
            return 3;
        }

        var steamRoot = options.Last("steam-root") ?? detection.SteamRoot;
        var duration = Math.Max(10, options.Int("duration", 300));
        var poll = Math.Max(2, options.Int("poll", 5));
        var appId = options.Int("app", 550);

        var output = options.Last("output")
                     ?? Path.Combine("docs", "verification", $"dtrial-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.Error.WriteLine("收到中断，正在收尾…");
        };
        Console.CancelKeyPress += handler;

        try
        {
            Console.WriteLine($"观测目录 : {installation.AddonsRoot}");
            Console.WriteLine($"Steam 根 : {steamRoot ?? "(未知，L1 缺席)"}");
            Console.WriteLine($"时长     : {duration} 秒（轮询 {poll} 秒）");
            Console.WriteLine($"时间线   : {Path.GetFullPath(output)}");
            Console.WriteLine();
            Console.WriteLine("现在请去 Steam 客户端订阅一个新条目。观察期内不要关掉本窗口。");
            Console.WriteLine();

            var trial = new DiscoveryTrial();
            var result = trial.RunAsync(
                installation,
                steamRoot,
                output,
                TimeSpan.FromSeconds(duration),
                TimeSpan.FromSeconds(poll),
                appId,
                Console.WriteLine,
                cts.Token).GetAwaiter().GetResult();

            if (options.Has("json"))
            {
                Console.WriteLine(DiscoveryTrial.Serialize(result));
                return 0;
            }

            Console.WriteLine();
            Console.WriteLine("=== D 实验结论 ===");
            Console.WriteLine($"判定         : {result.Verdict}");
            Console.WriteLine($"说明         : {result.VerdictNote}");
            Console.WriteLine($"观察时长     : {result.DurationSeconds} 秒");
            Console.WriteLine($"L1 日志      : {result.LogPath ?? "(无)"}");
            Console.WriteLine($"L1 事件      : {result.SubscriptionEvents.Count} 条（其中变化 {result.SubscriptionChangeCount} 次）");
            Console.WriteLine($"订阅条目数   : {result.StartItemCount?.ToString() ?? "?"} → {result.EndItemCount?.ToString() ?? "?"}");
            Console.WriteLine($"L3 新文件    : {result.NewFiles.Count} 个（稳定 {result.StabilizedFiles}）");
            foreach (var f in result.NewFiles.Take(10))
            {
                Console.WriteLine($"    + {f}");
            }

            foreach (var d in result.Diagnostics)
            {
                Console.WriteLine($"  · {d}");
            }

            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
    private static int RunLogFeed(OptionBag options)
    {
        var logPath = options.Last("log");
        string? steamRoot = options.Last("steam-root");

        if (string.IsNullOrWhiteSpace(logPath))
        {
            if (string.IsNullOrWhiteSpace(steamRoot))
            {
                var detection = new GameProbe().Detect(options.Last("game-root"), probeWriteCapability: false);
                steamRoot = detection.SteamRoot;
            }

            if (string.IsNullOrWhiteSpace(steamRoot))
            {
                Console.Error.WriteLine("无法确定 Steam 根目录；请用 --log 直接指定 workshop_log.txt，或用 --steam-root。");
                return 3;
            }

            logPath = WorkshopLogReader.ResolveDefaultLogPath(steamRoot);
        }

        var appId = options.Int("app", 550);
        var tail = options.Int("tail", 0);
        var reader = new WorkshopLogReader();
        var scan = reader.Scan(logPath, appId, tail);

        var payload = new LogFeedReport
        {
            Schema = "probe.logfeed.v1",
            LogPath = scan.LogPath,
            Exists = scan.Exists,
            FileKb = scan.FileLength is null ? null : Math.Round(scan.FileLength.Value / 1024.0, 1),
            LastWriteUtc = scan.LastWriteUtc,
            AppId = appId,
            TailLines = tail > 0 ? tail : null,
            TotalEvents = scan.Events.Count,
            KindCounts = scan.Events.GroupBy(e => e.Kind)
                .ToDictionary(g => g.Key, g => g.Count()),
            LastKnownItemCount = scan.LastKnownItemCount,
            LastChangeUtc = scan.LastChangeUtc,
            LastChangeItemCount = scan.LastChangeItemCount,
            Changes = scan.Events.Where(e => e.Kind == "changed")
                .Select(e => new LogChangeItem
                {
                    Timestamp = e.Timestamp,
                    ItemCount = e.ItemCount,
                    UpdateTime = e.UpdateTime,
                    LineNumber = e.LineNumber,
                }).ToList(),
            Recent = scan.Events.TakeLast(20).Select(e => new LogEventItem
            {
                Timestamp = e.Timestamp,
                Kind = e.Kind,
                ItemCount = e.ItemCount,
                InstalledCount = e.InstalledCount,
                NeededCount = e.NeededCount,
                LineNumber = e.LineNumber,
                Raw = e.RawLine,
            }).ToList(),
            Problem = scan.Problem,
        };

        if (options.Has("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
            return 0;
        }

        if (!scan.Exists)
        {
            Console.WriteLine($"日志不存在: {payload.LogPath}");
            Console.WriteLine("Steam 未运行过工坊相关操作时可能没有这个文件；这不代表订阅不可观测。");
            return 0;
        }

        Console.WriteLine($"日志           : {payload.LogPath}");
        Console.WriteLine($"大小 / 最后写  : {payload.FileKb} KB / {payload.LastWriteUtc:yyyy-MM-dd HH:mm:ss} UTC");
        Console.WriteLine($"AppID          : {payload.AppId}（事件 {payload.TotalEvents} 条）");
        foreach (var (kind, count) in payload.KindCounts.OrderByDescending(kv => kv.Value))
        {
            Console.WriteLine($"  {kind,-10} {count}");
        }

        Console.WriteLine();
        Console.WriteLine($"最后观测条目数 : {payload.LastKnownItemCount?.ToString() ?? "(未观测到)"}");
        Console.WriteLine($"最后一次变化   : {(payload.LastChangeUtc is null ? "(日志里没有变化记录)" : $"{payload.LastChangeUtc:yyyy-MM-dd HH:mm:ss} → {payload.LastChangeItemCount} 项")}");

        if (payload.Changes.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("订阅变化时间线（这是 D 实验要的第一手证据）:");
            foreach (var c in payload.Changes)
            {
                Console.WriteLine($"  {c.Timestamp:yyyy-MM-dd HH:mm:ss}  条目数 {c.ItemCount}  (行 {c.LineNumber})");
            }
        }

        if (payload.Problem is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"读取问题: {payload.Problem}");
        }

        return 0;
    }

    private static GameInstallation? ResolveInstallation(OptionBag options, out GameDetectionResult? detection)
    {
        var gameProbe = new GameProbe();
        detection = gameProbe.Detect(options.Last("game-root"), probeWriteCapability: false);
        var installation = detection.Preferred;

        if (installation is null)
        {
            Console.Error.WriteLine("未定位到游戏安装。请用 --game-root 指定安装根或 left4dead2 目录。");
            foreach (var line in detection.Diagnostics)
            {
                Console.Error.WriteLine($"  - {line}");
            }
        }

        return installation;
    }

    private static OptionBag ParseOptions(string[] args)
    {
        var bag = new OptionBag();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                bag.PositionalFirst ??= arg;
                continue;
            }

            var key = arg[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                bag.Add(key, args[i + 1]);
                i++;
            }
            else
            {
                bag.Add(key, null);
            }
        }

        return bag;
    }

    /// <summary>支持重复键（例如多个 --item）与无值开关（--json）。</summary>
    private sealed class OptionBag
    {
        private readonly Dictionary<string, List<string?>> _values = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string key, string? value)
        {
            if (!_values.TryGetValue(key, out var list))
            {
                list = new List<string?>();
                _values[key] = list;
            }

            list.Add(value);
        }

        public bool Has(string key) => _values.ContainsKey(key);

        public string? Last(string key) =>
            _values.TryGetValue(key, out var list) && list.Count > 0 ? list[^1] : null;

        public IReadOnlyList<string> All(string key) =>
            _values.TryGetValue(key, out var list)
                ? list.Where(v => v is not null).Select(v => v!).ToList()
                : Array.Empty<string>();

        /// <summary>第一个非 -- 开头的位置参数。</summary>
        public string? PositionalFirst { get; set; }

        public int Int(string key, int fallback)
        {
            var raw = Last(key);
            return int.TryParse(raw, out var value) ? value : fallback;
        }
    }

    // ---- 报告契约（与规格第 12 节对齐） ----

    private sealed class DoctorReport
    {
        public required string Schema { get; init; }
        public required DateTimeOffset GeneratedUtc { get; init; }
        public required RuntimeInfo Runtime { get; init; }
        public required SteamInfo Steam { get; init; }
        public required GameInfo Game { get; init; }
        public required AccountInfo Account { get; init; }
        public required List<CandidateInfo> Candidates { get; init; }
        public required CapabilityInfo Capabilities { get; init; }
        public required List<string> Diagnostics { get; init; }
    }

    private sealed class RuntimeInfo
    {
        public required string DotnetVersion { get; init; }
        public required string OsDescription { get; init; }
        public required string ProcessArchitecture { get; init; }
        public required bool Is64BitProcess { get; init; }
    }

    private sealed class SteamInfo
    {
        public string? Root { get; init; }
        public required int LibraryCount { get; init; }
        public required List<string> Libraries { get; init; }
    }

    private sealed class GameInfo
    {
        public required bool Found { get; init; }
        public required int CandidateCount { get; init; }
        public string? InstallRoot { get; init; }
        public string? GameDataRoot { get; init; }
        public string? BuildId { get; init; }
        public required bool ManifestValid { get; init; }
        public required WriteCapability WriteCapability { get; init; }
        public string? WriteProblem { get; init; }
        public required GameRunState GameRunning { get; init; }
    }

    private sealed class AccountInfo
    {
        public string? SteamId64 { get; init; }
        public required AccountConfidence Confidence { get; init; }
        public required string Evidence { get; init; }
    }

    private sealed class CandidateInfo
    {
        public required string Library { get; init; }
        public required string InstallRoot { get; init; }
        public required string GameDataRoot { get; init; }
        public string? BuildId { get; init; }
        public required bool ManifestValid { get; init; }
        public required bool IsUsable { get; init; }
    }

    private sealed class CapabilityInfo
    {
        public required string SubscriptionDiscovery { get; init; }
        public required string Prefetch { get; init; }
        public required string GameReuse { get; init; }
        public required string Notes { get; init; }
    }

    private sealed class ScanReport
    {
        public required string Schema { get; init; }
        public required string GameRoot { get; init; }
        public required string GameDataRoot { get; init; }
        public string? BuildId { get; init; }
        public required long ElapsedMs { get; init; }
        public required DateTimeOffset StartedUtc { get; init; }
        public required int TotalCount { get; init; }
        public required int WorkshopCount { get; init; }
        public required int LocalCount { get; init; }
        public required int EnabledCount { get; init; }
        public required int FailedCount { get; init; }
        public required List<ModReport> Mods { get; init; }
        public required List<string> Diagnostics { get; init; }
    }

    private sealed class ModReport
    {
        public required string StableKey { get; init; }
        public required string Source { get; init; }
        public string? WorkshopId { get; init; }
        public required string DisplayName { get; init; }
        public string? AddonListKey { get; init; }
        public required string Shape { get; init; }
        public bool? Enabled { get; init; }
        public required long TotalBytes { get; init; }
        public string? Preview { get; init; }
        public string? Problem { get; init; }
        public required List<MemberReport> Members { get; init; }
        public VpkReport? Vpk { get; init; }
    }

    private sealed class MemberReport
    {
        public required string Name { get; init; }
        public required string Role { get; init; }
        public required long Bytes { get; init; }
    }

    private sealed class VpkReport
    {
        public required int EntryCount { get; init; }
        public required bool HasMissions { get; init; }
        public required Dictionary<string, int> TopLevel { get; init; }
        public string? Error { get; init; }
    }

    private sealed class PrefetchReport
    {
        public required string Schema { get; init; }
        public required string GameDataRoot { get; init; }
        public required DateTimeOffset GeneratedUtc { get; init; }
        public required PrefetchCapability Capability { get; init; }
        public required List<PrefetchItem> Items { get; init; }
    }

    private sealed class PrefetchCapability
    {
        public required string DownloadChannel { get; init; }
        public required string Note { get; init; }
    }

    private sealed class PrefetchItem
    {
        public required string WorkshopId { get; init; }
        public required string Status { get; init; }
        public string? PrimaryPath { get; init; }
        public string? PackageShape { get; init; }
        public long? Bytes { get; init; }
        public DateTimeOffset? LastWriteUtc { get; init; }
        public string? Sha256 { get; init; }
        public int? VpkEntryCount { get; init; }
        public string? VpkError { get; init; }
        public bool? Enabled { get; init; }
        public string? AddonListKey { get; init; }
        public required List<string> Members { get; init; }
        public required List<string> Notes { get; init; }
    }

    private sealed class IndexSummaryReport
    {
        public required int Total { get; init; }
        public required int Workshop { get; init; }
        public required int Local { get; init; }
        public required int Enabled { get; init; }
        public required int Unlisted { get; init; }
        public required int Broken { get; init; }
        public required long TotalBytes { get; init; }
        public DateTimeOffset? LastIndexedUtc { get; init; }
    }

    private sealed class LogFeedReport
    {
        public required string Schema { get; init; }
        public required string LogPath { get; init; }
        public required bool Exists { get; init; }
        public double? FileKb { get; init; }
        public DateTimeOffset? LastWriteUtc { get; init; }
        public required int AppId { get; init; }
        public int? TailLines { get; init; }
        public required int TotalEvents { get; init; }
        public required Dictionary<string, int> KindCounts { get; init; }
        public int? LastKnownItemCount { get; init; }
        public DateTimeOffset? LastChangeUtc { get; init; }
        public int? LastChangeItemCount { get; init; }
        public required List<LogChangeItem> Changes { get; init; }
        public required List<LogEventItem> Recent { get; init; }
        public string? Problem { get; init; }
    }

    private sealed class LogChangeItem
    {
        public required DateTimeOffset Timestamp { get; init; }
        public int? ItemCount { get; init; }
        public long? UpdateTime { get; init; }
        public required int LineNumber { get; init; }
    }

    private sealed class LogEventItem
    {
        public required DateTimeOffset Timestamp { get; init; }
        public required string Kind { get; init; }
        public int? ItemCount { get; init; }
        public int? InstalledCount { get; init; }
        public int? NeededCount { get; init; }
        public required int LineNumber { get; init; }
        public required string Raw { get; init; }
    }
    private sealed class IndexReport
    {
        public required string Schema { get; init; }
        public required string DbPath { get; init; }
        public required string GameRoot { get; init; }
        public required string GameDataRoot { get; init; }
        public required long ElapsedMs { get; init; }
        public required bool VerifyDigests { get; init; }
        public required int Inspected { get; init; }
        public required int ParseSucceeded { get; init; }
        public required int ParseFailed { get; init; }
        public required int Reused { get; init; }
        public required int DigestVerified { get; init; }
        public required int DigestBaselineEstablished { get; init; }
        public required int DigestMismatched { get; init; }
        public required int Added { get; init; }
        public required int Updated { get; init; }
        public required int Removed { get; init; }
        public required int RejectedStaleWrites { get; init; }
        public required int Total { get; init; }
        public required IndexSummaryReport Summary { get; init; }
        public required List<string> Diagnostics { get; init; }
    }

    private sealed class QueryReport
    {
        public required string Schema { get; init; }
        public required string DbPath { get; init; }
        public required long InstallationId { get; init; }
        public required IndexSummaryReport Summary { get; init; }
        public required List<QueryItem> Items { get; init; }
    }

    private sealed class QueryItem
    {
        public required string StableKey { get; init; }
        public required string DisplayName { get; init; }
        public required string Source { get; init; }
        public required string Shape { get; init; }
        public bool? Enabled { get; init; }
        public required long TotalBytes { get; init; }
        public required int EntryCount { get; init; }
        public required bool HasMissions { get; init; }
        public string? Preview { get; init; }
        public string? Problem { get; init; }
        public required int Members { get; init; }
        public required DateTimeOffset IndexedUtc { get; init; }
    }
}
