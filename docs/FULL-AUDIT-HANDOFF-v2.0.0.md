# L4D2 安全屋 MOD 管理器 · 全量工程审查交接文档（v2.0.0）

> 本文档面向外部架构师 / 代码审查员（如 GPT）提供完整项目全景、核心安全不变量、模块清单、已知残余风险与隔离复测边界，可直接用于全仓代码审查与深度优化。

---

## 1. 仓库与交付基线

| 字段 | 值 |
| --- | --- |
| 仓库路径 | `<REPO_ROOT>` |
| 审查基线版本 | **`v2.0.0`**（`FileVersion=2.0.0.0`） |
| 基线 Commit | `b6e2a9bf00719f713ed14fb77891b10208295181`（短哈希 `b6e2a9b`） |
| 仓库状态 | `master` 分支干净（所有源码/测试/锁文件已提交） |
| 运行时与工具链 | `.NET SDK 10.0.404` / `net10.0-windows` (WPF + WinForms) / x64 / Inno Setup `6.7.3` |
| 自动化测试基线 | **255 通过 / 0 失败 / 0 跳过**（`dotnet restore --locked-mode` + `dotnet test --no-restore`） |
| 产品定位与硬约束 | **零 AI 运行时**（纯本地确定性逻辑）、**零 VAC 风险**（不注入游戏进程、不改原版或 Steam 原 VPK、只读官方 VPK 与合法配置文件）、**独立免依赖单文件分发** |

### v2.0.0 四件同源发布成品（`artifacts\release\v2.0.0\`）

| 产物 | 大小（字节） | SHA-256 |
| --- | ---: | --- |
| `L4D2Mods.Desktop.exe` | 72,007,497 | `792a6358daa0e24fff317622c1879798293bfe4414f6d69b2a804e67b8a6f6b0` |
| `Uninstall.exe` | 89,088 | `e4f78d49ac8e9e4f36e2250dcd9e775c43f9e263fc4c460bfe601eab43099f47` |
| `L4D2ModManager-Portable-v2.0.0-win-x64.zip` | 66,502,758 | `3bcb5587000bd2e242dbd45ecec5da726aef487be3a941309efcbb48773d15cb` |
| `L4D2ModManager-Setup-v2.0.0-win-x64.exe` | 66,998,758 | `50558c238f5c082ad999f9f12f7766a28b84a09a59d34466cd040be2e5aa605f` |

---

## 2. 解决方案拓扑与完整模块清单

### 2.1 NuGet 依赖（`Directory.Packages.props` 中央版本管理）
- `ValvePak 7.2.0.221` — 解析 VPK1/VPK2 目录与条目
- `ValveKeyValue 0.80.0.542` — 解析 Steam VDF/ACF
- `Microsoft.Data.Sqlite 10.0.15` — 本地增量索引库 `catalog.db`
- `CommunityToolkit.Mvvm 8.4.2` — WPF MVVM 命令与可观察属性
- `Steamworks.NET 2024.8.0` — 仅用于云端创意工坊退订确认（配内嵌 Valve 签名 `steam_api64.dll` v08.97.99.70）
- 测试：`Microsoft.NET.Test.Sdk 18.12.0`、`xunit.v3 4.0.3`、`xunit.runner.visualstudio 4.0.1`

### 2.2 源码结构与精确文件清点

#### `src/L4D2Mods.Core`（纯领域模型与零外部 IO 算法，Target: `net10.0`）
- `Collections/ObservableCollectionSync.cs` (49 行) — 原地 Diff 同步（Remove/Move/Insert），保持选中项不丢失
- `Environment/AccountScope.cs` (26 行) — 账号置信度（`Unknown`/`Low`/`Medium`/`High`）
- `Environment/GameInstallation.cs` (65 行) — L4D2 安装目录、addons/workshop/addonlist 路径模型
- `Indexing/CachedMod.cs` (81 行) — SQLite 缓存条目模型
- `Mods/ModEffectAnalyzer.cs` (428 行) — 纯确定性 VPK 资源效果标注（最长词元 + 字母边界匹配，避免 `propanetank`/`switch`/`mechanical` 误标）
- `Mods/ModEntry.cs` (99 行) — MOD 领域条目、分卷成员与状态模型
- `Packing/ModPackManifest.cs` (79 行) — 联机分享清单 `.l4d2mods.json` / `.l4d2pack` 协议结构
- `Vpk/IVpkReader.cs` (34 行) — VPK 目录抽象接口（含 `TotalLength` 与 `PreloadHash`）

