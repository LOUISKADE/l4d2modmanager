# L4D2 安全屋 MOD 管理器 · 独立审查与演进升级交接文档（v3.1.0-audit-upgraded）

> 本文档面向外部独立审查员 / 架构师 / 后续接手工程师（或跨模型二次审计），提供自 `v3.0.0`（`d1ed4c7`）起执行的全仓独立审查、三阶段修复与四大目标能力升级的完整变更基线、核心安全与事务不变量、实机复测数据、**已知残余风险与对抗性审查清单**，以及一键回滚与隔离复现指南。

---

## 1. 仓库基线、提交脉络与一键回滚存档

### 1.1 基础信息

| 字段 | 值 |
| --- | --- |
| 仓库路径 | `<REPO_ROOT>`（`L4D2ModManager`） |
| 改造前基线 | `v3.0.0`（Commit `d1ed4c7`，备份分支 `backup/pre-audit-20261223`，标签 `checkpoint-pre-audit-20261223`） |
| 当前交付基线 | `master` @ **`v3.1.0`**（Phase 1–3 基线 `6bbe3a2` → Round 2 审查闭环 `19db2c9` → 实机验证与正式发版 `8d93716`） |
| 包版本号（`Directory.Build.props`） | **`3.1.0`**（已完成单文件 EXE、卸载器、便携 ZIP 与 Inno Setup 6 安装包四件套构建与校验） |
| 工具链与运行环境 | `.NET SDK 10.0.405` / `net10.0` & `net10.0-windows` (WPF + WinForms 托盘) / `win-x64` |
| 自动化测试基线 | **437 通过 / 0 失败 / 0 跳过**（`L4D2Mods.Tests` 376 + `L4D2Mods.Desktop.Tests` 61；Round 2 新增 12 项故障注入与 STA 回归测试） |
| 静态 UI 门禁 | `tools/verify-ui.ps1 -Stage Strict` → **PASS（0 违规）**（37 XAML、224 资源键、114 `MainViewModel` 命令） |
| 总体 Diff 规模 | Phase 1–3（`checkpoint..6bbe3a2`）47 文件 +5,846 / -298；Round 2 闭环见下方第 7 节 |
| 隔离与本机安全状态 | 审查与测试全程隔离；本机 `left4dead2\addonlist.txt` SHA-256 保持 `F46E230304F631F18D8E0C84683BC98A51051F994FAB3B2B94017CB68358EDC9` 100% 位级一致 |

### 1.2 分阶段原子提交脉络

| 顺序 | Commit | 标签 / 分支 | 变更范围 | 核心职责 |
| :---: | --- | --- | --- | --- |
| 0 | `d1ed4c7` | `v3.0.0` / `checkpoint-pre-audit-20261223` / `backup/pre-audit-20261223` | 基线 | 改动前原始干净存档点 |
| 1 | `3f0e55f` | — | 26 文件 (+1,384 / -189) | **Phase 1**：全部 P0/P1 安全、L4D2 领域准确性、配置写序与打包/退订/探针/卸载器缺陷修复 |
| 2 | `e240f4b` | — | 9 文件 (+514 / -52) | **Phase 2**：SQLite Schema v4 `mod_vpk_cache` 热缓存、消除 UI 线程同步 I/O、补丁按安装实例隔离与 P2 UI 修复 |
| 3 | `6bbe3a2` | `v3.1.0-audit-upgraded` | 24 文件 (+3,948 / -57) | **Phase 3**：四大原始目标核心新能力（NTFS 硬链接免热加载、VPK 合包加速、32 位内存健康度、一键智能冲突解决与顺序管理、联机包 Schema v2 / 短分享码 / Steam 合集导入 / 批量订阅 / 本地即玩）+ Desktop UI 接线 + 回归/集成测试 |

### 1.3 一键回滚命令

```powershell
# 完整回滚到本次审查与改动前的原始 v3.0.0 状态
git reset --hard checkpoint-pre-audit-20261223

# 仅保留 Phase 1+2（修复与性能优化），撤回 Phase 3 新功能
git reset --hard e240f4b

# 仅保留 Phase 1（P0/P1 缺陷修复）
git reset --hard 3f0e55f
```

---

## 2. 本轮新增与重点变更模块清单

### 2.1 新增源码与测试文件（5 个）

