# 项目接续 · v3.5.6

## v3.5.6 正式版 · 3.5.5 修正版

- 退订清理按扫描分组和真实分卷引用确定归属。独立包、无有效归属的卷及有独立清单记录的文件优先保留。
- 方案、工作区、活动记录和偏好的备份轮换复用读取校验。工作区遇到更新的版本会保留原件并停止写入。配置与补丁恢复在修改前核对日志结构和操作阶段。
- 联机包按次确认是否接受最新版，下载批次固定策略。导出与导入统一加载顺序限制，按实际待写分卷估算空间，支持异常标题回退。
- 修正工坊副本与插件状态判断、材质引用、增量预览、同内容筛选、诊断和紧凑布局。开发探针拒绝带值的写入开关，预览与提交共用基线检查。
- 两种宿主沿用原生启动器 1.0.1。在线升级替换主程序。免安装包保持既有数据目录选择规则，不自动创建或迁移 `portable_data`。

## v3.5.5 正式版 · 3.5.4 修正版

- 基于 `v3.5.4-fix.1` 发布。桌面与独立卸载器版本为 3.5.5，原生启动器沿用 1.0.1。普通和兼容宿主继续使用各自的 V1 签名更新包。
- 从 3.5.4 在线升级仅替换桌面主程序。安装版用户需要使用 3.5.5 完整安装器覆盖安装，才能同步更新安装及卸载保护。

- 安装器在写入第一个组件前检查主程序、卸载器和启动器。目标被占用或只读时中止安装。原生卸载器遇到同名外来程序时保留现场，移走冲突文件后可重试。
- 大库扫描改为按需装入 SQLite 缓存，后续分析复用本轮已经读取的目录。保留原缓存预算、文件状态复核和取消检查。
- GitHub 限流时提示最早重试时间和官方发布页入口。已验证的缓存不会绕过再次检查。
- 诊断页的字号、背景、启动参数、主题及更新项目提供可朗读的名称，中英文切换后同步刷新。
- 安装切换专项复验见 `tools/Test-InstallerSwitch.ps1`。脚本只接受可信的本地发布物，在独立目录创建和卸载测试副本。

## v3.5.4 正式版

- 桌面程序和独立卸载器版本为 3.5.4，原生启动器为 1.0.1，继续支持从 3.5.3 起的就绪协议。两个桌面宿主沿用各自的 V1 签名更新通道。完整分发包同时包含启动器和卸载器。
- 重点覆盖工坊更新后拆包、合包成员的账号选择、缺失原件恢复、跨工作区写入、旧版补丁归属核验及多文件事务中断后的再次操作。
- 旧版用户遇到未完成的操作时，先从「插件与诊断」复核。保留无法确认归属的内容。便携数据清理失败时，解除占用后可以重试卸载。
- 回归入口包括 LibraryTransactionTests、OverrideRecoveryTests、BundleAccountScenarios、FLocalStagingScenarios 和 FUiLifecycleScenarios。外部服务和游戏样本采用隔离夹具，真机环境结果需单独记录。

## 2026-12-30 · v3.5.3 正式版候选（方案 A 收敛 + 修复 Codex F1–F13 + 轮换签名密钥）

