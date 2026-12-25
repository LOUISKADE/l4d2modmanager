# L4D2 安全屋 MOD 管理器 · 独立审查交接文档（v3.4.0 候选 · Round 2 复审闭环版）

> 本文档面向外部独立审查员 / 架构师 / 跨模型二次复审，提供自已发布基线 `v3.3.0`（`24decf7`）起至当前 `v3.4.0` 候选工作树的完整变更清单、四大模块架构与不变量、**对 `INDEPENDENT-REVIEW-v3.4.0-external.md` 全部 R-01 ~ R-08 发现项的逐条闭环修复记录**、已知残余边界，以及一键回滚与隔离复现命令。
>
> **当前发布状态**：针对外部独立审查指出的 **R-01 ~ R-08**（含 2 项 P1、5 项 P2、1 项 P3 及 Module A/B 残余建议）以及用户实机发现的 **运行时 `FocusVisualStyle` 跨同级词典 `UnsetValue` 崩溃（HF-01）** 已全部完成代码闭环修复、新增专项回归用例与静态门禁守卫、通过全量测试（469/469）+ 连续 10 轮 `R-07` 专项压测 + 英文核心页面二次离屏视觉 QA；**仍保持未 commit / 未打包 / 未推送状态**，待复审放行或用户指令后再提交发布。

---

## 1. 仓库基线、精确度量与一键回滚存档

### 1.1 基础信息（全部由脚本实测采集）

| 字段 | 值 |
| --- | --- |
| 仓库路径 | `C:\Users\zczhl_fkjsogo\Documents\deepseek-harness\default-workspace\L4D2ModManager` |
| 上一正式发版基线 | `v3.3.0`（Commit `24decf7`，已发布 GitHub Release `--latest`） |
| 历史正式发布基线 | `v3.2.1`、`v3.2.0`、`v3.1.0` |
| 历史初始回滚点 | `v3.0.0`（Commit `d1ed4c7`，标签 `checkpoint-pre-audit-20261223`，分支 `backup/pre-audit-20261223`） |
| 当前待复审状态 | `master` 工作树未提交变更（基于 `24decf7`），版本号 `3.4.0` / `3.4.0.0`（`Directory.Build.props`） |
| 工具链与运行环境 | `.NET SDK 10.0.405` / `net10.0` & `net10.0-windows`（WPF + WinForms 托盘）/ `win-x64` |
| 变更规模（相对 `24decf7`） | **55 源码/测试/脚本文件**：48 个已跟踪文件修改（`+2,735 / -636` 行）+ 7 个新增源码/测试文件（精确合计 **2,442 行**）；另保留 3 个未跟踪外部审查报告 `docs/INDEPENDENT-REVIEW-v3.{1,2,4}.0-external.md`（严禁暂存） |
| 静态 UI 门禁 | `pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict` → **PASS（0 违规）**（53 XAML、534 资源键、123 `MainViewModel` 命令；含 `R1-LangParity` 双语同构、`R2-DynamicFocusVisual`、`R2-NoCrossSiblingStatic` 跨同级字典防回归规则） |
| Release 无增量清洁构建 | `dotnet build L4D2Mods.sln -c Release --no-incremental --no-restore` → **0 错误**（生产项目 `Core` / `Infrastructure` / `Desktop` / `Probe` 均 **0 警告**；测试项目仅存既有 `xUnit1051`/`xUnit2030` 提示） |
| 全量自动化测试与稳定性 | `dotnet test L4D2Mods.sln -c Release --no-build` → **469 通过 / 0 失败 / 0 跳过**（精确分布：`L4D2Mods.Tests` **392** + `L4D2Mods.Desktop.Tests` **77**）；此前 3 轮全量与 `R-07` 连续 **10/10 轮**全绿，本轮追加 `HF-01` 专项 STA 回归与异常落盘单测全绿 |
| 英文界面离屏视觉 QA | 已于 1360×820 离屏渲染全部 5 个主页面（含真实有内容 MOD 列表、AK-47 混搭矩阵与 16 主题深/浅画廊）并复核：`LibraryView` 副标/注释、`ConflictsView` 类别与逻辑禁混条、`DiagnosticsView` 16 主题卡片均无中文泄露、无内部 ID 泄露、无文本裁剪 |
| 隔离与本机安全状态 | 全程使用隔离临时目录，未触碰真实 L4D2 目录（`addonlist.txt` / `addons\workshop\*`）与真实 `%LocalAppData%\L4D2ModManager` |