| 文件 | 行数 | 所属层 | 核心职责 |
| --- | ---: | --- | --- |
| `src/L4D2Mods.Infrastructure/Optimization/LocalStagingService.cs` | 632 | Infrastructure | **目标 1（免热加载）**：NTFS 硬链接代理（`addons\_lm_<id>.vpk`）、Win32 `GetFileInformationByHandle` 文件索引更新感知、原子切换/还原与清单持久化 |
| `src/L4D2Mods.Infrastructure/Optimization/VpkBundleService.cs` | 612 | Infrastructure | **目标 2（加速装载）**：安全外观/音效小包筛选（硬排除 `.bsp`/`.nav`/`missions/`/`scripts/`/`.nut`/`.cfg`）、按 `addonlist.txt` 优先级流式合包为 `_02_l4d2mods_bundle_*.vpk`（单卷上限 1.5 GiB）及一键拆包还原 |
| `src/L4D2Mods.Infrastructure/Diagnostics/MemoryBudgetAnalyzer.cs` | 166 | Infrastructure | **目标 2（防 OOM）**：基于内存已缓存的 VPK 目录明细零额外 I/O 评估 L4D2 32 位内存风险、超大 VTF 贴图（≥16 MB）、高模（≥15 MB）及坏包/占位包（<1 KB） |
| `src/L4D2Mods.Core/Packing/ShareCodeCodec.cs` | 185 | Core | **目标 4（短码分享）**：`L4D2M1:<Base64Url(GZip(JSON))>` 编解码器（含 128 KB 编码上限与 1 MB 解压上限防炸弹），支持工坊 ID + 加载顺序 + 结构化覆盖规则 |
| `tests/L4D2Mods.Tests/AuditFixesAndPhase3FeatureTests.cs` | 568 | Tests | 覆盖全部 P0/P1 修复、SQLite 零物理打开热缓存及四大目标新能力的 8 个端到端回归与功能测试 |

### 2.2 重点改造的既有模块（按领域分组）

#### Core 层（`src/L4D2Mods.Core`）
- `Mods/ModEffectAnalyzer.cs`：修正 `v_silenced_smg` / `w_smg_a` → MAC-10、`w_smg_uzi` → UZI；补充手电筒与倒地/安全屋音乐；放宽 `ExtractAddonInfoField` 支持 Valve 标准无引号 `addonDescription "..."`。
- `Packing/ModPackManifest.cs`：向后兼容新增 `ModPackOverrideRule`、`OverrideRules`、`LoadOrder`（支持 Schema v2）。

#### Infrastructure 层（`src/L4D2Mods.Infrastructure`）
- `Optimization/SafehousePluginService.cs`：
  - 新增 `WorldOnlyShaderParamRegex`（`$ssbump` / `$basetexture2` / `$blendmodulatetexture` / `$bumpmap2`）与 `StrictModelOnlyParamRegex`（`$halflambert` / `$lightwarptexture` / `$rimlight` / `$model`）；
  - 区分含 `.bsp` 地图包与纯模型/角色包，消除地图笔刷 `$phong` 误报；
  - 统一 BOM / UTF-16LE / UTF-16BE VMT 解码；按 `addonlist.txt` 优先级扫描防止低优先级坏材质反盖高优先级正常材质；
  - `InstallVmtFixMod` / `RemoveVmtFixMod` / `InstallCoopFastJoin` / `RemoveCoopFastJoin` 补齐 `WriteLock` 与「先落盘 VPK，后写 `addonlist.txt`（置顶插入）」写序；
  - `IsManagedPluginFileName` 扩展覆盖 `_02_l4d2mods_bundle_*.vpk`。
- `Diagnostics/CrashAnalyzer.cs`：
  - `ReadTailLines` 改从 EOF 逆向最多读 256 KB（避免全量流读 115 MB `console.log`）；
  - `ExtractKeyErrorLines` 去重折叠为 `(×N)`；
  - 新增 `BareMaterialPathRegex` 识别 `Material <path>` 并补全 `materials/<path>.vmt`；
  - `DiagnoseRootCause` 接收 `isAbnormalExit`，阻止正常退出时因裸 `"vertex"` 子串误报 `studiorender.dll`；
  - `TryQueryWindowsCrashEvent` 改用 `wevtutil /f:xml` + `ParseFaultingEventXml`，消除中文 Windows CP936 乱码与误抓时间戳问题。
- `Configuration/AddonListEditor.cs`：
  - `Compute(...)` 新增 `bool insertAtTop = false` 支持置顶插入托管补丁；
  - 新增 `ComputeReorder(AddonListDocument, IReadOnlyList<string>)` 保留注释/BOM/换行/缩进执行最小行重排。
- `Conflicts/ConflictGrouping.cs` & `Conflicts/ConflictOverrideService.cs`：
  - 新增 `ConflictGrouping.IsCoexistentVScriptHook`（`scripts/vscripts/*_addon.nut`），不再误标为 `BlockedLogic`；
  - 放宽 `VmtTextureRefRegex` 支持无引号参数 + `include` 递归（深度 ≤4）+ BOM/UTF-16 解码；
  - 新增 `ResolveManifestPathForInstallation` 按游戏安装哈希隔离规则清单（平滑兼容迁移旧全局清单）；
  - 新增 `ApplyOverridesBatch`（单锁单次 VPK 构建）与 `PromoteManagedPatchesToTop`；新建补丁条目置顶插入 `addonlist.txt`。
- `Vpk/VpkPatchWriter.cs` & `Vpk/ValvePakVpkReader.cs` & `Vpk/CachingVpkReader.cs`：
  - `VpkPatchWriter` 改 `ulong` 偏移并严格校验 `< uint.MaxValue`（防 4 GiB 回绕），新增 `WriteVpk1Streaming`（80 KB 流式缓冲）；
  - `ValvePakVpkReader` 修正目录摘要先转小写再排序、`TryReadText` 支持 UTF-16/UTF-8 BOM、`ParseAddonTitle` 支持无引号键名；
  - `CachingVpkReader` 支持 `SeedCachedDetails` / `TryGetCachedAddonInfo` / `TryGetNewlyCapturedDetails`。
