# 接手审查报告与前端重构记录

**日期**　2026-11-25  
**基线提交**　`ff9590a`（原交接 97 个文件基线）

---

## 一、对原交接内容的质疑与审查结论

原交接文档（`docs/HANDOFF.md`）对 D/P/R 能力未实测保持了诚实，但在代码实现与里程碑声明（T04–T08）中存在**多项高危安全、正确性与契约违背缺陷**，且部分单元测试掩盖了这些问题：

### 1. 本次已定位并修复的高危/严重缺陷

| 级别 | 模块 | 原缺陷 | 修复措施 |
| --- | --- | --- | --- |
| **Critical** | `ModPackInstaller` | 完全绕过 `ModPackInspector` 直接安装，允许非法 schemaVersion、危险载荷路径、Windows 保留名与依赖成环 | 落地前强制走 `ModPackInspector.Inspect()` 安全闸门 |
| **Critical** | `ModPackInstaller` | 所有载荷校验失败被丢弃时（`desired.Count == 0`），仍返回 `Success = true` | 统计失败载荷数，任一载荷校验/复制失败且无有效配置时返回 `Success = false` |
| **High** | `ModPackExporter` / `ModPackInstaller` / `ModPackInspector` | `File.ReadAllBytes` 整包读入内存（>500 MB 战役包易 OOM）；ZIP 解压无流式字节上限（Zip Bomb 风险） | 全面改为流式 `SHA256` 哈希与边读边限流解压（`ExtractAndHashStream` / `HashStreamWithLimit`） |
| **High** | `ModPackInspector` | `payload/` 下未声明文件被放行；`CON.evil.vpk` 绕过保留名检查；`SchemaVersion <= 0` 被接受；`manifest.json` 无大小上限 | 拒绝任何未声明条目（含 `payload/` 内）、按首段检查保留名及尾部点/空格、严格限制 `SchemaVersion == 1`、限制 `manifest.json <= 16 MB` |
| **High** | `ModPackImporter` | 提前返回路径泄漏 `ZipArchive` 句柄；未校验 `member.Name` 即 `Path.Combine` 探测宿主机任意文件 | 改为 `using var zip`；增加 `IsSafeSimpleFileName` 拦截路径穿越 |
| **High** | `ModPackExporter` | 拆卷 Role 三元表达式两支都返回 `"vpk"`；非原子先删后写；仅支持全量导出 | 修正 `directory` / `archive` / `vpk` 角色；改为临时文件原子替换；支持单选/多选/整套方案导出并注入真实标题 |
| **High** | `AddonListEditor` | `InsertEntries` 忽略 `newline` 参数，向 CRLF 文件追加条目时破坏为混合换行 | 追加行按 `newline == "\r\n"` 补 `\r`，保持纯 CRLF |
| **High** | `AddonListApplier` | 替换前未复核基线 SHA-256（TOCTOU）；回滚抛异常仍返回 `RolledBack = true`；失败时残留 `.tmp` | 增加写前基线复核、准确回报 `RolledBack`、失败清理暂存文件 |
| **Medium** | `GameProbe` | 声称只读，却在每次 `Detect()` 时在 `addons/` 下创建并删除探针文件；且提前拷贝 `_locator.Diagnostics` 丢弃库/清单诊断 | 新增 `probeWriteCapability` 参数（桌面端严格只读），将诊断汇总移至库扫描之后 |
| **Medium** | `WriteLock` / `IndexStore` | `Dispose` 释放锁后删锁文件存在竞态；`IndexStore` 打开连接异常时泄漏写锁；只读模式仍用 `ReadWriteCreate` | 持锁期间清空 owner、不删锁文件；构造异常释放写锁；只读模式改用 `SqliteOpenMode.ReadOnly` |
| **Medium** | `ConflictAnalyzer` / `LobbyClassifier` | 无法预览草稿/切换方案的冲突；只显示文件名/ID 而非 `addoninfo.txt` 标题；空目录提示出现空括号 | 支持 `enabledOverrides` 草稿预检与 `titleByKey` 真实标题注入；修正纯根目录 VPK 提示文本 |

### 2. 仍需后续推进的项（如实记录）