### 1.2 一键回滚命令

```powershell
# 放弃本次未提交的 v3.4.0 候选工作树改动，回到已发布的 v3.3.0 基线（保留外部审查文档不受影响）
git checkout -- .
git clean -fd -- src/ tests/ tools/

# 如需回滚到更早历史正式基线
git reset --hard v3.3.0          # 或 v3.2.1 / v3.2.0 / v3.1.0 / checkpoint-pre-audit-20261223
```

---

## 2. 外部独立审查闭环记录（逐条回应 `INDEPENDENT-REVIEW-v3.4.0-external.md`）

| 审查编号 | 级别 | 模块 | 闭环修复摘要与关键源码位置 | 定向回归与验证结果 | 状态 |
| :---: | :---: | :---: | --- | --- | :---: |
| **R-01** | **P1** | **B** | 根除魔法字符串漂移：`ModEffectAnalysis` 新增布尔标志 `HasCampaignMissions`（命中 `missions/*`）与 `HasMapBsp`（仅命中真实 `maps/*.bsp`，排除 `maps/*.nav` 等附属数据）；`CampaignPartDescriptor` 新增唯一共享生产映射方法 `CampaignPartDescriptor.FromMod(stableKey, displayName, modHasMissions, effectAnalysis)`；`MainViewModel.Conflicts.cs` 统一改调 `FromMod` | `R01_MapsOnly_Vpk_roundtrips_through_LibraryScanCoordinator_and_FromMod_into_campaign_family`（真实 `.vpk` 仅含 `maps/c1m1_hollow.bsp` 经 `LibraryScanCoordinator`→`FromMod`→`ConflictGrouping` 成功折叠；仅含 `maps/c1m1_hotel.nav` 的武器 `Part 1/2` 保持不归组） | **已闭环** |
| **R-02** | **P1** | **C** | 让白名单成为有界、可过期、始终可撤销的当前文件豁免：① `ConflictAnalyzer.cs` 改为**始终先按正常 VPK 解析**，仅当解析失败（或缺少索引）**且** `ArchiveHeaderSniffer.Sniff(...).IsNonVpkDistributionCandidate == true` **且**键在白名单中时才计数 `WhitelistedSkippedMods`；正常 VPK 与真损坏标准 VPK 永不走豁免分支；② `ModItemViewModel` 拆分持久化键 `IsPersistedInNonVpkWhitelist` 与生效态 `IsWhitelistedNonVpk => IsPersistedInNonVpkWhitelist && IsNonVpkArchive`，新增 `HasStaleNonVpkWhitelistKey`；③ `MainViewModel.cs` 扫描载入时自动清理当前库内已不再是非 VPK 的过期白名单键并记 `[whitelist]` 日志；④ `LibraryView.xaml` 新增过期白名单清理条兜底，永不隐藏移除入口 | `ModuleC_and_R02_Whitelist_skips_active_non_vpk_but_never_exempts_updated_valid_vpk_or_corrupt_vpk`（覆盖 非 VPK ZIP → 同路径更新为正常可读 VPK 冲突检出 → 同路径损坏为标准 VPK 魔数告警 三态迁移）+ `V34_ModItemViewModel_...` 过期白名单自动失效与退订解锁验证 | **已闭环** |
| **R-03** | **P2** | **C** | `MainViewModel.Library.cs` 为 `RefreshConflictReportWithCurrentWhitelistAsync` 增加独立单调代数 `_whitelistRefreshGeneration`、可取消 `_whitelistRefreshCts` 以及提交前五重校验（未取消、未退出、代数最新、安装目录一致、`_previewCoordinator.CurrentVersion` 未变化且未切入草稿预检且白名单集合一致）；在 `LoadAndIndexInternalAsync`、`ClearInstallationUiSnapshot`、`PreviewDraftConflictsAsync`、`ShutdownOnExit`/`ShutdownWatchersAsync` 统一取消在途刷新 | `R03_Slow_stale_whitelist_refresh_cannot_overwrite_newer_draft_preview`（注入 `TaskCompletionSource` 闸门阻塞的 `GatedConflictAnalyzer`，故意忽略取消令牌放行旧慢刷新，断言无法覆盖新提交的草稿预检报告） | **已闭环** |
| **R-04** | **P2** | **C** | ① `ArchiveHeaderSniffer.cs` 新增 `TextOrHtmlErrorPayload` 显式拦截 HTML 404 / XML / JSON / 纯文本载荷（`candidate=False`）；② ZIP 魔数不再仅靠 4 字节放行，改为只读打开 `System.IO.Compression.ZipArchive` 验证中央目录，截断 10 字节 `PK\x03\x04` 判 `CORRUPT-ZIP`（`candidate=False`）；③ 7z/RAR/GZIP/XZ 强制最小头尾长校验并诚实标注「仅识别文件头，未解压校验内部完整性」，未知非文本二进制阈值收紧至 ≥ 256B；④ `LibraryView.xaml` 详情卡在**未加白名单前使用 Pending 琥珀警告色 + Warning 图标**，仅显式加入白名单后切换为 Patched 态 | `ModuleC_and_R04_ArchiveHeaderSniffer_validates_real_zip_and_rejects_html_text_truncated_zip_and_corrupt_vpk`（真实 `ZipArchive`、10B 截断 ZIP、HTML 404、JSON 错误、7z/RAR/GZIP、标准坏 VPK、0B/全零） | **已闭环** |
| **R-05** | **P2** | **D** | ① `ModEffectAnalyzer.cs` 为全部幸存者/特感/武器/物品/UI 与资产类型补齐英文映射，产出 `ModEffectAnalysis.EffectSubtitleEn` 与 `ModTargetAnnotation.TargetObjectEn/EffectSummaryEn`；`ModItemViewModel` 接入 `EffectSubtitle` 双语输出及 `LocalizedAnnotations`；② `ConflictItemViewModel.CategoryLabel` / `ProviderSummary` / `SeverityLabel` 与 `ConflictSubjectViewModel.Title` / `LocalizedBlockReasonText` 全面双语化，同步将冲突矩阵类别列宽由 `108` 扩至 `124` 消除 `Scripts / Logic` 裁剪；③ `ThemeCatalog` 新增 `EnglishTitle` + 风格化 `EnglishTag`（`ThemePresetItemViewModel` 英文态不再泄露 `Ceda`/`RetroOs` 等内部 ID） | `V34_ModItemViewModel_...` 强制断言英文模式下 `EffectSubtitle`、`LocalizedAnnotations`、`CategoryLabel` 与全部 16 套 `ThemePresetItemViewModel` 零 CJK 泄露且 `EnglishTag != Preset.Id`；离屏截图 `en-qa-r2` & `en-qa-r3` 逐页目视复核通过 | **已闭环** |
| **R-06** | **P2（设计）** | **B** | 保守安全策略落地：`CampaignPartFamilyMap` 区分「按标题自动归组」与「用户手动归组」（`AreAllSameCampaignFamily(..., out isManualFamily)`）；`ConflictGrouping.cs` 规定**自动识别的同战役分 P 家族仅折叠贴图/模型/音效等纯资源重叠，绝不静默静音不同内容的 `BlockedLogic` 逻辑脚本**（如 `scripts/vscripts/*.nut`）；仅当用户显式点击「同地图分P」手动归组后才折叠该组逻辑冲突。同步补齐按钮动态切换「同地图分P / 取消同地图分P」及取消手动标记时若仍命中自动规则的诚实 Toast 提示 | `ModuleB_and_R06_AutoFamily_folds_assets_but_preserves_differing_logic_scripts_until_manual_opt_in`（同组贴图折叠、同组不同 `coop.nut` 保持 `IsBlockedLogic=true` 且计入 `BuildActionablePathsByMod`；手动归组后按用户确认折叠） | **已闭环** |
| **R-07** | **P2（门禁）** | **并发** | 精准定位并根除双处后台竞态：① `MainViewModel.Workshop.cs`（L122）原在后台工坊同步返回 0 更新（`metadataUpdated == false`）时仍无条件执行 `RebuildConflictsFromActiveReportAsync()`，改为仅在 `metadataUpdated && ActiveReport != null` 时重建；② `MainViewModel.cs` 的 `OnIsGameRunningChanged` 原在 `_conflictUiSyncGate` 锁外读取 `_allConflicts.Count > 0`，与后台重建 `_allConflicts.Clear()` 竞态导致跳过锁定态刷新；现改为 `RebuildConflictSubjectsIfNonEmpty(allowReorder: false)` 在锁内原子判定并重建 | 目标用例连续 **10/10 轮**通过 + 全量解决方案连续 **3/3 轮**（467/467）零失败 | **已闭环** |
| **R-08** | **P3** | **文档/UI** | ① 全部文件精确行数与分项目用例分布（392 + 77 = 469）均已由脚本直接实测写入本文档；② 顺手修正 `HomeView.xaml` 英雄卡插件分母 `/2` → `/4`（与 `InstalledPluginCount` 4 个安全屋插件一致）；③ 在 §4/§5 如实注明 Module A 路径匹配优先级与进程名存活判定边界 | `verify-ui.ps1 -Stage Strict` PASS + 脚本实测核对 | **已闭环** |
| **HF-01** | **P1（实机）** | **WPF 资源** | 修复用户实机切换自定义背景时触发 `"{DependencyProperty.UnsetValue}"不是属性"FocusVisualStyle"的有效值` 弹窗崩溃：① 将 `Style.FocusVisual.Ring` 从同级 `Themes/Controls/Buttons.xaml` 上提至 `Themes/Metrics.xaml`（Slot `[0]` 全局基础层，保持 7 槽位与 `_All.xaml` 10 字典顺序不变量零变动）；② 全项目全部 15 处 `FocusVisualStyle` 引用（`Buttons/Inputs/Lists/Segments.xaml` + `Conflicts/Home/Library/TitleBar.xaml`）统一改为 `{DynamicResource Style.FocusVisual.Ring}`；③ `App.xaml.cs` `DispatcherUnhandledException` 新增 `TryWriteUnhandledExceptionLog` 将完整堆栈及当前主题/语言/背景槽位上下文持久化至 `<DataRoot>/logs/ui-unhandled.log`（2MB 轮转、非抛出）并支持双语弹窗提示；④ `tools/verify-ui.ps1` 新增 `R2-DynamicFocusVisual` 与 `R2-NoCrossSiblingStatic` 两条严格静态门禁，彻底杜绝同类 WPF 跨同级字典 `StaticResource` 缺陷回归 | `FocusVisualStyle_survives_wallpaper_theme_and_language_dictionary_swaps_across_all_controls`（覆盖全部 11 类控件含隐式/显式 `Slider`，连续热替换 Slot `[5]` 壁纸 / `[2]` 主题 / `[6]` 语言并执行 `Focus()`/`Keyboard.Focus()` 全程零异常）+ `App_TryWriteUnhandledExceptionLog_persists_full_stack_trace_to_isolated_logs_dir` + `verify-ui.ps1 -Stage Strict` PASS | **已闭环** |