- `Indexing/IndexStore.cs` & `Scanning/LibraryScanCoordinator.cs` & `Scanning/ModScanner.cs`：
  - `IndexStore` 升级至 **Schema v4**（平滑迁移 v1/v2/v3），新增 `mod_vpk_cache` 存 GZip 压缩 VPK 目录条目与 `addon_info_raw`；
  - `LibraryScanCoordinator` 热扫描自动预灌 `mod_vpk_cache`，透传 `addonInfoRaw` 给 `ModEffectAnalyzer`，零额外 I/O 产出 `MemoryBudgetReport`；
  - `ModScanner` 将多卷带 VPK 魔数的独立编号包（如 `campaign_001.vpk` + `campaign_002.vpk`）拆分为独立 `SingleFile`，并将未登记工坊条目的 `AddonListKey` 统一为反斜杠 `workshop\...`。
- `Packing/ModPackExporter.cs` & `ModPackInspector.cs` & `ModPackInstaller.cs` & `Prefetch/WorkshopPrefetcher.cs`：
  - `ModPackExporter` 强制跳过托管插件 VPK、将 `_lm_<id>.vpk` 透明还原导出为 `workshop:<id>`、按需输出 Schema v2（含 `OverrideRules` / `LoadOrder`）；
  - `ModPackInspector` 支持 Schema v1/v2、去重缓存共享载荷哈希与体积上限计费、提供 `verifyPayloadStreams` 开关；
  - `ModPackInstaller` `commit=true` 消除冗余二次全量解压（由 `ExtractAndHashStream` 边写边校验单成员上限 + 全局累计上限 + SHA-256）、归一化路径比对、新增 `installWorkshopAsLocalProxy`（落盘 `addons\_share_<id>.vpk`）；
  - `WorkshopPrefetcher` 修正为「先落盘 VPK、后写 `addonlist.txt`」并在失败时回滚 VPK，新增 `allowVersionMismatch` 与 `installAsLocalProxy`。
- `Steam/WorkshopMetadataClient.cs` & `Steam/SteamWorkshopUnsubscriber.cs` & `Environment/GameProbe.cs` & `Discovery/DiscoveryTrial.cs` & `Persistence/AppDataPaths.cs`：
  - 新增 `FetchCollectionAsync` 解析 Steam 合集 URL/ID；
  - `ISteamUgcClient` 新增 `SubscribeAndAwaitAsync` 及 `SubscribeBatchAsync`；退订时始终优先实时 `High` 置信 `liveSid64`；
  - `GameProbe` 读取 `MostRecent` 并对诊断日志中的 `SteamID64` 脱敏、不再打印原始 `PersonaName`；
  - `DiscoveryTrial` 修正 `LogOffsetStart`；`AppDataPaths` 对便携目录写探针增加 10 秒 TTL 缓存。

#### Desktop / Probe / Uninstaller 层
- `ViewModels/MainViewModel*.cs`：默认 `LaunchInDebugMode = false`；统一 `BuildGameLaunchUri()` + 启动参数持久化（`UiPreferencesStore`）；按安装目录切换 `ConflictOverrideService` 清单路径；热刷新默认 `VerifyDigests=false, MaxDegreeOfParallelism=Clamp(CPU/2,2,4)`；`RunGameMonitorLoopAsync` 进程/日志探查全部下沉 `Task.Run`；方案快照/对比/切方案排除托管插件 VPK；新增 15 个 Phase 3 命令；修复「前往冲突」定位与 `ConflictItemViewModel` 音效/图标子类标签。
- `Behaviors/ThumbnailLoader.cs`：新增 5 秒 TTL `StatCache`，首次遇到路径直接下沉后台队列做 `FileInfo`，实现 UI 线程零同步磁盘 stat。
- `Views/{Diagnostics,Conflicts,Library,Share}/*.xaml`：接入本地化代理插件、VPK 合包插件、启动参数与 32 位内存健康度卡片、一键智能解决冲突/置顶补丁、`addonlist.txt` 上移/下移/置顶、短分享码/Steam 合集导入/批量订阅/免订阅本地即玩选项，并将冲突配方条改为 `WrapPanel`。
- `tools/L4D2Mods.Probe/Program.cs`：只读 `query --game-root` 改用 `TryFindInstallationId` 消除只读命令写库。
- `src/L4D2Mods.Uninstaller/Program.cs`：补齐非管理员退出后延迟自删（详见第 5 节残余风险 #3）。
- `L4D2Mods.Desktop.csproj`：消除 `WFO0003`（保留 WinForms 以支持系统托盘 `NotifyIcon`）。

---

## 3. 核心安全与工程不变量（供外部审查员逐条核验）