#### `src/L4D2Mods.Infrastructure`（本地引擎、存储、打包、Steam 与事务层，Target: `net10.0-windows`）
- **配置读写与事务**：
  - `Configuration/AddonListReader.cs` (262 行) — 结构校验（根节点/花括号/引号闭合）+ 严格 UTF-8 探测（非 UTF-8 标记 `Problem` 拒绝写回）
  - `Configuration/AddonListEditor.cs` (290 行) — 保留原格式/BOM/CRLF/注释的最小差异编辑
  - `Configuration/AddonListMerger.cs` (132 行) — 局部意图与磁盘当前态合并
  - `Operations/AddonListApplier.cs` (643 行) — 跨进程 `WriteLock` + 快照 + Journal + 写后读回校验 + 防覆盖外部编辑回滚 + `Revert`（含 `config-written`/`staged`）
- **扫描、VPK 与索引**：
  - `Scanning/ModScanner.cs` (445 行) — `DiscoverDetailed` 来源完整性标志、`*_NNN.vpk` 魔数判定、分卷缺失检测、拆卷工坊 ID 解析
  - `Vpk/ValvePakVpkReader.cs` (196 行) — ValvePak 封装（含 `PreloadHash` 与目录摘要）
  - `Vpk/CachingVpkReader.cs` (45 行) — 单轮扫描共享 VPK 目录缓存（不缓存失败）
  - `Vpk/VpkPatchWriter.cs` (148 行) — 纯手工生成标准 VPK v1 补丁包
  - `Indexing/IndexStore.cs` (597 行) — SQLite WAL 存储 + `epoch >= mods.epoch` 单调条件写
  - `Indexing/IncrementalIndexer.cs` (243 行) — 增量索引 + 目录摘要复核 + 瞬时缺源防误删墓碑
  - `Indexing/WriteLock.cs` (114 行) — 文件锁 + Owner 信息记录
  - `Watching/AddonWatcher.cs` (655 行) — 文件系统稳定性监听引擎（目前主要由 CLI 探针与测试使用）
- **冲突、联机与插件**：
  - `Conflicts/ConflictAnalyzer.cs` (231 行) — 资源冲突检测（含 preload 摘要与元数据折叠）
  - `Conflicts/ConflictOverrideService.cs` (602 行) — 三档无损覆盖补丁引擎（`SafeCosmetic`/`ModelCaution`/`BlockedLogic`），自动解析 `.vmt` 贴图依赖与 `.mdl` 配套文件，输出 `addons\_00_l4d2mods_override.vpk`
  - `Lobby/LobbyClassifier.cs` (261 行) — 联机角色判定（仅 `maps/*.bsp` 与 `missions/` 判 `all`，`.nav` 归 `review`）
  - `Optimization/SafehousePluginService.cs` (516 行) — 一键插拔 VMT 修复补丁 + “联机秒进”两文件（`autoexec.cfg`/`listenserver.cfg`）原子快照/校验/回滚与 `PartiallyInstalled` 状态识别
- **打包分享与预下载**：
  - `Packing/ModPackExporter.cs` (285 行) — 流式 SHA-256 打包（`ReferenceEqualityComparer` 防串包；8 GiB 上限；显式勾选导出强制 `Enabled=true`）
  - `Packing/ModPackInspector.cs` (572 行) — 安全与结构校验（16 MB 清单上限、8 GiB 总上限、0 字节载荷拒绝、`WorkshopId` 十进制校验、输出 `PackFileSha256`）
  - `Packing/ModPackImporter.cs` (426 行) — 跨来源 SHA-256 去重规划、`PlannedConfigChanges`、`HasEffectiveChanges`、本地算哈希失败判 `Blocked`
  - `Packing/ModPackInstaller.cs` (397 行) — 复验 `expectedPackSha256`、部分落地与 `UnresolvedCount`、配置失败回滚本轮新建文件
  - `Prefetch/WorkshopPrefetcher.cs` (385 行) — 官方 CDN 强制 HTTPS + 手动逐跳重定向域名白名单校验 + 临时文件 SHA-256/字节核验 + `VersionMismatch`/`VersionUnverified`
  - `Prefetch/PrefetchInspector.cs` (165 行) — 预下载可用性探查
