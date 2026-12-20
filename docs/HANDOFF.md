# L4D2 MOD 管理器 · 完整交接文档

**交接日期**　2026-11-25
**工程状态**　M0 只读原型 + 方案写入 + 联机包全链路；三条网络通道未实测
**代码规模**　55 个源文件 / 12,402 行；21 个测试文件 / 172 个测试全绿
**仓库状态**　`git init` 已完成并暂存 97 个文件，**但一次提交都没有**（见 §2.4）

---

## 0. 一分钟速览

这是什么：按一份 334 行实施规格做的《求生之路 2》通用 MOD 管理器，Windows x64 + WPF + .NET 10。

**能做什么（真机验证过）**

- 定位 Steam 库与 L4D2 安装，读出 build、账号线索、写能力
- 只读扫描 91 个工坊包（3.6 GB），识别单文件/拆卷/坏包
- SQLite 增量索引：没变的包零解析（复用扫描 29–33 ms）
- 冲突检测：找出多个启用包覆盖同一资源路径（22 条真实冲突）
- 联机分类：按包内路径分 `all` / `personal` / `review`
- 联机包导出 / 校验 / 规划 / 落地（临时库闭环）
- 方案 dry-run / 真写 / 回滚（临时库闭环，SHA-256 逐字节恢复）
- 桌面端列表，带「联机」与「冲突」两列

**不能做什么（工具就绪但没测过）**

- **D 发现订阅**：`not-tested`
- **P 取得正文**：`local-only`，没有任何下载通道
- **R 游戏复用**：`not-tested`

**为什么不能做**：这三条都需要真实动作（启动游戏、在 Steam 订阅、授权真机写入），自动流程无法代替。详见 §8。

---

## 1. 环境与依赖

### 1.1 基准机实测环境

| 项 | 值 |
| --- | --- |
| OS | Windows 11 专业版 build 26300 x64 |
| .NET SDK | **10.0.404**（`global.json` 锁定，`rollForward: latestFeature`） |
| .NET 运行时 | 10.0.15 |
| Git | 2.56.1 |
| 游戏 | Steam 版 L4D2，**build 23990068**，单库，14.96 GB |
| Steam 根 | `c:\program files (x86)\steam` |

开工时这台机器**没有 .NET SDK 也没有 Git**，是后来装的：

```powershell
winget install Microsoft.DotNet.SDK.10
winget install Git.Git
```

### 1.2 NuGet 依赖（已锁版本，`Directory.Packages.props`）

| 包 | 版本 | 用途 |
| --- | --- | --- |
| ValvePak | 7.2.0.221 | 读 Source VPK |
| ValveKeyValue | 0.80.0.542 | 读 KV1 文本 |
| Microsoft.Data.Sqlite | 10.0.15 | 索引库 |
| CommunityToolkit.Mvvm | 8.4.2 | 桌面端（当前只引未用） |
| xunit.v3 | 4.0.3 | 测试 |

### 1.3 从零跑起来

```powershell
cd L4D2ModManager
dotnet --info                                   # 应显示 10.0.404
dotnet restore .\L4D2Mods.sln --locked-mode
dotnet build   .\L4D2Mods.sln -c Release --no-restore
dotnet test    .\tests\L4D2Mods.Tests\L4D2Mods.Tests.csproj -c Release --no-build
dotnet publish .\src\L4D2Mods.Desktop\L4D2Mods.Desktop.csproj -c Release -r win-x64 --self-contained true --no-restore -o .\artifacts\win-x64
```

预期：172 个测试通过，约 30 秒。

### 1.4 环境坑（都踩过，别再踩）