1. **绝不修改原始 Steam 工坊 VPK 与游戏本体文件**：覆盖补丁（`_00_`）、VMT 修复（`_01_`）、合包加速（`_02_`）、硬链接代理（`_lm_`）、好友免订阅本地包（`_share_`）全部隔离在独立命名空间内，所有原工坊 VPK 只读。
2. **文件先落盘、配置后写入**：`SafehousePluginService.InstallVmtFixMod`、`WorkshopPrefetcher.DownloadAndInstallAsync`、`LocalStagingService.EnableAndSync`、`VpkBundleService.BuildBundles` 均先完成 VPK/链接原子就位与读回校验，再通过 `AddonListApplier` 写 `addonlist.txt`，任一步失败即回滚本轮新建/替换产物。
3. **只读模式零写入与多安装隔离**：`IndexStore.LoadVpkEntryCache` 在只读模式不触发任何 SQLite 写操作；`ConflictOverrideService.ResolveManifestPathForInstallation`、`LocalStagingService.ResolveManifestPath`、`VpkBundleService.ResolveManifestPath` 均按安装目录规范路径哈希隔离。
4. **不可信输入硬上限**：`ShareCodeCodec` 限制编码 ≤128 KB、解压 ≤1 MB；`VpkPatchWriter` 强制总数据区 `< uint.MaxValue`（4 GiB）；`ModPackInstaller` 在 `commit=true` 流式解压同时强制单成员上限 + 全局累计上限 + SHA-256 核验。
5. **WPF UI 严禁回归门禁**：`tools/verify-ui.ps1 -Stage Strict` 强制检验双主题 Token 同构、禁止 Emoji/杂项符号、禁止硬编码十六进制色值、禁止 `Effect`/`RepeatBehavior="Forever"`，并校验所有 `Window DataContext.*Command` 绑定均存在对应 `[RelayCommand]`。

---

## 4. 真实 96 MOD 库与本机实机复测结果

测试目标：本机真实 Left 4 Dead 2（Build `26770911`，96 MOD：95 工坊 + 1 本地补丁，总计 5,220.6 MB / 18,238 VPK 条目，含 1 个 33 字节无效文本占位 VPK `2751142098.vpk`），全部使用临时隔离 `L4D2MODS_DATA_DIR` 只读验证：

| 核验维度 | 改动前（`v3.0.0`） | 改动后（`v3.1.0-audit-upgraded`） |
| --- | --- | --- |
| 自动化测试 | 417 / 417 通过 | **425 / 425 通过**（+8 项回归与新功能端到端测试） |
| 严格 UI 门禁 | 37 XAML / 99 命令 / 0 违规 | **37 XAML / 114 命令 / 0 违规** |
| 热扫描 VPK 物理打开数 | 96 次（每次全量重开） | **0 次有效包打开**（仅 1 次跳过坏占位包；耗时 `133.8 ms → 90.4 ms`，`catalog.db` 含全库条目仅 560 KB） |
| `ExtractedDescription` 命中数 | 0 / 96 | **64 / 96** |
| VMT 修复扫描真库命中 | 25 项（含 **19 项地图 `3756711360.vpk` 误报**） | **6 项纯模型坏材质（0 地图误报）**，精准保留致 `console.log` 膨胀的 `all_lance_base.vmt` |
| `*_addon.nut` 链式脚本冲突 | 误标红色 `BlockedLogic`（影响 6 个 MOD） | 全部降级为 `IsBlockedLogic=False, IsBenign=True` |
| MAC-10 第一人称模型归类 | `null`（落入「其它资源」） | `消音冲锋枪 (MAC-10)` |
| 32 位内存健康度体检（只读） | 无 | `[HighRisk] 95 个启用包 · 5.05 GB（贴图 3153 MB，超大 VTF 42 张）` |
| 本地化代理 / 合包可优化空间（只读） | 无 | 识别 **94 个可硬链接本地化工坊包**、**77 个可合包小包（2,373.3 MB）** |
| 新版 Desktop 隔离启动冒烟 | 1.5–2.1s 显示，217.5 MB WS | **1.71s 显示，217.5 MB WS，退出码 0** |
| L4D2 实机启动行为观测 | — | 实证 Steam 启动 L4D2 后 1 秒即清空 `addonlist.txt` 中 94 条已启用 `workshop\*.vpk` 待主菜单 UGC 异步回写，而本地 `addons\*.vpk` 同步挂载不掉表——直接佐证目标 1 硬链接本地化方案的必要性 |

---

## 5. 已知残余风险与建议外部审查员重点攻防清单

以下风险已如实盘点，建议外部独立审查员优先沿此清单深挖：

1. **【高优先 · 实机验证缺口】`LocalStagingService` 真实 Steam/L4D2 联机闭环尚未真机写入实测**
   - 现状：已完成单元测试（硬链接、FileIndex 更新检测、导出还原 `workshop:<id>`、一键回退）与本机只读状态探测（94 项可代理），但**尚未**修改用户真实目录并启动真实 L4D2 观察：① 94 个 `_lm_*.vpk` 硬链接同时挂载后的主菜单加载耗时对比；② 启用硬链接后 Steam 后台自动更新 `addons\workshop\<id>.vpk` 时是否发生文件锁争用；③ 开启本地化后，用户如果在 MOD 列表直接禁用某个 `_lm_<id>.vpk`、随后又点「一键还原」，原 `workshop\<id>.vpk` 不会被错误重新启用（代码已做 `wasEnabled` 判别，但建议审查极端边界如先停用又重启用又删原文件）。