- **持久化与方案**：
  - `Persistence/AppDataPaths.cs` (290 行) — 三级目录优先级（`L4D2MODS_DATA_DIR` → `Environment.ProcessPath` 同级 `portable_data` + 可写性探针 → `LOCALAPPDATA\L4D2ModManager`）+ 原子写与 5 份滚动备份 + `LoadJsonWithBackupFallback<T>` 多代校验恢复链
  - `Profiles/ProfileStore.cs` (112 行) — 方案本地存储 + 跨进程 `WriteLock` + 多代备份恢复
  - `Profiles/ProfileStateResolver.cs` (58 行) — 完整方案快照解析（方案外新装 MOD 默认关闭）
  - `Profiles/WorkspaceStateStore.cs` (85 行) — 未提交草稿与已忽略冲突持久化
- **Steam 与崩溃诊断**：
  - `Environment/GameProbe.cs` (316 行) — Steam / L4D2 安装自动发现与手工路径验证
  - `Steam/SteamLocator.cs` (224 行) — 注册表与 `libraryfolders.vdf` 解析
  - `Steam/SteamSubscriptionReader.cs` (154 行) — 读取 `550_subscriptions.vdf`（含 `ReadForExactAccount` 严禁跨账号回退）
  - `Steam/SteamWorkshopUnsubscriber.cs` (464 行) — 三阶段确认门控退订器（云端 OK + 内存态清零 + 精确账号 VDF 清除 + `addonlist.txt` 停用 + 规范十进制 ID）
  - `Steam/WorkshopMetadataClient.cs` (229 行) — Steam Web API 批量元数据拉取（25 秒超时、优雅捕获 `OperationCanceledException`）
  - `Steam/WorkshopLogReader.cs` (329 行) — Steam 工坊日志观测
  - `Diagnostics/CrashAnalyzer.cs` (514 行) — PCL2 风格崩溃诊断（`ConsoleCheckpoint` 排除旧日志、精确提取 `Exception code:`、兼容 `\` 与 `/` 资源路径）
  - `Discovery/DiscoveryTrial.cs` (208 行)、`Startup/StartupTrial.cs` (314 行)、`Verification/StatusReporter.cs` (280 行)

#### `src/L4D2Mods.Desktop`（WPF 桌面主程序，单文件自包含发布）
- `MainWindow.xaml` (1,915 行) — 5 个主页面（首页方案墙 / 附加内容 / 冲突聚焦对比台 / 联机分享 / 选项与诊断）+ 3 个模态遮罩层（方案构建器 / 覆盖补丁风险确认 / 崩溃诊断报告）
- `MainWindow.xaml.cs` (301 行) — 窗口自适应工作区、模态焦点捕获与恢复、Esc/快捷键拦截、关窗取消预下载
- `Themes/SafehouseTheme.xaml` (653 行) — 暗黑安全屋主题配色、控件模板与键盘焦点环
- `ViewModels/MainViewModel.cs` (2,592 行) — 全量业务编排与命令入口
- `ViewModels/ConflictItemViewModel.cs` (326 行)、`ViewModels/ModItemViewModel.cs` (210 行)
- `Converters/UiConverters.cs` (170 行) — 512 条 FIFO 缩略图缓存（长度/mtime 失效）、双向 `EqualsToBoolConverter` 等

#### `src/L4D2Mods.Uninstaller`（独立轻量卸载器，.NET Framework 4.8 WinForms/CLI，约 89 KB）
- `Program.cs` (740 行) — 严格白名单（仅 `L4D2Mods.Desktop.exe` 与自身）、零 `cmd.exe` 的 UTF-8 字面 `--self-clean` 辅助自清理、非递归 `Directory.Delete(dir, false)`、系统 `AppId`/`InstallLocation`/`UninstallString`/`DisplayName`/PE 五重核验 Inno Setup 委托、实例对齐的数据目录清理（默认保留用户数据）
- `build-uninstaller.ps1` (42 行) — 调用 `csc.exe` 编译并注入与主程序一致的版本与提交号

#### `tools/L4D2Mods.Probe` (1,895 行) & `installer/L4D2ModManager.iss` (55 行)
- CLI 诊断探针与 Inno Setup 6 单载荷打包脚本（从主程序 PE 读取版本号与提交号）

---

## 3. 版本演进脉络（v1.0.1 → v2.0.0）

| 版本 | 提交 | 核心改动 |
| --- | --- | --- |
| `v1.0.1` | `4896c99` | 单文件自包含发布、三阶段退订原型、跨源去重、联机向导 |
| `v1.0.2` | `e642ec7` | 修复 6 项独立审查缺陷（退订三重确认门禁、两文件 CFG 原子回滚、16 MB 清单校验顺序、预下载摘要/启停遵守、全复用零复制应用、单载荷版本统一） |
| `v1.0.3` | `fecc1b5`/`42b7c9f` | 新增严格白名单独立 `Uninstall.exe`，杜绝带走同目录无关文件 |
| `v1.0.4` | `a231949` | 冲突对比台支持 3+ MOD 3 列同屏、动态数量/类别文案、单卡混搭停用/恢复、忽略持久化；新增 `WorkspaceStateStore` 与 5 份滚动备份 |
| `v1.0.5` | `7d1867a` | 修复三方冲突按资源类别拆分（模型/音效互不误盖）、非空截断 JSON 多代校验恢复、单文件 `Environment.ProcessPath` 识别 `portable_data`、卸载器去 `cmd.exe` 字面自清理与注册表强核验 |
| `v1.0.6` | `0d2bb29` | 补齐覆盖补丁 `catch` 异常反馈、忙碌提示、重扫后重新聚焦补丁项与成功提示防覆盖 |
| `v1.0.7` | `00a8b3f` | 识别孤立残留 `_00_l4d2mods_override.vpk` 并支持一键清除/覆盖重建 |
| `v1.0.8` | `19563b9` | Steam API 25 秒超时与 `OperationCanceledException` 优雅降级、点击同步工坊名先重扫本地目录 |
| `v2.0.0` | `b6e2a9b` | 批判性采纳 27 项深度安全/正确性/UX/性能修复（+36 测试）+ 补齐 `ProfileStore` 跨进程写锁（+1 测试），总计 255/255 通过，本地分析耗时 -21.4% |

---

## 4. 已知残余风险与架构技术债（重点请 GPT 审视）

以下问题**尚未彻底解决**，特意列出供全面审查时重点评估优先级与设计方案：

1. **巨石 UI / ViewModel 耦合严重**：
   - `MainWindow.xaml` 达 **1,915 行**，`MainViewModel.cs` 达 **2,592 行**，所有 5 个页面和 3 个弹窗挤在同一文件，既难以维护也限制了 v3.0 美化与动画改造。建议按页面拆分为独立 View + 子 ViewModel + 统一导航/弹窗/Toast 服务。
2. **`ConflictOverrideService` 极端断电/强杀一致性窗口**：
   - 当前生成/更新 `_00_l4d2mods_override.vpk` 涉及「写补丁 VPK」「写 `override_patch_manifest.json`」「写 `addonlist.txt`」三份文件，若进程在步间被强杀，可能产生孤立 VPK 或清单与 VPK 不同步（虽然 v1.0.7 已提供 UI 一键重建兜底，但底层尚未实现统一多文件事务恢复器）。
3. **未完成 Journal 的启动自动检测**：
   - `AddonListApplier.Revert` 已支持 `config-written` / `staged` 阶段回滚，但应用启动时未自动扫描 `%LOCALAPPDATA%\L4D2ModManager\journal\` 中未收口记录并提示用户恢复。
4. **`AddonWatcher` 尚未接入桌面端实时刷新**：
   - `AddonWatcher.cs`（655 行）已经实现并有单测，但 `MainViewModel` 未接入它，导致玩家在游戏外刚拖入或下载 VPK 时仍需点 F5 或「同步工坊名」。需审视接入时的防抖、句柄释放与跨线程派发安全性。
5. **非 UTF-8 `addonlist.txt` 仅支持只读拒绝写回**：
   - 目前遇到无 BOM 的 GBK/ANSI `addonlist.txt` 会安全拒绝写入避免乱码，但未提供按原代码页无损编辑回写能力。
6. **无摘要预下载的内容真实性边界**：
   - 常规新订阅预下载（非联机清单带 SHA-256 场景）时，Steam `GetPublishedFileDetails` 不返回文件 SHA-256，当前仅校验 HTTPS 域名白名单、逐跳重定向与 VPK 结构魔数。
7. **`ModPackInspector` 8 GiB 默认上限尚未暴露到 UI**：
   - 玩家若导出/导入超大型整合包（>8 GiB），CLI 可通过 `--max-bytes` 放宽，但桌面端尚无显式放宽入口与磁盘空间预检提示。
8. **单文件发布体积与启动冷解压时间**：
   - `L4D2Mods.Desktop.exe` 为 72 MB（含完整 `.NET 10` 运行时 + WPF + WinForms + `steam_api64.dll`），首次启动需自解压。可评估是否移除 `UseWindowsForms` 依赖（目前仅用于少量对话框，若改纯 WPF/Win32 `IFileOpenDialog` 可削减体积与 WFO0003 告警）。
9. **D/P/R 真机实测边界**：
   - 真实 Steam 账号云端退订、真实游戏内渲染与联机提速、双机同房联机均未纳入自动化实测。
10. **无商业代码签名**：
    - `L4D2Mods.Desktop.exe`、`Uninstall.exe`、`Setup.exe` 均未签名（仅内嵌 `steam_api64.dll` 具 Valve 有效签名）。

---

## 5. 可复现构建、测试与隔离审查规范

### 5.1 构建与全量测试命令
```powershell
cd <REPO_ROOT>
dotnet restore --locked-mode
dotnet test --no-restore --verbosity minimal
# 预期：总计 255，通过 255，失败 0，跳过 0