| 坑 | 现象 | 解法 |
| --- | --- | --- |
| **.NET 10 的 `dotnet test`** | 报 `Testing with VSTest target is no longer supported` | 必须在 **`global.json`** 里写 `"test": { "runner": "Microsoft.Testing.Platform" }`。写 `dotnet.config` **无效** —— 这一点 `dotnet test --help` 都没说清 |
| `dotnet new sln` | .NET 10 默认生成 `.slnx` | 加 `--format sln` 才得到传统 `.sln` |
| **ValveKeyValue 0.80 API** | `Deserialize()` 返回 `KVDocument` 不是 `KVObject` | 用 `.Root`；`KVObject.Children` 是 `IEnumerable<KeyValuePair<string, KVObject>>`，取 `c.Key` / `c.Value` |
| **ValvePak 7.2 API** | 没有 `FullPath` / `ReadEntry` 返回 void | 用 `entry.GetFullPath()`；`package.ReadEntry(entry, out data, validateCrc)` 是 void |
| `Environment.GetFolderPath` | 被 `L4D2Mods.Infrastructure.Environment` 命名空间遮蔽 | 写全 `System.Environment.GetFolderPath` |
| **PowerShell 加载 ValvePak** | `New-Object ValvePak.Package` 找不到类型 | 造 VPK 只能在 C# 测试里做，不要用 `pwsh` |
| **`Get-Content` 显示中文乱码** | UTF-8 文件被按 GBK 解码 | 加 `-Encoding UTF8`。文件本身没坏，只是显示假象 |

---

## 2. 代码结构

### 2.1 五个项目

```
src/L4D2Mods.Core            纯模型与边界接口（net10.0，不引用 WPF/SQLite/注册表）
src/L4D2Mods.Infrastructure  Steam/VPK/DB/扫描/写入/打包（net10.0-windows）
src/L4D2Mods.Desktop         WPF 壳（net10.0-windows，自包含 win-x64）
tools/L4D2Mods.Probe         CLI 探针（18 个命令）
tests/L4D2Mods.Tests         xUnit v3
```

### 2.2 主要类一览

| 命名空间 | 关键类 | 职责 |
| --- | --- | --- |
| `Core.Environment` | `GameInstallation`、`AccountScope` | 安装记录、账号可信度 |
| `Core.Mods` | `ModEntry`、`VpkSummary`、`ModScanResult` | 逻辑 MOD、VPK 摘要 |
| `Core.Indexing` | `CachedMod`、`IncrementalScanResult` | 索引记录、增量统计 |
| `Core.Packing` | `ModPackManifest`、`ModPackItem` | 联机包清单（v1 契约） |
| `Core.Vpk` | `IVpkReader`、`VpkEntryRef` | VPK 读取边界 |
| `Infrastructure.Steam` | `SteamLocator`、`WorkshopLogReader` | 库定位、工坊日志解析 |
| `Infrastructure.Environment` | `GameProbe` | F01 环境探测 |
| `Infrastructure.Scanning` | `ModScanner`（`Discover` + `Inspect` 两段） | F02 资产扫描 |
| `Infrastructure.Configuration` | `AddonListReader/Editor/Merger` | 配置文件读、最小改动写、三方合并 |
| `Infrastructure.Indexing` | `IndexStore`、`IncrementalIndexer`、`WriteLock` | F05 增量索引、单写入者 |
| `Infrastructure.Operations` | `AddonListApplier` | 快照 → 暂存 → 原子替换 → 回滚 |
| `Infrastructure.Watching` | `AddonWatcher` | 文件事件时间线 |
| `Infrastructure.Discovery` | `DiscoveryTrial` | D 实验执行器 |
| `Infrastructure.Startup` | `StartupTrial` | R 实验执行器 |
| `Infrastructure.Conflicts` | `ConflictAnalyzer` | F06 冲突引擎 |
| `Infrastructure.Lobby` | `LobbyClassifier` | F09 联机分类 |
| `Infrastructure.Packing` | `ModPackExporter/Inspector/Importer/Installer` | T07 全链路 |
| `Infrastructure.Verification` | `StatusReporter` | 从证据反推能力状态 |

### 2.3 分层约束（别破坏）

- `Core` 不引用 WPF、SQLite、注册表、Steam——只有可测的纯逻辑。
- `Infrastructure` 才碰真实磁盘与注册表，边界用接口（如 `IVpkReader`）隔离，测试可喂内存样本。
- 桌面端与探针调用**同一批**业务方法，不各写一套。

### 2.4 仓库状态（重要）

```
git init 已完成，97 个文件已 add，但**没有任何 commit**
```

接手第一件事应该是：

```powershell
git commit -m "feat: M0 只读原型 + 方案写入 + 联机包全链路"
```