2. **【高优先 · 状态机交互】`VpkBundleService` 与 `LocalStagingService` / `ConflictOverrideService` / 用户单包开关的组合交互**
   - 现状：`VpkBundleService` 单元测试已覆盖合并/优先级/脚本排除/拆包复原，本机只读扫出 77 个候选包（2.37 GB），但**尚未**真机实测合包后的游戏内表现。
   - **重点审查点**：
     - 若用户先开 `LocalStagingService`（生成 `_lm_*.vpk`），再开 `VpkBundleService`（把 `_lm_*.vpk` 合并进 `_02_l4d2mods_bundle_*.vpk` 并停用 `_lm_*.vpk`），之后用户先关 `LocalStagingService` 再拆包，可能导致 `BundledSourceAddonKeys` 里记录的 `_lm_*.vpk` 已被删除而无法还原原 `workshop\<id>.vpk`！**建议**：在 `VpkBundleService` 与 `LocalStagingService` 之间建立显式互斥或联动拆包保护，或 `VpkBundleService` 还原时识别 `_lm_<id>.vpk` 回退恢复 `workshop\<id>.vpk`。
     - 若用户合包后在 MOD 列表单独修改某个已合入源包的开关，目前缺少「合包已过期，需重新合包或先拆包」的 UI 强提醒。
3. **【高优先 · 安全基线复核】`src/L4D2Mods.Uninstaller/Program.cs` 非管理员自清理引入 `cmd.exe`**
   - 现状：为修复普通用户卸载后 `%TEMP%\l4d2mods-selfclean-*.exe` 泄漏，在 `TryScheduleSelfDelete`（L494）中加入了 `cmd.exe /C ping 127.0.0.1 -n 3 > nul & del /f /q "{safePath}"`。
   - **重点审查点**：v2.0.0 安全基线曾刻意追求「零 `cmd.exe` 字符串拼接」。若极端情况下 Windows 用户名（影响 `%TEMP%`）包含 `&`、`|`、`^`、`%` 等 cmd 元字符，该命令行存在注入/解析异常风险。建议审查员评估：① 严格校验 `helperPath` 位于 `Path.GetTempPath()` 且仅含安全字符集（否则退回 `MoveFileEx`）；或 ② 改用 PowerShell `-EncodedCommand` / 直接调用带延迟的辅助进程参数，恢复零 `cmd.exe` 不变量。
4. **【中优先 · 内存与重复代码】`ConflictOverrideService.ApplyOverridesBatch` 内存驻留与代码收敛**
   - 现状：`ApplyOverridesBatch` 复用了 `ExtractMergedFiles`（把补丁所有条目载入 `Dictionary<string, byte[]>`），尚未切换为流式 `VpkPatchWriter.WriteVpk1Streaming`；若玩家一键混搭数百 MB 的高清角色模型集合，峰值内存会短暂抬高。同时 `ApplyOverridesBatch` 与单条 `ApplyOverrideInternal` 存在较高逻辑重合，建议重构共用内部核心管线。
   - 另：当两条覆盖规则恰好依赖同一个共享贴图 `.vtf` 时，目前按 `CreatedUtc` 后写覆盖前写，建议补充显式 `warnings` 提示。
5. **【中优先 · 事务边界】`ModPackInstaller` `verifyPayloadStreams: !commit` 失败回滚审计**
   - 现状：为消除 4 GB 联机包导入 3 倍解压 I/O（12 GB），`ModPackInstaller.Install(..., commit: true)` 在前置 `Inspect` 跳过内层流解压，改由 `ExtractAndHashStream` 边写临时文件边验证单成员上限、全局累计上限与 SHA-256。
   - **重点审查点**：请核验多条目 `.l4d2pack` 中「前 3 个条目成功落盘，第 4 个条目 SHA-256 损坏或触发全局累计上限」时，部分落地策略与 `addonlist.txt` 的一致性是否仍严格符合既定部分成功语义（不污染已存在文件、不登记失败条目）。
6. **【中优先 · 测试与打包收尾】Desktop 新增命令 STA 测试 & v3.1.0 正式发布产物**
   - 新增 15 个 `MainViewModel` 命令目前通过编译、严格 UI 门禁与隔离启动冒烟验证，尚未在 `L4D2Mods.Desktop.Tests` 中补充覆盖这些新命令的 ViewModel 单元测试（特别是 `AutoResolveSafeConflictsAsync`、`ImportFromShareCodeOrCollectionAsync`、`ApplyImportedV2OrderAndOverrides`、`MoveSelectedModUp/Down/ToTop`）。
   - `tests/L4D2Mods.Tests` 中仍有约 144 条存量 `xUnit1051` 警告（未传 `TestContext.Current.CancellationToken`）。
   - 尚未更新 `Directory.Build.props` 版本号至 `3.1.0` 或重新构建 `Uninstall.exe` / 单文件 `L4D2Mods.Desktop.exe` / 便携 ZIP / Inno Setup 安装包。