# 单载荷发布主程序（注意：不要额外传 -r win-x64，csproj 已内置 RuntimeIdentifier=win-x64）
dotnet publish src\L4D2Mods.Desktop\L4D2Mods.Desktop.csproj -c Release --no-restore -p:DebugType=none -p:DebugSymbols=false -o artifacts\publish-clean

# 构建同版本独立卸载器
powershell.exe -NoProfile -ExecutionPolicy Bypass -File src\L4D2Mods.Uninstaller\build-uninstaller.ps1 `
    -OutputExe artifacts\publish-clean\Uninstall.exe -Version 2.0.0 -FileVersion 2.0.0.0 -InformationalVersion "2.0.0+b6e2a9bf00719f713ed14fb77891b10208295181"
```

### 5.2 强制隔离红线（给所有外部审查者）
1. **严禁触碰真实游戏库、真实 `addonlist.txt`、真实 `%LOCALAPPDATA%\L4D2ModManager` 与真实 Steam 订阅**；所有测试必须指向新建临时目录并设置隔离 `L4D2MODS_DATA_DIR` / `LOCALAPPDATA` / `DOTNET_BUNDLE_EXTRACT_BASE_DIR`（验证便携模式时清除 `L4D2MODS_DATA_DIR`）。
2. 退订测试必须使用模拟 `ISteamUgcClient` 与临时 `550_subscriptions.vdf`。
3. 禁止启动真实 L4D2 游戏或关闭用户正在运行的管理器进程。

---

## 6. 建议 GPT 重点审查的 5 个问题

1. **正确性与并发边界**：检查 `AddonListApplier`、`ConflictOverrideService`、`ProfileStore`、`WorkspaceStateStore`、`IndexStore` 在并发/断电/半写场景下是否仍存在可复现的状态破坏路径。
2. **安全与不可信输入**：对 `.l4d2pack` / `.l4d2mods.json`、恶意 VPK（畸形目录树/超大 preload/路径穿越）、畸形 `550_subscriptions.vdf`、异常路径 `Uninstall.exe` 做对抗性边界审计。
3. **架构解耦方案**：评估如何将 `MainViewModel.cs`（2,592 行）和 `MainWindow.xaml`（1,915 行）安全拆分为模块化 MVVM 架构，为即将进行的 v3.0 界面与交互全面重设计铺路，且不回归现有 255 项测试。
4. **性能与体积瘦身**：评估去掉 `UseWindowsForms`、引入 `AddonWatcher` 实时增量刷新以及进一步缩短冷启动与冲突重算耗时的性价比。
5. **按严重级别分级输出**：请按 `P0（数据损坏/安全漏洞） / P1（核心体验缺陷） / P2（架构与代码卫生）` 给出可复现路径与精确修改建议。