---

## 3. 变更文件清单（精确脚本统计）

### 3.1 新增源码与测试文件（7 个，精确合计 2,442 行）

| 文件 | 精确行数 | 模块 | 核心职责 |
| --- | ---: | :---: | --- |
| `src/L4D2Mods.Infrastructure/Environment/GameProcessDetector.cs` | 537 | **A** | 只读 Win32 API 进程真实存活检测器（`PROCESS_QUERY_LIMITED_INFORMATION \| SYNCHRONIZE`、`GetExitCodeProcess != 259`、`WaitForSingleObject(0) == WAIT_OBJECT_0`、`Threads.Count == 0` 三重僵尸判定；`expectedInstallRoot` 用于优先选择与 `MatchesInstallRoot` 诊断，按镜像名判定存活） |
| `src/L4D2Mods.Infrastructure/Conflicts/CampaignPartFamilyDetector.cs` | 374 | **B** | 多 Part 战役地图家族识别器：共享生产映射 `CampaignPartDescriptor.FromMod`、中英分 P 剥离、`HasMissions \|\| HasMaps`（真实 `.bsp`）防误判门禁，以及区分自动归组 vs 用户手动归组的 `CampaignPartFamilyMap` |
| `src/L4D2Mods.Infrastructure/Vpk/ArchiveHeaderSniffer.cs` | 332 | **C** | 轻结构嗅探器：ZIP 经 `ZipArchive` 验中央目录、拦截截断 ZIP 与 HTML/XML/JSON/纯文本错误页、7z/RAR/GZIP/XZ 最小头尾长校验与诚实未解压提示、≥ 256B 非文本未知二进制分级 |
| `src/L4D2Mods.Desktop/Services/LocalizationService.cs` | 165 | **D** | 运行时中英双语热切换服务（固定槽位 `[6]` `LanguageSlot` 原位替换，与 `ThemeService` 同构）+ `Loc.Get` / `Loc.Format` / `Loc.Pick` |
| `src/L4D2Mods.Desktop/Themes/Strings.zh-CN.xaml` | 268 | **D** | 简体中文字符串词典（纯字面量、零 `DynamicResource`、零 Emoji） |
| `src/L4D2Mods.Desktop/Themes/Strings.en-US.xaml` | 268 | **D** | 英文字符串词典（与 `Strings.zh-CN.xaml` 100% 键/类型同构） |
| `tests/L4D2Mods.Tests/V34FeatureTests.cs` | 498 | **A/B/C** | 8 组覆盖三大模块及 R-01/R-02/R-04/R-06 的自动化测试（含真实子进程僵尸 PID、真实 `maps/*.bsp` VPK 全链路、自动家族脚本守卫、HTML/截断 ZIP 拒绝、白名单三态迁移） |