---

## 6. 外部独立审查复现命令集

```powershell
Set-Location 'C:\Users\zczhl_fkjsogo\Documents\deepseek-harness\default-workspace\L4D2ModManager'

# 1. 查看完整变更统计与逐提交 Diff
git log checkpoint-pre-audit-20261223..HEAD --oneline --stat
git diff checkpoint-pre-audit-20261223..HEAD -- src/ tools/

# 2. 严格 UI 静态门禁（必须 0 违规）
pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict

# 3. Release 构建与全量 437 项自动化测试
dotnet build L4D2Mods.sln -c Release --verbosity minimal
dotnet test L4D2Mods.sln -c Release --no-build

# 4. 隔离启动桌面端（绝不触碰真实 %LocalAppData%\L4D2ModManager）
$iso = Join-Path $env:TEMP "l4d2mods-review-$(Get-Random)"
New-Item -ItemType Directory -Path $iso -Force | Out-Null
$env:L4D2MODS_DATA_DIR = $iso
Start-Process 'src\L4D2Mods.Desktop\bin\Release\net10.0-windows\win-x64\L4D2Mods.Desktop.exe'
```

---

## 7. Round 2 外部独立审查闭环记录（回应 `INDEPENDENT-REVIEW-v3.1.0-external.md`）

针对外部独立审查报告指出的 **7 项缺陷（R-01 ~ R-07）** 与 **第 4 节残余核验项（#3 / #5 / #6）**，已全部完成代码修复与自动化回归验证，核销对照如下：