- **D / P / R 真机实测**（`probe dtrial`、`probe rtrial --phase after`、`probe apply --commit`）：依赖人工启动游戏、Steam 订阅与写入授权，当前界面已严格按证据显示「未实测 / 不可用」。
- **A11 双机同房联机实测**：需第二台电脑。
- **后端待补项**：`AddonListMerger` 的纯外部改动区分（当前保留原单测契约）、`WorkshopLogReader.ReadTail` 跨 64 KB 块边界修补、`ModScanner` 缺失物理数据卷（`_000.vpk`）检测、`ModPackInstaller` 多成员拆卷逐卷安装与复用项自动启用、`AddonListApplier.Recover()` 崩溃恢复入口。

---

## 二、全新前端设计（Safehouse 主题 & MVVM 人机交互）

彻底替换原 76 行白底只读原型，基于 `CommunityToolkit.Mvvm` 重构桌面端：

- **视觉主题（`Themes/SafehouseTheme.xaml`）**：贴合《求生之路 2》安全屋与战术终端气质——深炭灰底色、安全屋护目绿（启用/启动）、生化警示琥珀金（主操作/草稿变更）、感染警示红（冲突/异常）、自定义战术拨动开关与细暗色滚动条。
- **四大工作区导航**：
  1. **我的 MOD**：顶部 KPI 概览 + 实时搜索（`Ctrl+F`）+ 来源/状态/冲突多维筛选芯片 + 虚拟化 MOD 卡片（异步缩放缩略图、不锁磁盘文件）+ 右侧详情检查器（大图预览、工坊直达、文件定位、单 MOD 导出、联机角色解读、涉及冲突与校验摘要）。
  2. **冲突检测**：按路径展示真实资源冲突，支持**草稿预检**与卡片内一键**「试停此项」**直接加入草稿。
  3. **方案与联机**：本地命名方案保存/载入草稿/删除（`ProfileStore` 独立原子持久化，重建索引不丢方案）；导出轻量清单或带 VPK 离线包；支持全窗口**拖放 `.l4d2pack` / `.l4d2mods.json`** 自动安全校验、查看差异、缺失项一键跳转工坊订阅与安全导入。
  4. **环境与诊断**：游戏目录与账号线索、按需写权限检测、诚实的 **D/P/R 能力表**（直连 `StatusReporter`）、实时诊断日志。
- **安全草稿与启动交互**：所有开关切换先进入底部浮动草稿栏，展示 `启用 +X / 停用 -Y`，支持「预检冲突 / 放弃草稿 / 应用更改 / 撤销上次写入（快照逐字节回滚）」；侧边栏提供 **启动 L4D2**（检测未应用草稿并询问应用后启动或按现状启动）与系统托盘菜单。

---

## 三、第二轮体验升级（1:1 仿原版游戏 UI + 五项核心需求落地）

1. **仿原版《求生之路 2》主菜单与附加内容 UI**：暗夜雨雾渐晕背景 + 右上角 `LEFT 4 DEAD 2` 水印 + 倾斜白边拍立得画框 + 红圈 `4` / 黄色生化 `☣` 左侧菜单栏 + 原版方框勾选样式。
2. **离线精准效果副标题与对象标注（零 AI 依赖）**：新增 `L4D2Mods.Core.Mods.ModEffectAnalyzer`，直接读取 VPK 内部 Source 引擎标准路径（`models/survivors/`、`models/weapons/`、`materials/vgui/`、`sound/music/`、`scripts/vscripts/` 等），精确识别幸存者、特感、枪械、近战、医疗/投掷物、UI/HUD 与脚本，生成一句话效果副标题和具体对象标注。
3. **Steam 工坊真实名称拉取与更新检测**：新增 `WorkshopMetadataClient`（公开 `GetPublishedFileDetails/v1/` 接口，无需 Key 与登录），自动拉取真实工坊标题/简介并比对远端更新时间，标记「工坊有新版」并本地缓存离线可用。
4. **自由挑选制作方案**：在「方案与联机」中支持搜索/勾选本机已安装的任意 MOD 制作与编辑自定义方案。
5. **冲突聚焦对比台**：点击冲突项即可在右侧并排展示冲突 MOD 的大预览图、真实名称、替换效果，提供一键「✓ 保留这个（停用其他冲突 MOD）」。