### 3.2 修改的已跟踪文件（48 个，`+2,735 / -636` 行）

- **核心与基础设施（8 个）**：`Directory.Build.props`、`src/L4D2Mods.Core/Mods/ModEffectAnalyzer.cs`、`src/L4D2Mods.Infrastructure/Steam/SteamLocator.cs`、`src/L4D2Mods.Infrastructure/Scanning/ModScanner.cs`、`src/L4D2Mods.Infrastructure/Scanning/LibraryScanCoordinator.cs`、`src/L4D2Mods.Infrastructure/Conflicts/ConflictAnalyzer.cs`、`src/L4D2Mods.Infrastructure/Conflicts/ConflictGrouping.cs`、`src/L4D2Mods.Infrastructure/Profiles/WorkspaceStateStore.cs`。
- **Desktop 服务/协调器/主窗体（7 个）**：`App.xaml`、`App.xaml.cs`、`MainWindow.xaml.cs`、`Coordinators/ConflictRebuildCoordinator.cs`、`Services/AppAttributionGuard.cs`、`Services/ThemeCatalog.cs`、`Services/UiPreferencesStore.cs`。
- **Desktop 主题与控件字典（5 个）**：`Themes/Metrics.xaml`、`Themes/Controls/{Buttons,Inputs,Lists,Segments}.xaml`。
- **Desktop ViewModels（17 个）**：`MainViewModel.cs`、`MainViewModel.Shell.cs`、`MainViewModel.Game.cs`、`MainViewModel.Library.cs`、`MainViewModel.Conflicts.cs`、`MainViewModel.Draft.cs`、`MainViewModel.Diagnostics.cs`、`MainViewModel.Plugins.cs`、`MainViewModel.Profiles.cs`、`MainViewModel.Share.cs`、`MainViewModel.Workshop.cs`、`Items/ModItemViewModel.cs`、`Items/ConflictItemViewModel.cs`、`Items/ProfileCardViewModel.cs`、`Items/ThemePresetItemViewModel.cs`、`Conflicts/ConflictSubjectViewModel.cs`、`Conflicts/MixCellViewModel.cs`。
- **Desktop Views（8 个）**：`Views/Shell/{TitleBar,NavRail,PendingDock}.xaml`、`Views/Home/HomeView.xaml`、`Views/Library/LibraryView.xaml`、`Views/Conflicts/ConflictsView.xaml`、`Views/Share/ShareView.xaml`、`Views/Diagnostics/DiagnosticsView.xaml`。
- **测试与门禁（3 个）**：`tools/verify-ui.ps1`、`tests/L4D2Mods.Desktop.Tests/ThemeAndDpiTests.cs`、`tests/L4D2Mods.Desktop.Tests/UiSmokeTests.cs`。