| 审查编号 | 严重度 | 修复摘要与关键源码位置 | 对应回归测试 | 状态 |
| --- | :---: | --- | --- | :---: |
| **R-01** | 高 | `VpkBundleService.BuildBundlesInternal` 与 `LocalStagingService.EnableAndSyncInternal` 在提交 `addonlist.txt` 前预检清单路径非目录并预写暂存文件；提交后保存 `appliedJournalPath`，`SaveManifest` 抛错时先通过 `AddonListApplier.Revert` 字节级回滚 `addonlist.txt`，再删除本轮新建产物并还原被覆盖旧代理 | `AuditFixesAndPhase3FeatureTests.R01_VpkBundle_and_LocalStaging_rollback_addonlist_and_files_when_manifest_write_fails`（涵盖目录占位 + 首次与更新阶段 `Apply` 后故障注入） | 已闭环 |
| **R-02** | 高 | `VpkBundleService.AnalyzeEligibleCandidates` 明确跳过 `_lm_<id>.vpk` 并将其资源路径计入未合包占用图；`RemoveBundlesCore` 补齐旧版清单 `_lm_` 回退恢复 `workshop\<id>.vpk`；`ModScanner.Inspect` 为 `_lm_<id>.vpk` 挂载 `WorkshopId`（保持独立 `StableKey` 防碰撞）；`MainViewModel.Workshop.cs` 改 `HashSet` 防重复键异常；`ProfileStateResolver` 与 `MainViewModel.Profiles.cs` 统一 `_lm_` 与 `workshop\` 身份映射（避免双开与关代理后静默停用） | `AuditFixesAndPhase3FeatureTests.R02_LocalStaging_and_VpkBundle_all_ordering_combinations_and_profile_identity_preserve_all_mods`（覆盖 5 种开关顺序、旧清单兜底与方案身份解析） | 已闭环 |
| **R-03** | 高 | `VpkBundleService.AnalyzeEligibleCandidates` 先收集所有未合包启用 VPK（脚本/地图/大包/分卷/`_lm_` 代理）的非元数据路径占用图，再通过不动点闭包排除所有与未合包集合直接或传递共享路径的候选包，保证合包集合与未合包集合路径严格不相交、相对优先级 100% 守恒 | `AuditFixesAndPhase3FeatureTests.R03_VpkBundle_preserves_priority_by_excluding_candidates_overlapping_unbundled_mods`（验证 A/B/C 传递碰撞排除与原始顺序不变） | 已闭环 |
| **R-04** | 高 | `ConflictOverrideService.ExtractMergedFiles` 与 `ApplyOverridesBatch` 改为逐规则提取字节并在合并前按规范化路径做字节级比对：相同字节安全去重，不同字节共享依赖直接跳过冲突组并显式返回错误/警告（单条与批量均绝不返回 `Success=True, Warnings=0` 的混合补丁）；`MainViewModel.Conflicts.cs` 在重扫后显式弹出告警 Toast 并记入 `DiagnosticLogs` | `AuditFixesAndPhase3FeatureTests.R04_ConflictOverride_rejects_differing_shared_dependency_and_deduplicates_identical_bytes`（覆盖纯冲突拒绝、混合批次部分跳过+告警、逐条拦截、同字节去重） | 已闭环 |
| **R-05** | 中 | `SafehousePluginService.ScanBrokenModelVmts` 引入 `hasModelContext`（存在 `.mdl` 或 `materials/models/`），无模型上下文的非地图独立世界材质重贴图包不再因 `$phong` 被误判为坏模型材质 | `AuditFixesAndPhase3FeatureTests.R05_VmtFix_skips_standalone_non_map_world_retexture_pack_with_phong` | 已闭环 |
| **R-06** | 中 | `MainViewModel.Share.cs`：① `ApplyImportedV2OrderAndOverrides` 改为返回结构化 `ShareV2ApplyOutcome`，绝不吞异常/失败，在重扫后把错误/告警显式呈现到 Toast 与 `DiagnosticLogs`；② `CanCommitImport` 与按钮文案纳入纯 v2 顺序/混搭规则更新；③ 本地代理导入模式下 `ResolveOverrideWinnerVpk` 优先选用 `_share_` 代理并校验 SHA-256；④ 构造器支持注入 `workDirectory` 实现测试全隔离 | `Phase3ExternalReviewRegressionTests`（3 项 R-06 STA 回归：`R06_v2_only_order_and_override_update...`、`R06_v2_override_failure_is_not_swallowed...`、`R06_local_proxy_mode_prefers_share_proxy_vpk...`） | 已闭环 |
| **R-07** | 低–中 | `ShareCodeCodec` 抽出 `ValidatePayload` 与 `IsSafeRelativeVpkEntryPath`，编码端与解码端共享完全对称的保守上限（名称 ≤120、ID ≤500、顺序 ≤500、规则 ≤200、单规则路径 ≤64、总路径 ≤2048、路径 ≤260、编码 ≤128 KB、解压 ≤1 MB）并违规整包拒绝；`ModPackInspector.ValidateV2Extensions` 对 v2 `loadOrder` 与 `overrideRules` 实施同等结构、引用与路径安全校验 | `AuditFixesAndPhase3FeatureTests.R07_ShareCodeCodec_and_ModPackInspector_enforce_symmetric_limits_and_v2_validation` | 已闭环 |
| **§4 #3** | 安全基线 | `src/L4D2Mods.Uninstaller/Program.cs` 移除 `cmd.exe`，改由 `%TEMP%\l4d2mods-selfclean-*.exe` 强位置校验 + 静态常量 PowerShell `-EncodedCommand`（路径与 PID 仅经 `L4D2MODS_CLEANUP_EXE` / `L4D2MODS_CLEANUP_PID` 环境变量传递，零命令行字符串拼接），保留 `MoveFileEx` 兜底 | `UninstallerSafetyTests`（4/4 通过，含特殊字符路径自删与源码零 `cmd.exe` 断言） | 已闭环 |
| **§4 #5** | 事务验证 | 补充 4 成员 `.l4d2pack` 在第 4 项载荷篡改 SHA-256 与超出 `maxBytes` 上限两条故障注入回归，字节级验证前 3 项完全回滚与 `addonlist.txt` 不变 | `AuditFixesAndPhase3FeatureTests.Section4_5_ModPackInstaller_4item_fault_injection_rolls_back_all_files_on_item4_tampered_sha_or_maxBytes` | 已闭环 |
| **§4 #6** | 测试覆盖 | 新增 `tests/L4D2Mods.Desktop.Tests/Phase3ExternalReviewRegressionTests.cs`，通过真实 WPF STA 线程 + `DispatcherFrame` 覆盖 R-06、`AutoResolveSafeConflictsCommand`、`MoveSelectedModToTopCommand`、`CopyShareCodeCommand` 与 `BuildGameLaunchUri` | `Phase3ExternalReviewRegressionTests`（4/4 STA 通过） | 已闭环 |

### 8. 真实 L4D2 实机闭环实测与 v3.1.0 正式发布成品

在完整自动校验备份（`addonlist.txt`、`listenserver.cfg`、原 `console.log`、`_00_l4d2mods_override.vpk` 及 95 个工坊 VPK 大小与时间戳清单）与隔离工作目录下，对本机真实 **Left 4 Dead 2（Build `26770911`、96 MOD / 5.05 GB）** 执行了三轮同参数（`-steam -novid -windowed -w 1280 -h 720 -condebug -conclearlog`，每轮观测 32 秒）实机启动闭环测试，测试结束后由脚本自动执行一键还原与字节级校验：

#### 8.1 三轮实机对照数据

| 轮次 | 启动前启用结构 | 启动后 `t=3s..32s` `addonlist.txt` 状态 | 主菜单 32s 内 MOD 挂载实测 | 窗口就绪 / 峰值 WS / 峰值 Virt | 异常与还原验证 |
| --- | --- | --- | --- | --- | --- |
| **Run A（基线：标准工坊模式）** | 94 个 `workshop\*.vpk` + 1 个 `_00_` 补丁 | `t=3s` 起 L4D2 将 **94 个工坊条目全部清空**（`Total=96→2, WsOn=94→0`），退出后仍为 `WsOn=0` | `console.log` 仅 46 行，32 秒内 **0 个工坊 MOD 生效**（全部卡在主菜单异步 UGC 热加载） | `1.08s` / `260.4 MB` / `1141.2 MB` | 无崩溃 |
| **Run B（目标 1：`LocalStagingService` NTFS 硬链接）** | `EnableAndSync` 耗时 `289.9 ms` 建立 **94 个 NTFS 硬链接**（0 复制、磁盘净增量仅 `0.21 MB`） | `t=1s..32s` 及退出后 **94 个 `_lm_*.vpk` 全部稳态保留**（`LmOn=94`，零掉表） | `console.log` 210 行，**`t=3–5s` 引擎启动瞬间同步挂载全部本地代理 MOD**（自定义战役任务、HUD 与粒子均已即时加载，彻底消除主菜单热加载转圈） | `1.04s` / `264.5 MB` / `1141.8 MB` | 退出后 `InspectStatus` 报 `Staged=94, OutOfSync=0`（无 Steam 锁冲突）；`DisableAndRestore` 还原 **94/94**；实机顺带捕获 33B 损坏占位包 `2751142098.vpk` 触发 `Can't load malformed vpk`，已在 `8d93716` 为 `LocalStagingService` 补齐 4 字节 VPK 魔数校验跳过坏包 |
| **Run C（目标 2：`VpkBundleService` + VMT 修复）** | 先插 `_01_l4d2mods_vmt_fix.vpk`（修 6 个坏模型 VMT），再经 R-03 过滤安全合包 **75 个小包 → 2 个大包（2,302.0 MB，1,764 条目，耗时 `3.92s`）**，自动保留 2 个与未合包 MOD 共享路径的小包护航优先级 | `t=3s..32s` 及退出后 **2 个合包 + 1 个 VMT 修复包稳态保留**（`BundleOn=2, VmtOn=1`）；仅剩未合包的 19 个工坊条目走原 Steam UGC | `console.log` 183 行，**75 个合包 MOD 资源与 VMT 修复补丁在 `t=3–5s` 同步直载**，**0 VPK 读错、0 着色器报错** | `1.03s` / `258.4 MB` / `1141.0 MB` | `RemoveVmtFixMod` + `RemoveBundles` 完整还原 **75/75** |