`.gitignore` 已排除 `bin/ obj/ artifacts/ TestResults/ *.mdmp`。
`.gitattributes` 统一 `text=auto`，`*.sln` 用 CRLF。

---

## 3. 能力现状（诚实表）

用 `probe status` 可随时复查，它只认 `docs/verification/` 里的证据文件。

```
D 发现订阅     not-tested     [不可用]
P 取得正文     local-only     [不可用]
R 游戏复用     not-tested     [不可用]

T00 建项与依赖锁          [有回执]
T01 只读定位与扫描        [有回执]
T02 订阅发现 D / 前置下载 P  [有回执]
T03 客户端复用 R          [有回执]
T04 增量索引             [有回执]
T05 方案与恢复            [有回执]
T06 冲突解释与启动入口      [有回执]
T07 清单与带文件交换        [有回执]
T08 联机策略与差异页        [有回执]
T09 双机、分发与收尾        [无回执]
```

### 3.1 逐项验证程度

| 功能 | 验证程度 | 证据 |
| --- | --- | --- |
| 环境定位 | **真机** | `environment.md`、`doctor` |
| 91 包扫描 | **真机** | `scan-real-20261125-021337.json` |
| 增量索引 | **真机** | 首次 88–115 ms、复用 29–33 ms |
| 目录复核（`--verify`） | **真机** | 82 ms / 91 包 |
| 冲突检测 | **真机** | `conflicts-real-20261125-031150.json`（22 条） |
| 联机分类 | **真机** | `scopes-real-20261125-032329.json`（69/2/13/0） |
| 工坊日志解析 | **真机** | `logfeed-real-20261125-025235.json`（159 条事件，3 次变化） |
| 文件监听 | **真机 + 合成** | `watch-real-baseline-*.jsonl`、`watch-synthetic-grow-*.jsonl` |
| 配置写回 / 回滚 | **仅临时库** | `T05-report.md` |
| 联机包全链路 | **仅临时库** | `T07-report.md` |
| **D / P / R** | **未实测** | 无对应证据文件 |

---

## 4. 探针命令手册

统一入口：

```powershell
dotnet run --project .\tools\L4D2Mods.Probe -c Release -- <命令> [参数]
```

| 命令 | 作用 | 关键参数 | 是否只读 |
| --- | --- | --- | --- |
| `doctor` | 环境、Steam/游戏检测、写能力、账号可信度、D/P/R 能力表 | `--json` `--game-root` | ✅ |
| `scan` | 扫描 addons 与 workshop，输出条目/来源/失败 | `--json` `--game-root` | ✅ |
| `index` | 增量索引写库 | `--verify` `--db` `--json` | 写库（非游戏目录） |
| `query` | 从库里读列表，不碰磁盘 | `--filter` `--source` `--enabled` `--db` | ✅ |
| `watch` | 文件事件时间线（JSONL） | `--output` `--duration` `--reconcile` | ✅ |
| `logfeed` | 解析 `workshop_log.txt`，输出订阅变化时间线 | `--tail` `--app` `--log` | ✅ |
| `dtrial` | **D 实验执行器**：同时观察 L1 日志 + L3 文件 | `--duration` `--poll` | ✅ |
| `rtrial` | **R 实验执行器**：`--phase before` 拍基线，`--phase after` 对照 | `--state` | ✅ |
| `prefetch` | 某工坊 ID 的本地落地判定 | `--item` | ✅ |
| `plan` | 方案 dry-run（三方合并） | `--plan` `--baseline` | ✅ **绝不写** |
| `apply` | 真写 / 回滚 | `--commit` 才写；`--revert <journal>` | ⚠️ 写 |
| `conflicts` | 冲突检测 | `--limit` `--json` | ✅ |
| `scopes` | 联机分类 | `--json` | ✅ |
| `export` | 导出联机包 | `--out` `--with-files` `--max-bytes` | 写输出文件 |
| `inspect-pack` | 校验联机包 | `--max-bytes` | ✅ **不落地** |
| `import-plan` | 导入规划 | `--pack` `--max-bytes` | ✅ |
| `import` | 导入落地 | `--pack` `--commit` | ⚠️ 写 |
| `status` | 从证据反推能力状态与里程碑 | `--dir` | ✅ |

### 4.1 常用组合