- 按独立架构审查（Codex `178c864` 审查结论）及负责人拍板，版本收敛为 **`3.5.3`（`3.5.3.0`）** 并采用 **方案 A（Desktop 单一 V1 源 + 官方完整包维护启动器）**，移除 `LauncherSyncService` 与主程序内嵌启动器资源。
- **Codex 审查项逐项闭环**：
  - **F1（P0）**：`installer/L4D2ModManager.iss` 恢复原包精确 `LauncherHash` / `CompatLauncherHash` SHA-256 校验，移除 `ParseVersion` 与 `ShouldInstallLauncher`；同标签冒充/高版本启动器卸载时严格保留。
  - **F2 / F3 / F4 / F8（P0/P1）**：随移除方案 S1 进程内自动替换与内嵌资源一并彻底消除。
  - **F5（P1）**：`App.WindowStartup` 新增 `IsPendingUpdateHelperAlive()`；`AppUpdateInstaller.ObserveStart` 通过 `FinishWaiting()` 在全部终态清除 `PendingUpdateSignal`；`MainWindow.OnClosing` 仅在启动初载未完成且信号仍存活时放行 `IsBusy`；`WaitForConfirmation` 关闭宽限期内持续复查迟到健康信号。
  - **F6（P1）**：`AppUpdatesViewModel.DownloadAsync` 将临时目录创建移入 `try` 内，空值保护清理并保证 `End(cts)` 始终触发；`InvalidDataException` 使用双语本地化提示。
  - **F7（P1）**：`CanRestart` 恢复 `Desktop.CanSelect` 约束；`Status` 优先级将 `Limited` / `FailedCheck` 置于 `CanRestart` 与 `NeedsAdminInstaller` 之前。
  - **F9（P1）**：`tools/Get-DesktopTarget.ps1` 与 `tools/New-UpdatePackage.ps1` 补齐 `\\?\` 长路径前缀读取 `FileVersionInfo`。
  - **F10（P2）**：`CanWriteInstallDirectory` 排除 UNC/盘根及只读宿主；`DownloadAsync` 与 `RestartAsync` 实时复核可写性。
  - **F11（P2）**：`AppDataPaths.AtomicWriteWithBackup` 改为先写临时文件、仅在现有主文件通过完整性校验时轮转备份，避免损坏主档覆盖有效 `.bak`。
  - **F12（P2）**：修正 `DescribeLauncherStatus` 的 `Present` / `Missing` / `Unrecognized` 中英文文案，移除误导性的“自动同步”表述。
  - **F13（P2）**：`L4D2ModManager.iss` 校验 `DeleteFile(Launcher)` 返回值，删除失败（如占用）显式记录日志并在交互式卸载中提示。
- **签名密钥轮换**：本机新生成 ECDSA P-256 发行密钥对，公钥更新至 `src/L4D2Mods.Infrastructure/Updates/ReleaseKey.pem`（SPKI SHA-256：`D36E91E7F534F636506B51C86B4588DF236BBEB04EC86B97667CDF257A0A0D89`），私钥由 Windows 当前用户 DPAPI 保护存于仓库外 `%LOCALAPPDATA%\L4D2ModManager-ReleaseKeys\release-key.dpapi`。
- **原生启动器最低宿主版本**：`src/SafehouseLauncher/launcher.c` 与 `tools/Test-LauncherCheck.ps1` 下调至 `3.5.3`（仍拒绝 `3.5.2` 返回 `51`）。
- **验证结果**（Windows 11 x64、`LongPathsEnabled=0`、.NET SDK `10.0.405`、Zig `0.14.1`、Inno Setup `6.7.3`）：
  - UI 严检 `verify-ui.ps1 -Stage Strict`：**PASS（0 违规，54 XAML / 731 资源键 / 149 命令）**。
  - 标准版（`win-x64`）：Release 构建 **0 警告 0 错误**；核心 **`1,053/1,053`**；桌面 **`397/397`**（396 全量通过 + 1 项修复反射标志后单独复核 `1/1` 通过）。
  - 兼容版（`win-x64-compat`）：Release 构建 **0 警告 0 错误**；核心 **`1,053/1,053`**；桌面 **`397/397`**（全量一次性通过）。
  - Zig 双目标与签名：`Test-LauncherCheck.ps1` **`18/18`**、`Verify-CombinedSources.ps1` **OK**、双宿主均无 `Safehouse.EmbeddedLauncher`、298 字符长路径 `Get-DesktopTarget.ps1` 返回 `win-x64`、两份 V1 签名更新包通过 ECDSA P-256 公钥验签。
  - Inno Setup `6.7.3` `IsolatedSmoke`（Standard + Combined）：**0 条 `ParseVersion` 告警**，**`5/5` 全过**（含 F1 同标签 `7.0.0` 冒充保留、F13 锁定启动器日志与保留、二合一宿主切换）。
- **仍待实机验收项（未验证）**：Windows 10 21H2 `19044.1826` 硬件 CET 影子栈对照；正式注册表路径与 UAC 权限下的安装/升级/卸载；真实 Steam / Left 4 Dead 2 端到端冒烟验证。

## 2026-12-30 · 方案 S1 落地与 P0/P1 修复（历史记录，已被上方方案 A 替代）

- 已按独立架构审查结论落地 **方案 S1（单源 V1 + 内嵌启动器进程内同步）**，不再创建第二个启动器公开仓，也不再实施 `H -> L -> D` 三跳替换：
  - **构建与内嵌**：`tools/Publish-Desktop.ps1` 先构建/核验原生启动器并嵌入 `Safehouse.EmbeddedLauncher`；发布目录 `SafehouseLauncher.exe` 在加读锁状态下二次复核 SHA-256。
  - **运行期同步与回滚**：新增 `src/L4D2Mods.Desktop/Services/LauncherSyncService.cs`，仅在健康确认信号置位（非恢复模式）且首帧加载成功后执行；`%TEMP%` 预检、版本单调递增、`File.Replace` 原子替换、`--check` 自检（移除 `SAFEHOUSE_READY_TOKEN`）、失败回滚（含 `DefaultRunCheck` 捕获 `Win32Exception` 等进程启动异常返回 `-1` 并干净回滚）。
  - **P0/P1 修复**：`SignedUpdate.ReadVersionInfo` / `VerifyLauncherImage`、`tools/Get-LauncherVersion.ps1` 与 `installer/Verify-CombinedSources.ps1` 修复 `LongPathsEnabled=0` 下长路径 `FileVersionInfo` 读取失败；`MainWindow.OnClosing` 允许 `PendingUpdateSignal != null` 时关闭以便超时回滚；`OnUpdateTick` 在待确认更新期间暂停；`CleanHelper` 增加重试；`ReleaseClient.Download.cs` `.part` 身份不符改抛 `InvalidDataException`；`AppUpdatesViewModel` 收敛单源并在只读目录阻断下载/重启。
  - **安装与卸载加固**：`installer/L4D2ModManager.iss` 移除硬编码哈希，改为 `LauncherVer0..3` + `ShouldInstallLauncher` 防降级，并在 `CurUninstallStepChanged` 核验 `ProductLabel` 与非重解析点后再删除启动器；同步更新 `src/L4D2Mods.Uninstaller/Program.cs` 确认文案。
  - **测试替换**：移除旧双源测试 `DualFeedPreferencesTests.cs` / `DualDownloadTests.cs` / `DualUpdatePanelTests.cs`，新增 `LauncherSyncServiceTests.cs`、`SingleFeedUpdateTests.cs` 与长路径检测用例。
- **本轮本地验证结果**（Windows 11 x64、.NET SDK `10.0.405`、Zig `0.14.1`、Inno Setup `6.7.3`、`LongPathsEnabled=0`）：
  - UI 严检 `verify-ui.ps1 -Stage Strict`：**PASS（0 违规，54 XAML / 731 资源键 / 149 命令）**。
  - Release 构建 `L4D2Mods.sln`：**0 警告，0 错误**。
  - 核心测试 `L4D2Mods.Tests`：**1,053/1,053 通过**（0 失败，0 跳过）。
  - 桌面测试 `L4D2Mods.Desktop.Tests`：**391/391 通过**（0 失败，0 跳过）。
  - 兼容版复核 `Workbench_library_keeps_switch_in_place_and_space_only_changes_focused_rows`：**1/1 通过**（确认此前为偶然焦点抖动）。
  - 真实 Zig 双目标发布与内嵌资源核验：`win-x64` / `win-x64-compat` 内嵌 `Safehouse.EmbeddedLauncher` 与 `L0(1.0.0)` 字节哈希一致；`Verify-CombinedSources.ps1` **OK**；`Test-LauncherCheck.ps1` **18/18 通过**。
  - 真实 E2E `LauncherSyncService`：`CaseA`（常规路径真实 `--check` 升级至 `1.0.1`，`CheckExitCode=0`）**PASS**；`CaseB`（295 字符长路径，`VerifyLauncherImage` 返回 `v1.0.0`，`DefaultRunCheck` 捕获启动异常返回 `-1` 并干净回滚至 `1.0.0`）**PASS**；`CaseC`（`exit 54` 回滚至 `1.0.0`）**PASS**，全部零残留目录。
  - Inno Setup `6.7.3` `IsolatedSmoke`（Standard + Combined）：**4/4 通过**（升级后卸载移除正版 `L1` 并保留 `keep.txt`、维修防降级保留 `L1`、卸载保护外部同名文件、二合一宿主切换保留 `L1` 并切换主程序至兼容版）。
- **仍待实机验收项（未验证）**：Windows 10 21H2 `19044.1826` 硬件 CET 影子栈实机/来宾对照；正式注册表路径下的真实安装、升级与卸载；真实 Steam / Left 4 Dead 2 端到端冒烟验证。本轮未推送远端、未打标签、未使用生产私钥、未创建公开仓库。

## 2026-12-30 · 3.6 本地阶段 3（历史记录）

- 已接入固定双来源、按目标隔离的缓存、共享限流、逐项选择与临时包校验。主程序仍使用原 V1 和单文件助手。启动器被选中时不允许调用旧助手。协议及验证范围见 [启动器更新说明](docs/LAUNCHER-PACKAGE.md)。
- 本轮只用模拟来源、一次性测试密钥和隔离目录。没有创建公开仓、使用生产私钥或发布。下一阶段仍需实现安装归属、启动器替换与回退、恢复和卸载。下列为历史记录。

## 2026-12-30 · 3.6 本地阶段 2

- 主程序仍为 `3.6.0-rc.1`，原生启动器独立为 `1.0.0`，接口 1。两个宿主共用同一份已确认来源的原生启动器。[构建与签名包约定](docs/LAUNCHER-PACKAGE.md)。
- 主程序仍读原 V1。已增加启动器的独立签名包、离线验签及凭据复核。当前更新界面只展示本机启动器版本，尚未接入第二发行来源或替换启动器。安装器维修防降级、在线更换后的卸载归属仍需单独实施。
- 仅本地测试，不含生产私钥操作或公开发行。以下是早期记录，不能当作当前候选的验收证明。跨机接续须同时核对未同步的本地改动。

**换机从私有仓库 `work/3.6` 分支最新提交开始。** 先读 [换机接续与提交号对照](docs/HANDOFF-3.6.md)。2026-12-29 本地接手完成启动兼容性独立复核与修复（尚未推送、签名或发布）：

- 新增 `src/SafehouseLauncher/launcher_policy.h` 与 `tests/SafehouseLauncher.Tests/policy_tests.c`，统一启动器故障分类与按钮决策表。
- 实测复现真实单文件解包失败（`0x800080A0`），修复 `probeTemp()` 对 `.net` / `L4D2Mods.Desktop` 子目录阻塞盲区，并对 `0x8000809F`/`0x800080A0` 优先提供备用缓存重试。
- 新增 `Local\Safehouse.Managed.<token>` 托管启动阶段信号与退出码 `29`（首帧前未捕获 UI 异常，在被观察时不再弹阻塞框）；修复退出码 `28` 下自相矛盾的按钮；新增兼容切换步骤弹窗、脱敏诊断摘要复制与 Windows `UBR` 读取、`permonitorv2` manifest。
- 更新面板保持单文件 ECDSA 签名协议不变，增加同目录 `SafehouseLauncher.exe` 只读状态提示。
- `installer/L4D2ModManager.iss` 的 `ProductLabel()` 由 `Shell.Application` COM 替换为 Win32 `version.dll`。
- 本地验证（Windows 11 x64 26H2、SDK 10.0.405、Zig 0.14.1、Inno Setup 6.7.3）：UI 严检 0 违规，Release 构建 0 警告 0 错误，核心 `1,018/1,018`、桌面 `360/360`，双目标启动器 QA `18/18`（含 C 策略单测），真实单文件 `3a/3b` 返回 `52/58`，`IsolatedSmoke` 三套安装演练全过。仍待真实 Win10 `19044.1826` 硬件影子栈环境对照、正式注册安装卸载与真实游戏复测。

**以下为同步至私有仓库 `work/3.6` 时的历史记录：**

当前分支 `work/3.6`。基线 `91d6d47` 保留在 `work/3.5.2-account-switch`。当前应用代码 `280ddbb317274e351e51d8cb5da685f8f2b4f719`，安装脚本和声明 `ddc8a0ab02d5bf8084e397952e34408f9d2415f7`。以 `git rev-parse HEAD` 核对接续记录。三个并行开发分支均已合入本机工作分支。无推送、签名或发布。

- 普通、兼容两种构建分别通过 1,018 项核心和 357 项桌面测试，界面规范零违规。原生启动、安全模式、显式软件渲染、索引故障只读浏览、Steam 与硬链接故障保护已集成。可选二合一安装器默认普通，兼容需主动确认。用户操作见 [启动指南](docs/COMPATIBILITY-3.6.md)。
- [本轮复核和边界](docs/REVIEW-3.6.0-rc.1.md) 区分真实程序启动、隔离主窗、模拟故障、历史实机清单回放和安装演练。保留单文件签名更新链。旧版更新单个 EXE 无法补装启动器和卸载器，需要完整安装包。
- 下一步是授权的旧系统启动对照、Windows 注册安装升级与卸载、发行体真实主窗口及实际游戏复测。继续保持虚拟机断网。完成验证并另行确认稳定版号、生产签名和发布授权后方可发行。不要上传个人配置、真实游戏数据、原始日志、测试光盘或私钥。

# 历史记录 · 3.5.2-rc.3 工坊实测与发布核验 · 2026-12-29

私有分支 `work/3.5.2-account-switch`，从 `3072710` 接续。当前产品代码为 `7c5fb8b98cbe1b19afb4070a19e4568640b21940`。后续接续提交仅记录进度。未推送、未签名、未正式发布，不能将本候选改名为稳定版。

- `ce47225` 当已登记安装丢失两份 Inno 文件时，停止便携卸载回退，保留程序及数据。核验同目录的各登记视图，不影响相邻安装。隔离卸载保护专项 19/19。
- `929183a` 外部已完成全部目标时，经复核确认清单、草稿与会话后一并记住个人开关，不虚构撤销记录。已复现原问题并补入对照。
- `7c5fb8b` 中英文运行提示解释工坊下载或加载时暂时缺行可能恢复。游戏运行中不提供主动覆盖或直接修复。正式游戏外的自动化结果为核心 996/996、桌面 344/344、界面严格检查零违规。一次测试与实机重叠失败 15 项，停游后完整重跑通过，没有降低保护。
- 主菜单实测，待下载的新地图落地后约半秒，启用项和新地图同时回到清单。全部 95 份工坊文件到位后，R08–R22 原生工坊 15 组初次观察到恢复为 60.2–136.8 秒。不能按固定时长或仅凭进程启动判定挂载完成。
- R08–R22 均核对真实进程打开目标包、目标地图、本地连接、正常退出及清单恢复。另测 R06，启用项相对顺序未改变。R09、R17、R18 用产品本地代理补验，代理移除及原始清单哈希均核对。真实游戏通过探针和独立桌面完成，不等同于图形界面全路径验收。涉及战役均为直接进关。真实清单及合成对照回放 11/11。R14、R15、R21、R22 各有 45 条相同的粒子缺失引用，配套包覆盖为零，未出现未知粒子系统告警。
- 两种程序、便携包及常规安装器已本地构建和核验，隔离安装演练 8/8。离线光盘 16/16 回读一致，已在无网卡、无硬盘的 QEMU 后端只读挂载核验。没有运行 Windows 产品安装。保持离线，另需许可有效的来宾及匹配的 Windows 10 专业版 19044.1826、硬件栈保护环境完成 V01–V08。
- 真实 Steam 客户端 A → B → A 验证通过。使用产品的活动会话识别和独立测试目录，A 保存“开”，B 未继承 A 的开关，保存“关”并读回后 A 的整条记录仍然一致。回到 A 后读回“开”，两条设置独立保留。95 项实际游戏清单未变。未用两账号分别写入游戏或做云端订退。
- 发布前另行确认稳定版号，复核生产签名与正式发行授权。不要上传真实配置、原始游戏日志、工坊包、截图和离线测试盘。

# 历史记录 · 3.5.2-rc.3 发布前复核 · 2026-12-29

当前私有工作分支 `work/3.5.2-account-switch`。从 `63aaac0` 接续，产品和安装代码固定于 `a30bd59ebf72ecf869e6beeb1fb3f9b72e6afaa5`。本节之后的旧记录仅供对照。旧工作区和重复的验收检出已按要求清理，历史提交和原实机备份仍保留。未推送、未公开、未生产签名，仍为候选版。

- `c52b615`、`a8b86c4` 保留与另一账号清单恰好相同的个人草稿，在外部改写或删除匹配行时停止应用。保存其他选择时保留同账号、同安装且文件仍在的缺行偏好。
- `a30bd59` 保护共享数据，已登记的卸载由 Inno 处理。交接启动成功不能证明卸载完成。隔离测试安装器与正常安装器的默认输出分离。
- 本轮 Release 无警告和错误，核心 995、桌面 342 全通过，含跨卷和独立桌面测试。主机标识正反检查通过，隔离安装演练 8 组通过。普通和兼容版均有独立构建。正式登记安装、同目录升级和卸载在可用 Windows 来宾中仍待验。
- R08 在本地回环关卡做了对照。仅启用白色弹道后游戏两次移除了该行，同一 VPK 仍在，未确认实际挂载。不要将这项记为通过。原清单与受控配置已恢复。下一轮先核对工坊更新完成状态、游戏内挂载证据以及清单检查点，避免覆盖外部更新。
- 已离线冷启现有 Windows 10 企业评估版 19044.1288，虚拟 CPU 无 CET 影子栈。没有在来宾中运行产品。按用户要求维持断网，目标专业版 19044.1826 兼容性待验证。原 V/R 矩阵本轮无新增正式通过项。
- 发布前补查两项边界。注册残留且 Inno 两个文件均缺失时应避免误判为便携安装。若外部已使所有开关符合草稿、合并无需写入，需核实账号快照是否随之刷新。发布稳定版前另行确认版本、正式签名及发布授权。

# 历史记录 · 3.5.2-rc.3 · 2026-12-29

私有分支 `work/3.5.2-account-switch`，本轮复测代码固定在 `e15da82f63b79376c09cd1fa66ac2d4464a9aeab`。新旧版本分别保留，勿覆盖测试现场。查看 [RC3 行为与验收边界](docs/REVIEW-3.5.2-rc.3.md)。工作区内的本文件仅作研发交接，实机、虚拟机进度及执行范围以当前用户指示和 [qa/rc2 协作记录](https://github.com/LOUISKADE/l4d2modmanager-private/tree/qa/rc2/qa) 为准。旧版暂停或失败记录只代表各自历史阶段。未进行正式签名、公开同步或发行。

# 历史记录 · 3.5.2-rc.2 · 2026-12-28

**仅同步到私有仓库 LOUISKADE/l4d2modmanager-private 的 work/3.5.2。实机测验继续暂停，R08 不自动恢复。** 交接基线 9026dcb 的 28 个提交及本次状态补记均属私有开发进度。RC2 验证报告中的未推送说明对应当时的验证现场。切换设备时以 git rev-parse HEAD 和远端分支读数为准。不要上传便携样本、真实配置、日志或私钥。

本地虚拟机验证方案已认可，暂缓搭建。恢复后优先核对 Windows 10 21H2 19044.1826 与虚拟 CPU 的硬件栈保护能力，再对照 v3.5.0、RC2 普通版和兼容版。若旧版未复现原故障，仅记录环境测试结果。

- 从 `114aae205032f79e41e88ff5d89fd76314697f3e` 接续。最终程序和测试提交为 `3937152f5796e91c3faf704818eb185aff7272f6`。旧的 RC1 排序失败已经修复，后文 RC1 的“一项预期失败”仅用于旧版复现。
- 已修复清单、通知、Steam 定位、改名和分卷识别、目录断连、数据路径、覆盖补丁提交及恢复、安装卸载和升级保护。普通版保留 CET，兼容版需单独选择。详见 [本轮核验](docs/REVIEW-3.5.2-rc.2.md) 和 [Windows 兼容说明](docs/WINDOWS-COMPATIBILITY.md)。
- 在 Windows 11 x64 上从两份干净检出分别通过 871 项核心、289 项桌面测试和自包含程序检查。界面严格检查零违规。普通与兼容安装器均编译通过。用 v3.5.0 便携文件副本演练了隔离安装器的原目录替换，未验证真实注册安装的升级。
- 仍需目标 Windows 10 19044.1826 验证早期启动。旧版数字同号单包与分卷的未应用草稿需要核对文件名，不自动重写历史。外部文件夹批量导入和同名配图仍为独立需求。
- 下次接续先确认当前私有分支、工作区与未推送提交，保护 RC5 工作区。正式发布、真实游戏、账号操作和生产签名仍需另行授权。当前未完成上线验收。

---

# 历史记录 · 3.5.2-rc.1 · 2026-12-28

**此处是异地开发存档，尚未完成上线验收。** 仅在私有仓库 `LOUISKADE/l4d2modmanager-private` 的 `work/3.5.2` 分支继续。保留历史分支，不合并 master，不创建 Release，不向公开仓库或外部传送测试内容。先读 [复审记录、问题清单与实机矩阵](docs/REVIEW-3.5.2-rc.1.md)。

- 当前优先级为清单数据安全、真实启停与顺序、启动和恢复、准确诊断。不要新增预览更新渠道或无关功能。新机使用 Windows x64、WPF 和 `global.json` 锁定的 .NET SDK 10.0.405。
- 产品基线 `5f129d845f0d457d3648565620c0a5e726c92f65` 的干净构建为 0 警告、0 错误。原套件核心 808 项、桌面 277 项通过。另有 13 个隔离桌面复跑实例，未重复计数。
- **先处理一个已复现的失败用例。** `ea0f656` 在产品基线后只新增了测试。重新启用之前被挪动的停用项时会误认顺序变化，并可能漏报接下来的真实重排。不要把上述 1,085 项的结果当作当前分支全部通过。复现命令和预期见下文。
- 第二轮实机做到 R07。R08 仅载入隔离草稿，既未应用也未进关。下次从 R08 开始，先重建本地测试条件。第一轮 DSH 的 23 组和本轮的实际进度分开统计。异地不依赖旧电脑上的用户文件、窗口或进程。
- **启动兼容性待办。** 玩家已确认 Windows 10 专业版 21H2，内部版本 `19044.1826`。v3.5.0 的 `0x80131506` 已定位到 .NET 初始化时的 CET 检查。临时补丁暂停，未分发。下版优先验证旧系统兼容构建及同目录升级，保持普通版默认保护。见[优化方案与验收条件](docs/REVIEW-3.5.2-rc.1.md#旧版-windows-启动兼容与升级接替)。尚未在当事机器上验证。
- **新增待办，尚未实现。** [本地 MOD 批量导入与同名预览图](docs/TODO-LOCAL-MOD-IMPORT.md)。在现有同目录扫描基础上支持从外部文件夹批量复制、选图、重名处理和撤销。优先完成上述稳定性工作。
- 旧机已正常退出测试实例，恢复原清单和历史日志。263 项文件复核无内容或修改时间差异。不要恢复旧机的工作区数据库、个人日志、游戏配置、Steam 身份或密钥到新机。

## 新机取回与首个复现

```powershell
git clone --branch work/3.5.2 --single-branch https://github.com/LOUISKADE/l4d2modmanager-private.git
Set-Location -LiteralPath .\l4d2modmanager-private
git status --short --branch
git rev-parse HEAD
dotnet --version
dotnet restore L4D2Mods.sln --locked-mode
dotnet build L4D2Mods.sln -c Release --no-restore
dotnet test --project tests/L4D2Mods.Tests -c Release --no-build --filter-method "L4D2Mods.Tests.WorkshopListContinuityTests.Scoped352*"
```

当前筛选预期 2 项中 1 项失败。修复后复跑该组、桌面流程和全套验收。私有仓库默认分支已改为 `work/3.5.2`，上面的命令仍显式指定它，方便核对。

---

# 历史记录 · 3.5.1-rc.7（2026-12-28）

私有开发分支 `work/rc7`，从 RC6 交接 `4cf60094b91498ec7d40eedd2ccdbcccfdfa9b91` 接续，产品和测试固定于 `0e8908ac1274a4adbc4f0234cd12b068e8285556`。交接文档单独保存。当前仅限本地私有开发，不自动同步、不合并 master、不发布。继续工作前核对实际分支、远端与 HEAD。

- [RC7 更新与复审记录](docs/REVIEW-3.5.1-rc.7.md) 介绍启动和后台正式版检查、验签下载、程序替换、健康确认与回滚。只查询公开仓库 `LOUISKADE/l4d2modmanager` 的最新正式 Release，不接入预览渠道。工坊自动同步与应用更新偏好分离。
- SDK 10.0.405，锁定还原，Release 编译 0 警告、0 错误，Strict 通过。核心 746、WPF 220，合计 966 项全通过。两名独立上下文审查员首轮检查了 `64b9ad7`，随后交叉复验。额外的隔离更新演练与真库副本测试见报告。
- 正式发布前请核对 `tools/New-UpdatePackage.ps1`、公钥指纹及发布机密钥可用性。密钥受 Windows 当前用户保护，禁止加入版本库或安装包。仅给授权的稳定版本生成更新资产。没有授权进行任何真实发布。
- 实际游戏的主菜单异常尚未归因。已按用户授权结束该次进程并恢复原启停清单，原库 263 项内容一致。下次联机、真实订阅操作和硬件验收另行确认范围。

---

# 历史记录 · 3.5.1-rc.6（2026-12-28）

私有仓库开发分支 `work/rc6` 从 `work/rc5` 的 `5cb7dc1899121a08fb98939f46f884195c094bb3` 创建。固定产品和测试提交为 `a091db6c72baf532ce213052f2e8b5559e916bdf`，交接文档单独保存。以 `git status -sb`、`git remote -v` 和 `git rev-parse HEAD` 核对实际状态。不要自动合并、发布或向公开仓库同步。

- [RC6 修复与复审](docs/REVIEW-3.5.1-rc.6.md) 逐一记录 R01 至 R16 的范围、结果、风险和复跑方法。Windows x64、.NET SDK 10.0.405，锁定还原，常规 Release 构建 0 警告、0 错误。核心 681、桌面 184，总计 865 项通过，含 115 项新增实例。隔离桌面另跑 13 项，不重复累计。
- 降级或切换设备前，先用产生变更的版本与原数据目录完成必要的恢复。旧暂存文件缺少身份记录时保留核对，不得按前缀清空。不要在实际游戏库运行写入回归。
- 本次未验收实体双屏与热拔插、两卷真实配额耗尽、物理断电、真实 Steam 与游戏内操作、正式安装升级。原生窗口专项必须使用隔离的非输入桌面。

---

# 历史记录 · 3.5.1-rc.5（2026-12-27）

## 当前基线

- 本地 `work/rc5` 从 `b39b2ff` 接续，对照使用 RC4 实际程序代码 `945ecfe24173c0261cf9e60db7e01d35f4a7c65d`。复审候选产品代码及用例固定为 `81f5004fd07ef7d9520b1891f658667176cd18e8`，后续单独更新文档。最新提交用 `git rev-parse HEAD` 查看。
- 本次仅授权用私有仓库的 `work/rc5` 接续异地开发。公开仓库的 `dev`、`master` 和 Releases 不变。不要把候选代码、安装包、便携包或验证记录发到公开仓库。
- 切换设备后先执行 `git status -sb` 和 `git remote -v`，核实当前分支及实际推送目标。远端名因机器而异。当前提交以 `git rev-parse HEAD` 为准。分叉时保留两端，不强推。
- Windows x64 上安装 global.json 指定的 .NET SDK 10.0.405。在仓库根目录执行 `dotnet restore L4D2Mods.sln --locked-mode`，随后执行 `dotnet build L4D2Mods.sln -c Release --no-restore`。本地运行入口是 `dotnet run --project src/L4D2Mods.Desktop -c Release --no-build`。离线还原需本机已缓存依赖。
- 保留 RC4 和对应数据目录，需要回退时先用产生变更的版本完成还原。旧程序不认识新归属记录时不可直接清除。
- 处理了已提交残余、VMT 插件、替换备份、低空间预检、列表与窗口、状态语言、异常退出、工坊缓存、字面检索及隐私提示。详见 [RC5 开发自测记录](docs/REVIEW-3.5.1-rc.5.md)。
- 已执行离线构建及测试。核心 579、桌面 171，另在隔离 Windows 桌面复测 13 个显示用例（含 48 组尺寸、系统 DPI 与应用字号）。完整的 RC5 复审包使用同一提交。复审者应先阅读包内的独立复审交接文件。独立复审尚未进行。

## 待办和限制

- 优先收集独立复审回执。保留不同缩放的实体双屏、热拔插、系统快捷键分屏及真实磁盘配额验收项。单屏贴靠矩形模拟和故障注入的结果不得外推到上述未验证条件。
- 本阶段没有进行 Steam 账号、实际订阅或游戏内验证。后续如获授权，先记录初始状态并确保证据齐备，最后逐项归位。不要以离线测试替代。
- 复跑可使用 Windows x64、PowerShell 7 和 .NET SDK 10.0.405。常规 Test 使用两卷专属临时目录；Native 需要 Python 3 和 pywin32，必须从私有桌面包装程序运行，不要在输入桌面上直接开启原生窗口测试标志。

---

# 历史记录 · 3.5.1-rc.4（2026-12-27）

## 范围与版本

- 本地 `work/rc4` 从 `work/rc3` 的 `b11f65987fd2460eed0b1a026fb2e7652f09b57e` 接续。交给独立审查的产品与测试提交固定为 `945ecfe24173c0261cf9e60db7e01d35f4a7c65d`。之后另存文档，不修改受审程序。当前分支提交用 `git rev-parse HEAD` 核对。
- 只在本地开发、验证和归档。未向任何远端推送、合并或创建 Release。未登录 Steam 或变更真实订阅。下次同步前重新核对目标仓库和远端，勿自动同步。
- 按需创建页面和弹窗，限制屏外行数，调整单文件发布解包策略。窗口使用当前显示器工作区，支持负坐标和 DPI 变化。写入和恢复重新验证记录与操作范围。动态英文诊断支持状态刷新，异常清理先进入草稿。扩展分析针对格式、空值、字符串比较、返回值和原生库查找。
- [开发自测](docs/REVIEW-3.5.1-rc.4.md) 只供开发者回顾。独立审查使用交接包内的基线、候选与回执模板。请勿将开发者自评当作独立结论。

## 验证及下一步

- Windows x64 / SDK 10.0.405。最终提交常规构建 0 警告、0 错误。核心 543 项、桌面 147 项全部通过。全规则分析产品部分从 1,002 处降到 846 处，含测试与工具全仓 2,266 处。未关闭规则。
- 2,000 项库跳转中位数由 253 ms 降至 155 ms。首次进列表 315 ms → 635 ms，94 项库的普通跳转与二次刷新略慢，后续应分别采样首次导航和短距离滚动。94 项库的副本完成 8 次应用与撤销，原目录 187 个文件无差异。
- 交接包 Verify 与 Bench 模式在解压后复跑，另从干净检出执行常规测试与全规则分析。未进行独立验收。自包含程序未签名，便携版经隔离桌面验证。没有重新制作 RC4 安装包。
- 未完成实体双屏跨屏拖动、热拔插及真实磁盘耗尽实测。建议使用专用双屏和受控小卷补验。真实账号与游戏内验证仍按先前安排暂缓。
- 跨盘复现时把 TEMP、TMP 指向独立 D 盘目录，把 L4D2MODS_TEST_OTHER_VOLUME 指向另一可写的本地卷根下的临时目录。只使用自建样本，不要在真实游戏库运行写入测试。
- 设置 L4D2MODS_DISPLAY_DIR 可保存显示适配离屏图。L4D2MODS_JUMP_CSV 需指向新的 csv 文件，配合 Start_and_long_jumps 用例记录等口径样本。机上临时目录、构建副本及本地验证数据不加入 Git。

---

# 历史记录 · 3.5.1-rc.3（2026-12-27）

## 当前基线

- 本地 `work/rc3` 从 RC2 `82d1ee4` 接续。最后一次产品修改为 `f21d471877120afef08d56c05f4cf66971dc6f19`。其后的 `2e1b985` 仅更新两处核心测试文件。交付前另提交文档和示例截图。当前提交用 `git rev-parse HEAD` 确认。
- 截至 12 月 26 日核对，远端 `dev` 是 RC1 `0eb19ef`，`master` 是 `c032c8c`。12 月 27 日只在本地开发、构建、验收和归档，未联系远端。不要推送、合并或发布。获授权同步之前重查两端分支。
- 本轮重点为补丁来源重新核验、批量结果、共享资源内存、旧回执撤销、草稿和搜索一致性、长文本弹窗、首次使用引导、恢复记录和窄屏操作。见 [本轮报告](docs/REVIEW-3.5.1-rc.3.md)。

## 自检结论

- 产品代码从干净检出构建，常规 0 警告、0 错误，53 个 XAML 严格检查通过。核心 522/522，桌面 134/134。核心首轮 520/522，更新了对中英恢复说明的检查和退出码辅助进程的隔离，重建并重跑整套核心测试。另通过 29 个进程中断场景和 6 个卸载数据场景。单独开启全部分析规则的 2,375 个去重位置记录在本地清单。
- 94 个 MOD 的本地副本完成两次 WPF 搜索、应用和撤销、代理还原、合包还原。保留了原有的一项异常。原库 187 个文件 SHA-256、大小和修改时间一致。未启动 Steam 或游戏，未修改订阅。已验证新便携包与标准数据模式启动，隔离安装更新与卸载。普通安装向导、UAC、Steam 真实账号、游戏内效果和跨屏 DPI 未测。
- 同机还有构建任务时，启动与大跨度跳转明显变慢。单独复测标准模式窗口出现 6.56 秒，94 项复用刷新 808 毫秒。大跨度位置跳转第 90 百分位约 131 毫秒，后续应对滚动缩略图、回收行布局及启动预热分别采样。

## 复现与待办

- 在 Windows x64、PowerShell 7 和 .NET SDK 10.0.405 下执行下方历史记录中的锁定还原、严格检查、构建和两套测试命令。使用已缓存的依赖，离线时将还原源指向一个空的本地目录并加 `-p:NuGetAudit=false`。运行桌面测试前可把 `L4D2_RC3_CASES_DIR` 指向独立目录，保存长文案、初次使用等额外截图。演示时只选合成数据页面。
- 如需试用，解压到独立可写目录。切换版本前，先在原版及对应数据目录完成还原和撤销，退出再切换。更换可执行文件不会替代配置恢复。
- 维持离线范围。后续优先在低负载环境复核设备与启动差异，再按授权补做 Steam 账号、进游戏、联机实测和跨显示器检查。真实订阅演练须先记录账号及初始状态，结束后逐项核对归位。


---

# 历史记录 · 3.5.1-rc.2

## 范围与版本

- 目标是让导入、合包、代理可恢复，提高离线使用的可预期性，改善大型库和紧凑窗口的体验。
- GitHub 的 `master` 保持 `c032c8c7921cdaa49d1f365b5abd816c7632f0c5`。已推送的 `dev` 为上一轮 RC1，提交 `0eb19ef83da0810f18424108bc3064551d2806fb`。本轮只在本地 `work/rc2` 分支保存。未推送 RC2，未合并正式分支，未创建 Release。
- 性能对照对应 `c5d7593` 的程序内容。发布主程序、桌面实测和截图来自干净克隆 `d16206d4dace91b89c2cdde7b2fcab7c11be2605`。后续到 `db6c0996e65e71216b450eb31d94282cd116bdee` 的改动只涉及测试宿主、独立卸载器、安装器脚本与对应测试。独立卸载器和安装包使用后者的内容。文档、示例图随后单独提交。分支当前提交用 `git rev-parse HEAD` 确认。
- 只读扫描游戏目录。用隔离测试库验证写入、还原与异常路径。未在个人主库执行启停、合包、删除、补丁、订阅、退订或启动游戏操作。早期旧版性能宿主曾自动发起工坊名称查询，已隔离启动入口并重测。以后复跑旧版对照前先引入相同的测试隔离和网络限制。

## 实施与限制

详见 [RC2 优化与实测](docs/REVIEW-3.5.1-rc.2.md) 和 [RC1 审查台账](docs/REVIEW-3.5.1-rc.1.md)。主要改动覆盖库文件事务与恢复、旧合包迁移、导入范围和回执、索引复核、工坊偏好、诊断脱敏、缩略图、主题对比度和窗口生命周期。保留原有桌面框架和命令体系。按职责拆分导入、外观、恢复、冲突矩阵与补丁逻辑。

**重要恢复顺序**　先用对应版本和数据目录完成需要的恢复、撤销或插件还原。再退出并切换程序。不要用旧版操作尚在恢复中的新清单。切换代码、卸载或清空索引都不会替代游戏配置还原。

## 复现

在 Windows x64、PowerShell 7、.NET SDK 10.0.405 环境下，从仓库根目录运行。无需真实 Steam API 原生库。截图包含临时目录的健康详情页，分发前只挑选演示数据页面。

~~~powershell
dotnet --version
dotnet restore L4D2Mods.sln --locked-mode
pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict
dotnet build L4D2Mods.sln -c Release --no-restore
dotnet test --project tests/L4D2Mods.Tests -c Release --no-build
$env:L4D2MODS_SNAPSHOT_DIR = "$PWD/artifacts/snapshots"
$env:L4D2MODS_LAYOUT_DIR = "$PWD/artifacts/layout"
dotnet test --project tests/L4D2Mods.Desktop.Tests -c Release --no-build
dotnet publish src/L4D2Mods.Desktop/L4D2Mods.Desktop.csproj -c Release --no-restore -p:DebugType=none -p:DebugSymbols=false -o artifacts/publish-clean
pwsh -NoProfile -File src/L4D2Mods.Uninstaller/build-uninstaller.ps1 -OutputExe "$PWD/artifacts/publish-clean/Uninstall.exe"
~~~

如需复测 100、500、2000 项模拟库，各 10 次，使用新的 CSV 文件名。命令会在当前进程设置测试环境变量，建议在独立 PowerShell 窗口里运行。

~~~powershell
New-Item -ItemType Directory -Path artifacts -Force | Out-Null
$env:DOTNET_PROCESSOR_COUNT = '4'
$env:L4D2MODS_BENCHMARK_CSV = "$PWD/artifacts/bench-$([guid]::NewGuid()).csv"
dotnet test --project tests/L4D2Mods.Desktop.Tests -c Release --no-build --filter-class L4D2Mods.Desktop.Tests.LibraryPerformanceScenarios
~~~

## 已验范围与下一步

- 472 项核心及基础设施测试、102 项桌面测试，常规构建 0 警告、0 错误。严格界面检查 0 违规。离屏 WPF 测试使用隔离的应用宿主。安装升级、独立卸载、受控代理、进程中断均做过本机演练。工具链锁定文件未改变。
- 正式发布前补做专用账号下的真实 Steamworks 操作、进游戏体验和联机、普通及提升权限安装向导、跨屏 DPI 和读屏。后续优化优先关注准备阶段中断、跨卷写满和滚动尾延迟。自检不替代独立验收。
- 保持 RC2 本地开发。下一次同步前核对远端分支，若两端发生分叉则先分别保留，不强推。