#### 8.2 实机测后字节级还原核验

- `left4dead2\addonlist.txt` SHA-256 = `F46E230304F631F18D8E0C84683BC98A51051F994FAB3B2B94017CB68358EDC9`（与测前备份 **True / 100% 字节一致**）
- `left4dead2\cfg\listenserver.cfg` SHA-256 = `255C16905FDEF6E789E532EA14826E0F8203A721335D17981D6AA3D2068AB6C3`（**True**）
- `left4dead2\addons\_00_l4d2mods_override.vpk` SHA-256 = `84F2C97F6584E47DC0B4B568D50EA1016D71E4BE86AF2CEC9D733C42F94F0C2A`（**True**）
- `left4dead2\addons\` 根目录文件：`[_00_l4d2mods_override.vpk, readme.txt]`（0 残留文件）
- `left4dead2\addons\workshop\*.vpk` 全部 **95 个文件**大小与修改时间差异数：**0**；原 115 MB `console.log` 完整恢复。

#### 8.3 `v3.1.0` 正式发布成品清单（`artifacts\release\v3.1.0\`）

基于提交 `8d937162e783c8e4086f961867f5c810d50a0bac` 构建（内含 `steam_api64.dll`，全部 3 个 EXE 均验证 `FileVersion = 3.1.0.0`、`ProductVersion = 3.1.0+8d937162e783c8e4086f961867f5c810d50a0bac`；成品单文件桌面端在隔离目录启动冒烟 **PASS：`WindowReady=2.92s, WS=253.9 MB, ExitCode=0`**）：

| 文件名 | 大小（字节） | SHA-256 |
| --- | ---: | --- |
| `L4D2ModManager-Setup-v3.1.0-win-x64.exe` | 67,465,522 | `26c4bdf2510bf20cfed51f48a987042d876d9ea0264c7c4a86d293e7041b626a` |
| `L4D2ModManager-Portable-v3.1.0-win-x64.zip` | 66,956,381 | `d6a0ab8cdd2ffdc29cf2ff9779453e3cebd47a5c86c22bbfdd54d66b2e67e6a7` |
| `L4D2Mods.Desktop.exe` | 72,424,995 | `61f716d939d65bf3230ec3e69897d64d058045c7e8936aa4776130b1fb96dfbb` |
| `Uninstall.exe` | 129,024 | `447d66d53acf2535fdc420fd6b357059933227de0846ce928e39e897e2a87497` |
| `SHA256SUMS.txt` | 386 | — |

> 说明：本次实机闭环已证实目标 1（硬链接免热加载与防掉表）和目标 2（75→2 优先级守恒合包同步挂载）；若需长期压测「开启硬链接后 Steam 后台推送某工坊 MOD 热更新」的并发行为，管理器已内置 Win32 FileIndex 变更检测与一键同步，建议发布后结合真实工坊更新持续观察。