```powershell
# 全量体检
probe doctor --json

# 索引 + 查列表
probe index --game-root "<安装根>"
probe query --filter chia --json

# 冲突与分类
probe conflicts --game-root "<安装根>" --limit 20
probe scopes --game-root "<安装根>"

# 导出 → 校验 → 规划
probe export --game-root "<安装根>" --out pack.l4d2pack --with-files
probe inspect-pack pack.l4d2pack
probe import-plan --pack pack.l4d2pack --game-root "<目标安装>"
```

---

## 5. 已验证的真机事实

这些不是模拟数据，都是在本机 91 个真实工坊包上跑出来的。

| 项 | 数值 | 来源 |
| --- | --- | --- |
| 工坊包 | 91 个，3.6 GB，启用 84 / 停用 7 | `scan` |
| 扫描耗时 | 冷 635 ms / 热 64 ms | `scan-real-*.json` |
| 索引首次 | 88–115 ms 解析 91 个 | T04 报告 |
| 索引复用 | 29–33 ms，0 解析 | T04 报告 |
| 目录复核 | 82 ms（增量成本约 47 ms） | T04 报告 |
| 冲突 | 22 条资源冲突 + 3 条元数据折叠，47–53 ms | `conflicts-real-*.json` |
| 分类 | personal 69 / all 2 / review 13 / host 0 | `scopes-real-*.json` |
| 订阅变化 | 日志里有 3 次真实变化：91 → 90 → 91 | `logfeed-real-*.json` |
| 坏包 | `2751142098.vpk` 只有 33 字节，内容是中文 `为什么要有大小才能上传` | 真机 |

### 5.1 三条结构性发现

**① L4D2 不走 Steam 标准工坊管线**

```
AppID 550 Workshop update 记录：0 条
AppID 550 update started 记录：6 条（全是 2026-11-06 的游戏本体更新）
```

同一天志里其它 AppID 有 181 条 `Workshop update changed`。本机也没有
`steamapps\workshop\appworkshop_550.acf`，`workshop_log.txt` 每次都是
`Loaded workshop items in "...\steamapps\workshop" (0 installed, 0 needed)`。