---

## 4. 关键不变量与已知边界说明（诚实口径）

1. **Module A（进程存活边界）**：
   - `GameProcessDetector` 全程只读 Win32 API、零注入；`SteamLocator.IsProcessRunning`（全部 24 处写入守卫）与 `MainViewModel.Game` 监控循环统一走本检测器。
   - **已知边界**：`IsProcessAlive` 按镜像名 `left4dead2` 判断任意活跃实例（`expectedInstallRoot` 用于 `MatchesInstallRoot` 元数据与多实例时优先匹配当前安装目录，不按路径忽略其他正在运行的同名 L4D2 进程）；`AccessDeniedFallbackAlive`（提权进程）按保守存活回退以防误放行写入，但当前自动化测试未模拟系统级跨权限提权进程。
2. **Module B（战役分 P 边界）**：
   - 自动归组要求 ≥ 2 个分 P 且至少 1 项命中 `HasCampaignMissions || HasMapBsp`（通过唯一生产入口 `CampaignPartDescriptor.FromMod` 映射，排除纯 `maps/*.nav` 附属数据与无地图标记的武器/人物包）。
   - 自动归组**绝不静音**内容不同的 `BlockedLogic` 脚本冲突；用户显式手动标记「同地图分P」后才按用户意愿折叠。