**结论**：工坊内容完全由游戏自己管在 `left4dead2\addons\workshop\`，
用 Steam 的 `Workshop update` 日志判断「有没有重下工坊正文」是**行不通的**，
只能靠文件层前后对比。这条写进了 `StartupTrial` 的类注释。

**② 订阅变化在 Steam 日志里有明确记录**

```
[2026-11-24 17:39:22] [AppID 550] Subscribed items did not change. Number of items: 90
[2026-11-24 22:54:03] [AppID 550] Subscribed items changed.   Number of items: 91
[2026-11-24 23:38:54] [AppID 550] Subscribed items did not change. Number of items: 91
```

**这是比 VPK 落盘更早的信号**：Steam 会周期性拉订阅列表，游戏关着也一样（46 次 `Requesting`）。

**③ 账号只能「本机推断」**

`loginusers.vdf` 里没有 `MostRecent` 键（该 Steam 版本），要用 `AutoLogin=1` + `timestamp` 排序；
再与 `appmanifest_550.acf` 的 `LastOwner` 交叉验证。两者一致也只说明「这台机器上次被谁用过」，
**不等于当前会话登录的账号**。所以最高只给 `Medium`，`High` 保留给将来的会话内确认（如 `GetSteamID`），
当前实现**不会产出** `High`。

---

## 6. 设计决策与踩过的坑（最值钱的一节）

### 6.1 增量索引：指纹只用 stat

**决定**：指纹 = 文件名 + 大小 + mtime，不读内容。

**理由**：91 个包 3.6 GB，读内容做比对不可接受；大小与时间足以发现替换。

**已知边界（必须知道）**：
- mtime 用 `!=` 比较（不是 `>`）—— 回退也能发现。
- **同长度 + 同 mtime 换版会漏判**。这是真实存在的漏判条件，有回归测试固定它：
  `Same_size_same_mtime_swap_is_missed_by_metadata_but_caught_by_digest_verify`。
- 补法是 `--verify`：读 VPK 目录算**目录摘要**（路径+CRC32+长度 → SHA-256），实测能抓到。

### 6.2 目录摘要不等于正文校验

目录摘要只覆盖「条目表」。**正文被改但目录里的 CRC 字段没同步更新时，它发现不了**。
所以：
- 列表用快速缓存；
- 后台做目录摘要复核；
- 导出/联机对齐/修复确认时才对正文做 SHA-256（**这一层没实现**）。

### 6.3 写入代数（epoch）必须持久化

第一版用内存 `Interlocked` 计数器，被外部审查用三个最小 SQLite 用例打穿：

| 反例 | 后果 |
| --- | --- |
| 同 epoch 写两次 | `>=` 接受第二次，值被覆盖 |
| 进程重启后代数从 1 开始 | 新结果被旧代数拒绝 |
| 删除后旧任务迟交 | 行已删 → `INSERT` 绕过 `WHERE` → 凭空复活 |

**最终方案**：
- 代数存进 SQLite `meta` 表：`ON CONFLICT DO UPDATE SET value = value + 1 RETURNING`；
- 严格 `>` 比较，同代重写被拒；
- 加 `mod_deletions` 墓碑表，`epoch <= 删除代数` 直接拒绝。

三个反例都有对应测试。

### 6.4 addonlist.txt 半写会污染整库

游戏正在写文件时读不全，若不处理会把**所有** `enabled` 冲成 `null`。

**规则**：文件不存在 / 解析异常 / 突然变空但库里有历史 → 本轮标记「不可信」，
**保留库中已有状态**，只记诊断。新包仍正常入库。
测试：`AddonListResilienceTests`。

### 6.5 `addonlist.txt` 不在 `addons` 下

它在 `left4dead2\` 根目录。第一版 `watch` 只监听 `addons`，**根本看不到它** ——
而这恰恰是 D 实验最关键的证据。现在单独监听数据根（不递归），只认 `addonlist.txt`。

### 6.6 写回只替换值那一段

`AddonListEditor` 不做序列化重建，而是记住每个值在行内的**列区间**，只替换这一段。
因此未知键、注释、键顺序、Tab 缩进、LF/CRLF、BOM、反斜杠转义全部原样保留。

**坑**：新增条目时提取「键值分隔符」会把值的左引号也含进去，写出 `""0""`。
修法是从 `ValueColumn` 往前摘时剥掉尾部引号。

**另一个坑**：新增条目的反斜杠要**跟随现有风格**。游戏自己写的是单反斜杠
（`workshop\123.vpk`），若按 KV1 规范转义成 `workshop\\123.vpk` 虽然解析等价，
但文件里新旧风格不一致。现在会扫描样例行决定是否转义。

### 6.7 导入落地：先放文件，再写配置

文件多出来不影响游戏（没登记的包不会加载），但配置指向不存在的文件会让游戏报错。
**宁可留孤儿文件，也不能留坏配置**。

三条硬规则：
- 已存在同内容 → 复用（不重写，mtime 也不动）
- 已存在不同内容 → **拒绝覆盖**，说明「请先手动处理」
- 载荷被篡改 → 大小或摘要不符即丢弃

### 6.8 单写入者用文件锁

`WriteLock` 分两个文件：`*.writer.lock` 承担互斥（`FileShare.None`），
`*.writer.owner` 存持有者描述（可被其它进程读到）。

**坑**：只用一个文件时，独占句柄会让别人**连持有者信息都读不到**，报错只能说「无法读取」。

### 6.9 联机分类不产出 `host`

判 `host` 需要「确认只在服务器执行且不附带客户端必需资产」，这要作者说明或双机实测。
单凭 `scripts/` 目录区分不了服务端逻辑与客户端也读的定义文件。
所以含 `scripts/` 的一律归 `review`，理由里写明为什么。

### 6.10 不做「猜」的地方（都是刻意的）

| 地方 | 做法 | 理由 |
| --- | --- | --- |
| 联机 `scope` | 全部先标 `review` | 没有作者声明/实测证据 |
| `host` 分类 | 不产出 | 见 6.9 |
| 加载顺序 | 不预测 | 需实测 `show_addon_load_order` |
| 包 `title` | 缺失时退化成工坊 ID | 补资料要 F03 查工坊元数据，没做 |
| 冲突「同内容」 | 只是目录层面判断 | CRC32 有碰撞可能 |
| 账号 `High` | 不产出 | 无会话内确认手段 |

### 6.11 UI 验证：不要用截图

WPF 用 DirectX 渲染，`PrintWindow` 抓出来是**空白**；`CopyFromScreen` 会截到被遮挡的其它窗口。

**正确做法**：用 **UI Automation 读控件文本**。WPF 的 UIA 树是完整的，能直接读到
`库内 91 项（…）`、`联机：全员 2 / 个人 69 / 待确认 13 · 冲突路径 22 条（涉及 15 个包）`。

### 6.12 计数口径要分开

- `EnabledMods`（addonlist 里启用的）≠ `AnalyzedMods`（成功读到目录的）—— 坏包会让两者不同。
- 「冲突路径 22 条」≠「涉及 15 个包」—— 前者是资源路径数，后者是包数。
- 「解析 91 个」要拆成 尝试 / 成功 / 失败 / 复用。

这些都被测试或代码注释固定住，不要合并回一个数字。

---

## 7. 未完成清单

按优先级排。

### 7.1 需要真实动作（阻塞项）

| 项 | 需要什么 | 工具是否就绪 |
| --- | --- | --- |
| **D 发现订阅** | 游戏关闭 + Steam 在线时订阅一张新图 | ✅ `probe dtrial --duration 300` |
| **R 游戏复用** | 启动一次 L4D2 并退出 | ✅ 基线已拍，`probe rtrial --phase after` |
| **真机写入验证** | 明确授权改 `addonlist.txt` | ✅ `probe apply --commit` + `--revert` |

### 7.2 需要第二台电脑

| 项 | 说明 |
| --- | --- |
| A11 双机同房 | 两人用不同外观进同一张图并完成换章 |

### 7.3 纯工程（无外部依赖）

| 项 | 说明 | 建议 |
| --- | --- | --- |
| 正文级 SHA-256 | 只在导出/对齐时做 | 中 |
| `content_log.txt` 下载行建模 | 目前只做了 `workshop_log.txt` | 中 |
| 版本协商 | 同工坊 ID 不同版本时「哪边更新」 | 中 |
| 依赖闭包 | 只校验引用与成环 | 中 |
| 启动入口（F12） | 「应用后启动 / 按当前配置启动」 | 中 |
| 方案持久化 | 现在是 JSON 文件，没有库表 | 低 |
| 单消费者写入队列 | 写锁解决「谁能写」，没解决「谁先写」 | 低 |
| 文件关联注册 | 双击 `.l4d2pack` 打开管理器 | 低 |
| 完整 UI | 导入页、方案页、详情面板 | 需先有真实房间结论 |
| 真实拆卷样本 | 本机 91 个包全是单文件 | 需找到带 `_dir.vpk` 的包 |

---

## 8. 需要人完成的三个动作（详细步骤）

这是 M0 验收的唯一缺口。命令都在仓库根目录执行。

### 动作一：开一次游戏 → R 结论

基线已于 **2026-11-25 03:30** 拍好（183 文件 / 91 条配置 / 日志偏移）。
若期间 Steam 动过 MOD，需重拍：`rtrial --phase before --game-root "<根>" --state docs\verification\rtrial-baseline.json`。

1. 启动 L4D2，进主菜单待 30 秒，退出
2. 跑：

```powershell
dotnet run --project .\tools\L4D2Mods.Probe -c Release -- rtrial --phase after --state docs\verification\rtrial-baseline.json
```

**判定含义**：

| 判定 | 含义 |
| --- | --- |
| `r-reused` | 文件零变化 + 日志无新订阅事件 → R 成立 |
| `r-content-changed` | 有新增或大小变化（可能是正常订阅/更新，不一定算失败） |
| `r-rewritten` | 只 mtime 变（可能重写同内容），建议用 `--verify` 比目录摘要 |
| `r-steam-download` | `content_log` 出现 550 下载行（多半是本体更新，需逐条确认） |

### 动作二：订阅一张新图 → D 结论

1. 确认 L4D2 **关闭**、Steam **已登录在线**
2. 起观测：

```powershell
dotnet run --project .\tools\L4D2Mods.Probe -c Release -- dtrial --game-root "C:\Program Files (x86)\Steam\steamapps\common\Left 4 Dead 2" --duration 300
```

3. 看到提示后去创意工坊订阅一张**之前没装过**的地图（不用告知 ID，盲测更干净）
4. 等窗口跑完

**判定含义**：

| 判定 | 含义 |
| --- | --- |
| `d-confirmed` | L1 变 + L3 落盘 → D 成立 |
| `d-list-only` | 订阅被记录但正文没下 |
| `d-file-only` | 有文件但日志无变化 → **不得据此判定 D 成立** |
| `d-not-observed` | 都没看到 |

### 动作三：真机写入往返（需明确授权）

会真的改 `addonlist.txt`，所以默认 `apply` 只预览，不加 `--commit` 绝不写。

```powershell
# 1) 预览
probe plan --game-root "<根>" --plan <方案.json>

# 2) 真写（需授权）
probe apply --game-root "<根>" --plan <方案.json> --commit

# 3) 回滚
probe apply --revert <上一步输出的 journal 路径>
```

临时库上这套已闭环（写入 + 回滚 + SHA-256 逐字节恢复），**真实安装没试过**。

---

## 9. 外部审查记录

用 ChatGPT（GPT-6.2 Astra 极高推理档）做了三轮审查，输入原文与处理记录都在仓库：

| 文件 | 内容 |
| --- | --- |
| `docs/handoff-gpt-review.md` | 第一轮发出的交接原文 |
| `docs/review-round1.md` | 第一轮意见（A–E 分档）与处理 |
| `docs/handoff-gpt-review-round2.md` | 第二轮发出的修改说明 |
| `docs/review-round2.md` | 第二轮意见（含三个 SQLite 反例）与处理 |

### 第一轮的关键意见（已全部处理）

- 指纹判定边界必须改（`!=` 而非 `>`）
- 订阅证据要分离（VPK 出现 / 游戏登记 / 账号订阅各自记录，删掉「必须自动追加 addonlist」）
- 账号 `High` 不可给
- 「稳定」措辞要说「暂未继续写入」而非「已完整」

### 第二轮的关键意见（已全部处理）

- **epoch 三个反例**（同代覆盖、重启重置、删除复活）→ 改成 SQLite 持久化 + 墓碑
- 摘要为空不能算「发现不一致」→ 拆出 `DigestBaselineEstablished`
- 47 ms 只支持「每轮全扫复核」，不支持「每个事件立即复核全库」
- 半写配置会污染整库 → 加可信度判定

### 仍未处理的审查意见

- `Workshop_log.txt` 观测点：**已实现**（`logfeed` / `dtrial`）
- 跨进程写策略：**已实现**（`WriteLock`），但「谁先写」没解决
- 正文级 SHA-256：未做

---

## 10. 接手建议

### 10.1 第一小时

1. 跑一遍 §1.3 的构建与测试，确认 172 个测试通过
2. `git commit` 一次（仓库还没有任何提交）
3. 跑 `probe doctor` 与 `probe status`，看清当前真实状态
4. 读 `docs/verification/SUMMARY.md`（总览）与本文件 §6（设计决策）

### 10.2 第二小时

5. 读 `docs/verification/T04-report.md` 与 `T07-report.md`，理解索引与打包两条主线
6. 读 `docs/review-round1.md` + `review-round2.md`，知道哪些坑已经被别人挑过
7. 跑 `probe conflicts` 与 `probe scopes`，看看真实数据长什么样

### 10.3 然后

**优先做 §8 的三个动作**，把 D/P/R 从 `not-tested` 变成有结论。
在此之前，不要继续堆功能 —— 会累积未验证的代码。

三条通道有结论之后，再按 §7.3 的顺序推进。

### 10.4 心态建议

这个项目里最值钱的不是代码量，而是**每个「不知道」都被明确标注了**：

- 没有作者声明 → `scope` 标 `review`，不猜 `all`
- 不能确认服务端/客户端 → 不产出 `host`
- 目录摘要不等于正文一致 → 注释里写明边界
- 单次实验成功 → `status` 主动提示「不足以声称稳定可用」

接手时请保持这个习惯。规格里反复强调的一句话是：
**「不能完成的就如实说明缺什么，不把它说成完成。」**