3. **Module C（非 VPK 嗅探与白名单边界）**：
   - ZIP 经 `ZipArchive` 校验中央目录结构；7z/RAR/GZIP/XZ 校验魔数与最小封装尺寸并在文案中明确声明「未解压校验内部完整性」；HTML/XML/JSON/纯文本、0 字节、全零与标准 VPK 魔数坏包均判为真实损坏而非白名单候选。
   - 白名单仅在当前文件确实无法按 VPK 解析且仍命中非 VPK 候选时生效；文件变为正常 VPK 或真坏包后立即失效并自动清理或暴露移除入口。
4. **Module D（英文界面的诚实交付范围）**：
   - 全部主导航、顶栏、底栏待应用条、首页方案卡、MOD 库列表与详情（含 `ModEffectAnalyzer` 替换对象/副标/注释）、冲突混搭矩阵（含对象名、资产类别、按钮与逻辑禁用提示）、联机分享主流程、诊断页与 16 套主题画廊（无内部 ID 泄露）以及双语正版防倒卖水印均已完成英文适配并通过视觉抽检。
   - **尚未覆盖的次级区域（已知范围）**：次级模态弹窗（方案编辑器、崩溃详情弹窗、启动恢复弹窗）、崩溃归因长段落与部分操作提示 Toast 仍保留中文，将在后续 `v3.4.x` 渐进补全。

---

## 5. 外部复审一键隔离复现命令

```powershell
Set-Location 'C:\Users\zczhl_fkjsogo\Documents\deepseek-harness\default-workspace\L4D2ModManager'

# 1. 静态 UI 严格门禁（含 16 套主题同构 + R1-LangParity 双语词典 100% 键/类型同构）
pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict

# 2. Release 无增量清洁构建 + 分项目全量测试（预期 392 + 77 = 469 全部通过）
dotnet build L4D2Mods.sln -c Release --no-incremental --no-restore -v minimal
dotnet test tests/L4D2Mods.Tests/L4D2Mods.Tests.csproj -c Release --no-build
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build

# 3. 定向复验全部 R-01 ~ R-07 及 HF-01 闭环回归用例
dotnet test tests/L4D2Mods.Tests/L4D2Mods.Tests.csproj -c Release --no-build -- --filter-class '*V34FeatureTests*'
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*V34_*'
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*R03_*'
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*FocusVisualStyle_survives_*'
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*TryWriteUnhandledExceptionLog*'

# 4. R-07 连续 10 轮稳定性复跑
for ($i = 1; $i -le 10; $i++) {
    dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*MixMatrix_enforces_game_running_lock*'
    if ($LASTEXITCODE -ne 0) { throw "Failed at run $i" }
}
```
