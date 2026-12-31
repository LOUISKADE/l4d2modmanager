<p align="center">
  <img src="docs/assets/app-icon.png" width="96" height="96" alt="L4D2 安全屋 MOD 管理器 v3.0 图标" />
</p>

<h1 align="center">L4D2 安全屋 MOD 管理器 · v3.5.6「Safehouse Ops」</h1>

<p align="center">
  面向 <strong>Left 4 Dead 2（求生之路 2）</strong> 的 Windows 桌面 MOD 管理器，支持本地库与 Steam 工坊。<br />
  <strong>由 B站：Louizs 永久免费开源发布</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Version-v3.5.6-C8372D?style=flat-square" alt="v3.5.6" />
  <img src="https://img.shields.io/badge/.NET-10.0%20WPF%20x64-512BD4?style=flat-square" alt=".NET 10 WPF x64" />
  <img src="https://img.shields.io/badge/i18n-zh--CN%20%7C%20en--US-3B82F6?style=flat-square" alt="Bilingual zh-CN / en-US" />
  <img src="https://img.shields.io/badge/Process-No%20Injection-5E9ED6?style=flat-square" alt="No process injection" />
  <img src="https://img.shields.io/badge/Free%20%26%20Open%20Source-B%E7%AB%99%EF%BC%9ALouizs-ECE9E3?style=flat-square" alt="Free and Open Source" />
</p>

## 📥 下载 v3.5.6（Windows 64 位）

**[下载二合一安装包（推荐）](https://github.com/LOUISKADE/l4d2modmanager/releases/download/v3.5.6/L4D2ModManager-Setup-v3.5.6-win-x64-combined.exe)**　不确定选哪个就下这个。双击安装，保留默认的「普通版」，装好后从桌面快捷方式打开。

- **不想安装？** [下载普通便携版](https://github.com/LOUISKADE/l4d2modmanager/releases/download/v3.5.6/L4D2ModManager-Portable-v3.5.6-win-x64.zip)，完整解压后双击 `SafehouseLauncher.exe`。
- **旧版 Windows 上普通版打不开？** 可在二合一安装包里改选「兼容版」，也可以[下载兼容便携版](https://github.com/LOUISKADE/l4d2modmanager/releases/download/v3.5.6/L4D2ModManager-Portable-v3.5.6-win-x64-compat.zip)。

上面三个包选一个就够了。手动安装时，请跳过文件名带 `Update` 的更新包和 `Source code` 源代码。

**建议 3.5.5 用户先升级，再使用退订清理。** 先退出游戏并保存草稿，在管理器内检查更新即可升级主程序。遇到恢复提示时，先退出管理器并备份整个数据目录。

免安装 ZIP 默认和安装版共用当前 Windows 用户的管理器数据（`%LOCALAPPDATA%\L4D2ModManager`）。原来有 `portable_data` 就保留它，原来没有就不要在升级时新建。只复制程序不会带走默认目录里的方案。

[查看全部下载文件和校验值](https://github.com/LOUISKADE/l4d2modmanager/releases/tag/v3.5.6)

## v3.5.6 正式版亮点

- **退订清理会核对文件归属。** 清理工坊包前会核对实际分卷，保留同名前缀的独立 MOD 和归属不明确的文件。
- **保护方案和草稿。** 从备份恢复后再保存，会保留有效备份。编辑方案时，暂时缺失的 MOD 仍保留原选择。主动点「清空」并保存才会移除这些选择。
- **分享和导入更可控。** 每次打开联机包都默认严格校验，下载期间保持同一规则。附带加载顺序超过 500 项时会在导出前提醒，分卷所需空间按实际缺少的文件计算。
- **异常恢复更稳妥。** 损坏的恢复记录会在操作前被拦下。启动时发现上次更新留下的程序备份会提示核对，切换诊断报告时会自动收起原始日志。

### 从旧版本升级还可以使用这些功能

- **工坊原件更新后可以拆包。** 即使更新后的 MOD 不再适合合包，也能核对变更，确认后拆包并使用新版原件。拆包不会用旧文件覆盖工坊的新版本。
- **切账号时保留各自选择。** 管理器会记住合包成员和本地代理对应的原件。选择「从停用开始」后，请核对草稿，再点击「应用到游戏」。
- **缺失原件可以稍后恢复。** 如果曾在关闭本地接管时保留副本，请等工坊重新下载原件，再到「插件与诊断」恢复工坊加载，之后可以重新退订。
- **操作中断后更容易继续。** 取消扫描后仍能保存草稿，配置或文件被外部更改时会重新核对。遇到未完成的操作，请先到「插件与诊断」检查恢复记录。
- **多语言清单更稳妥。** 已删除的旧 MOD 名称不会轻易阻止其他条目的启停。无法确定编码的名称仍需核对，避免改错文件。

<details>
<summary>查看启动方式、账号切换和旧版草稿注意事项</summary>

建议从 `SafehouseLauncher.exe` 启动。它可以在 .NET 主程序尚未打开窗口时给出诊断，并提供本次软件渲染和只读安全模式入口。安装版可从开始菜单打开诊断或安全模式。详见 [启动与恢复指南](docs/COMPATIBILITY-3.6.md) 和 [项目接续](STATUS.md)。

切换 Steam 账号后先点「核对账号配置」，可沿用磁盘启停，或把个人设置载入草稿。游戏文件、实际加载顺序及覆盖补丁仍由同一安装共用。详见 [账号切换和 AG001 复核](docs/REVIEW-3.5.2-rc.3.md)。

优先使用普通版。针对少数旧版 Windows 的早期启动故障，另有需明确选择的兼容构建。普通版保留默认的硬件栈保护，兼容版仅改变当前程序的 CET 标记。两种构建分别匹配更新包。详见 [Windows 启动与升级兼容性](docs/WINDOWS-COMPATIBILITY.md)。

已修正重新启用已移动 MOD 时的排序误报。缺项、意外开启与重排可以分别核对。旧版未应用的草稿若涉及同一工坊编号的单包和分卷，应用前请复查文件名，避免把设置用到另一个实际文件。

</details>

> **防倒卖声明**：本软件由 **B站：Louizs** 永久免费开源发布，绝无付费版、VIP 或卡密。如果你是在闲鱼、淘宝、拼多多或第三方群聊付费购得本程序，请立即申请退款并举报倒卖！

---

### 管理工坊 MOD 时

- 已有的 VPK 放在游戏目录下的 `left4dead2\addons` 或 `left4dead2\addons\workshop` 时，选择游戏目录并刷新即可扫描。管理本地文件不需要重新订阅，文件已丢失时仍需找回原件。
- 启动游戏后等工坊加载完成再进关。若遇到文件冲突警告，先确认提示，加载完成后用鼠标点「完成」。如果退出附加内容页时只剩背景，请切回管理器，在左侧点击「唤回游戏菜单」并确认。
- 游戏会改写 `addonlist.txt`。未登记的本地工坊包有独立筛选项。退出游戏后刷新，核对缺项、重新开启的项目和启用项的相对顺序。选择恢复前请看清预览，保留现状不会改写游戏清单。
- 调整顺序会立即写入清单，游戏重新挂载后可能改变顺序。同名资源请先看冲突页。旧版覆盖包缺少说明时，在 MOD 详情里核对修复入口。修复前会验证来源并备份原件。
- 诊断模式追加控制台记录。运行报告会把游戏拒载、同名冲突、部分资源语法问题和粒子依赖分别指到文件。第三方资源出现告警时可先在草稿中停用一项，再用相同地图对照。

在「插件与诊断 → 软件更新」查看主程序的正式版、下载大小与更新日志。启动约 8 秒后检查是否到期，运行期间每 4 小时检查。自动检查默认开启，关闭后仍可手动检查。同一版本 24 小时内最多自动提醒一次，可以跳过此版本。仅匿名查询公开正式版，不检查开发分支或预发布。

下载并验证签名后，点击「重启并安装更新」才会替换主程序。请先退出游戏，关闭其他实例，处理恢复记录。用户设置、卸载器和 MOD 保持原样。主程序启动失败会尝试还原原版。**在线更新仅更新主程序**；安装或修复 `SafehouseLauncher.exe`、或安装在只读目录（如 `Program Files`）时，请使用官方完整安装包或便携包。遇到人工恢复提示，请先保留整个更新目录和备份。

工坊原件不完整时保留代理。未完成的库事务应先恢复，再应用其他启停或撤销。多个导入条目对同一文件提出相反的启停要求时，会同时标为受阻并保留本机状态。生成材质补丁以前请先应用或放弃草稿。旧日志无法证明暂存文件归属时，程序保留文件供人工核对。

工坊缓存合并、合集归属、下载失败回执和旧稿覆盖确认已经加固。冲突搜索无匹配时显示完整报告的待处理数。单独的内存峰值只作风险提示。试用时请使用单独的游戏样本与数据目录。

1. 把便携包完整解压到新目录，保留全部程序文件，启动 `SafehouseLauncher.exe`。环境变量 `L4D2MODS_DATA_DIR` 优先于便携目录。首次扫描只读游戏目录，点击应用、安装、生成补丁等操作仍会写入所选游戏。
2. 在“插件与诊断”核对游戏目录。工坊自动查询默认关闭，手动同步仍可用。默认导出的诊断摘要和 ZIP 不含原始日志、个人路径、账号和 MOD 名称。完整报告需要另行确认。
3. 用 `Ctrl+1` 至 `Ctrl+5` 切换页面，`Ctrl+K` 查找 MOD 或命令。`Ctrl+F` 搜索当前页面，模组列表聚焦时按空格切换草稿。`F6` 可切换列表与详情，在窄屏上可跳转到冲突矩阵、导出选项。首页分别显示磁盘与草稿启用量，底部可检查本次变更。
4. 导入前核对缺件、版本差异和受阻项。导入后查看文件、启停、顺序及规则回执。加载顺序与规则是后续步骤，撤销最近一次配置写入不会删除 MOD 或补丁。
5. 遇到中断先退出游戏，在诊断页检查恢复记录。若文件已由外部编辑，程序保留现场。不要在恢复前删除备份、快照或程序数据目录。

## 界面实机预览

以下为 RC3 的界面示例，主题总览另标历史版本。RC4 的验证范围与性能数据见上一版记录。

> **历史参考 · v3.3.0 的 16 套主题总览**（真实 WPF 离屏渲染，涵盖圆角、边框、3D 斜面、硬偏移投影、双线内框、排印字体、顶栏与画布微纹理全维度重构）：
>
> ![16 套结构级设计风格主题总览](docs/screenshots/16-themes-v3.3-showcase.png)

> 核心工作台实机画面（1360×820），涵盖 Safehouse（暖炭）与 CEDA（冷石板）双同构主题、隐私模糊模式、3 方冲突混搭矩阵与全局命令面板。

| 首页 · 草稿差异与配装方案 | 附加内容库 · 筛选和待应用操作 |
| :---: | :---: |
| ![首页方案](docs/screenshots/01-safehouse-home.png) | ![附加内容库](docs/screenshots/02-safehouse-library.png) |

| 冲突混搭工作台 · 3 方矩阵与无损补丁回执 | 隐私模式（CEDA 主题 · 8px 糊化 + Alt 揭示） |
| :---: | :---: |
| ![冲突混搭矩阵](docs/screenshots/03-safehouse-conflicts.png) | ![CEDA 隐私模式](docs/screenshots/07-ceda-library-privacy.png) |

| 联机分享 · 离线包打包与拖放收包向导 | 全局命令面板（`Ctrl+K`） |
| :---: | :---: |
| ![联机分享](docs/screenshots/04-safehouse-share.png) | ![命令面板](docs/screenshots/08-safehouse-command-palette.png) |

---

### 小窗口和大字号

在 780×520、140% 字号下，资源选择按类型分组。展开覆盖清单后，底部仍保留取消和确认操作。

| 冲突资源选择 | 覆盖前核对文件 |
| :---: | :---: |
| ![紧凑窗口选择](docs/screenshots/10-compact-matrix.png) | ![确认补丁](docs/screenshots/11-compact-review.png) |

### 导入结果

回执单独列出本轮真实写入、复用和后续规则处理结果。关闭回执不重新执行导入。

![导入回执](docs/screenshots/09-import-receipt.png)

## 核心特性

集全局实时自定义字体缩放（85%–140%）、窗口拉伸自适应与自动换行、实时中英双语切换、僵尸进程免疫检测、多 Part 战役地图分 P 折叠、非 VPK 压缩包智能识别与白名单、16 套结构级独立设计风格主题、跨主题自定义背景图、工坊本地化硬链接免热加载、外观/音效 VPK 合包加速、对象中心 3 方冲突混搭与联机分享短码/合集导入于一体。

### 0. v3.5.0 自定义字体缩放、窗口自适应排版、顶栏版本号与编码加固
- **窗口标题末尾完整语义版本号 & 顶栏光学对齐**：主窗口标题、自定义标题栏、托盘提示与防倒卖署名徽章统一从程序集元数据动态读取完整语义版本号（如 `v3.5.0`），并重构顶栏中英排版基线与光学居中，按字号调整间距。
- **全局实时自定义字体大小（85%–140%）**：新增 `FontScaleService` 与 5 档快捷预设 + 5% 精细滑块，支持 `Ctrl++` / `Ctrl+-` / `Ctrl+0` 快捷键与 `Ctrl+K` 命令面板实时无闪烁缩放全站字号、行高与顶栏高度并自动持久化。
- **拉伸窗口字体自动换行与全页 UI 自适应**：最小窗口降至 `780×520`，按视口宽度与字体比例动态驱动导航栏宽度、指标网格列数、方案/主题卡片宽度、附加内容详情抽屉宽度、冲突混搭矩阵列宽与诊断/联机分享页单双列自动折叠，窄屏与大字号下按内容换行或滚动。
- **运行环境就绪状态面板**：将诊断页旧的内部 `D / P / R` 探针卡片升级为面向玩家的 4 项中英双语实时体检（`L4D2` 游戏目录与写权限、`NTFS` 硬链接免热加载支持、`STEAM` 工坊接口运行库与客户端状态、`ENGINE` SQLite v4 索引与进程检测）。
- **严格 BOM 编码解析与防乱码写回保护**：加固 `AddonListReader` / `AddonListEditor`，对 UTF-8 BOM / UTF-16LE / UTF-16BE 统一启用严格解码校验（拒绝静默字符替换与 UTF-32 误判），写回阶段遇到不受支持或损坏编码 fail-closed 拦截，减少误改原有启停配置的风险。

### 0.1 v3.4.0 真实玩家痛点专项升级 & 实时中英双语
- **僵尸进程免疫检测（Module A）**：放弃仅按进程名判断的初级方式，改用只读 Win32 API（`GetExitCodeProcess` + `WaitForSingleObject(0)` + 线程数为 0 三重校验）自动过滤系统未回收的已退出僵尸 `left4dead2.exe` PID，并在诊断页清晰展示已忽略的僵尸 PID 提示，彻底解决「Steam 认为游戏已关闭、管理器却误锁冲突页只能重启电脑」问题。
- **多 Part 战役地图分 P 折叠（Module B）**：自动识别并折叠 `Part 1/2/3`、`P1/P2`、`(1/3)` 等同战役分 P 地图间的贴图/模型/音效同源重叠（保守安全守卫：自动归组绝不静默静音不同内容的玩法脚本，需用户显式点击「同地图分P」确认才折叠；武器/人物包因无地图标记不受误判），支持一键展开查看或手动「同地图分P / 取消同地图分P」微调。
- **非 VPK 工坊分发压缩包识别与白名单（Module C）**：内置轻结构文件头嗅探器（ZIP 校验中央目录、7z/RAR/GZIP/XZ 魔数与封装头校验、拦截 HTML 404/截断 ZIP/纯文本与标准 VPK 魔数坏包），对 L4N 等通过工坊分发 `.vpk` 外壳的压缩包给出琥珀提示与一键「加入白名单 / 移出白名单」，加白后跳过坏包告警并隐藏误导性退订按钮；且白名单随文件变化自动过期（若更新为正常 VPK 或真正损坏则立即解除豁免）。
- **实时中英双语切换（Module D）**：新增 `Strings.zh-CN.xaml` / `Strings.en-US.xaml` 固定槽位 `[6]` 热切换引擎，在诊断页或 `Ctrl+K` 随时一键切换 `简体中文 / English` 零闪烁生效并持久化，覆盖全部主界面、MOD 效果分析、冲突矩阵、16 套主题画廊与正版署名水印。
- **WPF 焦点样式稳定性加固（HF-01）**：将 `Style.FocusVisual.Ring` 上提至 Slot 0 全局基础词典并全项目改用 `DynamicResource`，彻底修复切换自定义壁纸 / 主题 / 语言触发 `FocusVisualStyle = DependencyProperty.UnsetValue` 弹窗报错；未捕获 UI 异常自动落盘完整堆栈至 `<DataRoot>/logs/ui-unhandled.log`。

### 1. 「Safehouse Ops」16 套结构级独立设计风格主题、防倒卖署名守护与跨主题自定义背景（v3.3.0 全面重构）
- **16 套结构级独立设计体系（彻底告别换色感，全项 WCAG AA+）**：保留 **Safehouse（暖炭暗色）** 与 **CEDA（0px 冷石板青标蓝图）**，携手 [VibeHub 设计风格图鉴](https://vibe-hub.org/topics/design) 全面重构 **14 套深/浅色设计风格主题**（现代简约 0px 纯白发丝线、Notion 暖米文档工作区、玻璃拟态深海极光冰透卡、新粗野 2px 纯黑粗框与实心硬偏移投影、瑞士排版 4px 瑞士红结构条与建筑网格、杂志编辑全站衬线报刊双栏线、终端极客全等宽磷光绿与扫描线、日式侘寂和纸叠层双框、装饰艺术午夜蓝金双线菱格、赛博朋克青框品红霓虹错位底板、复古桌面 Win95 深蓝顶栏与真实 2px 3D 灰斜面、博朗功能炭黑仪表与亮橙 LED 扬声器微孔、孔版印刷钴蓝油墨框与珊瑚红错版套印硬影、黏土拟态 22–26px 膨润软垫与四层枕边）；每套主题均独立驱动几何圆角、边框、3D 斜面、硬偏移投影、双线内框、标题栏、侧栏激活态、字体体系与零 `Effect` 矢量画布微纹理，通过 **304/304 项严格 WCAG 对比度自动化校验**，支持诊断页 4×4 迷你窗口架构画廊与 `Ctrl+K` 瞬切零闪烁。
- **永久免费开源防倒卖守护（`AppAttributionGuard`）**：采用位置轮转 XOR 掩码字节表（IL/BAML 零明文）+ 运行时 SHA-256 摘要自检 + 程序集版权元数据核验 + 启动视觉树双水印（左侧栏底部与工作区右下角「永久免费开源 · B站：Louizs」）校验 + `.NET 10 ReadyToRun` 本地化原生编译；零杀毒软件误报，如遇二改篡改或隐藏水印将自动拉起不可关闭的正版防骗警告横幅。
- **跨全主题通用自定义背景图片**：支持导入本地 `PNG / JPG / WEBP / BMP`（前置帧元数据安全校验：32 MB / 24 MP / 10:1 宽高比上限、只缩不放防内存放大），自动托管至 `backgrounds/` 并采用相对路径持久化（便携模式跨盘符迁移无缝保留）；切换任意深浅主题时自动联动融合遮罩与卡片/侧栏半透明通透度（`0.65–1.00`，`100%` 真正不透明含玻璃拟态），内置零 WPF `Effect` 的后台异步 CPU 两趟盒式柔化模糊、3 种铺放模式、防抖落盘与写盘失败原子回滚。
- **全项目 0 `Effect` 与 DPI 发丝线补偿**：摒弃模糊阴影与背景纹理，采用多层零模糊 Elevation 描边与 `1.0 / dpiScale` 动态物理 1px 发丝线（100% / 125% / 150% / 200% DPI 粗细一致），并自动响应 Windows「关闭动画」辅助设置。

### 2. 隐私降噪与 48 MB 异步缩略图管线
- **三种预览模式**：`彩色` / `柔和（默认，45% 压暗、悬停淡出）` / `隐私（8px 线性原生糊化，按住 Alt 临时看清）`，直播、录屏或公共场合浏览大型二次元/自定义 MOD 库不翻车。
- **后台异步 LRU 缓存**：48 MB 字节预算 LRU + DPI 自动分档（`128 / 256 / 512 px`）+ 滚动期 LIFO 优先解码，流畅承载数百至上千项 VPK。

### 3. 对象中心「3 方冲突混搭矩阵」与无损覆盖补丁
- **按游戏对象聚合并拆分资源类别**：例如多个 AK-47 / MAC-10 模组冲突时，自动拆分 **模型 / 贴图 / 音效 / 脚本** 矩阵行，清晰查看「最终效果」配方条，支持混搭「A 的模型 + B 的音效 + C 的贴图」。
- **无损独立补丁 + 单条撤销**：提取所选胜出文件生成独立高优先级补丁 `_00_l4d2mods_override.vpk`（绝不修改原版 VPK），并在回执中支持**单条规则即时撤销**与全部清除。
- **三级风险分档与运行锁定**：`SafeCosmetic` 免弹窗秒生效、`ModelCaution` 精简确认、`BlockedLogic`（如 VScript 玩法脚本）禁止强行混盖并说明原因；游戏运行中自动锁定写入。

### 4. 四大核心突破与运维工具（v3.1.0 新增）
- **工坊本地化免热加载（NTFS 硬链接代理）**：把已启用的工坊 VPK 以 NTFS 硬链接映射至 `addons\_lm_<id>.vpk`，减少重复热加载，无法硬链接时可能回退为复制；内置 Win32 文件索引变更感知、自动跳过坏占位包与一键 100% 还原。
- **优先级守恒 VPK 智能合包 + 32 位内存体检**：按 `addonlist.txt` 优先级将纯外观/音效/模型小包流式合并为顺序大包 `_02_l4d2mods_bundle_*.vpk`（硬排除地图/脚本，且自动跳过与未合包 MOD 共享路径的小包以严格保持优先级）；零额外 I/O 评估 L4D2 32 位地址空间风险与超大贴图。
- **一键智能解决安全冲突 + 加载顺序管理**：支持按「加载顺序高位优先 / 专项小包优先」单次原子打包全部安全贴图/音效冲突（共享依赖字节冲突自动拦截并告警），并支持列表直接上移/下移/置顶调整 `addonlist.txt` 顺序。
- **联机配置分享 v2 / 短分享码 / Steam 合集导入**：支持 `L4D2M1:...` 紧凑短分享码（含工坊 ID、加载顺序与混搭规则，编解码对称安全上限校验）、粘贴 Steam 创意工坊合集链接一键解析、Steamworks 批量订阅与「免订阅本地即玩（`_share_` 代理）」。
- **SQLite Schema v4 热缓存与全隔离卸载器**：未变化且缓存有效的项目可复用扫描索引；零 `cmd.exe` 字符串拼接白名单独立卸载器 `Uninstall.exe`；启动参数管理器（`-novid` / `-console` / `-high` / `-lv` / 诊断日志）与 PCL2 风格崩溃诊断。
- **工坊元数据同步容灾升级（v3.2.1）**：内置官方双 HTTPS 节点自动容灾（`api.steampowered.com` 无代理直连超时时自动切换蒸汽平台官方 HTTPS 节点 `api.steamchina.com` 并会话级记住可用节点，同时覆盖合集解析）、连接池自动刷新、单批缩小重试、已下架条目 24h 负缓存及用户可选的后台同步。

### 5. 草稿优先、操作快照与崩溃诊断
- **悬浮 Pending Dock（`Ctrl+S`）**：方案切换与 MOD 启停先进入草稿，展开清单逐项审阅，确认后原子写入 `addonlist.txt` 并保留操作日志与快照，支持**一键撤销上次写入**与启动异常恢复体检。
- **全局命令面板（`Ctrl+K`）与快捷键**：支持 `Ctrl+K` 瞬搜页面/动作/MOD、`Ctrl+F` 搜索库、`F5` 刷新、`F9` 启动游戏、`Space` 切启停、`Esc` 逐层关模态。
- **联机分享包（`.l4d2pack` / `.l4d2mods.json`）**：窗口任意位置拖入即预检（复用 / 复制 / 下载 / 版本差异拦截 + 多卷磁盘空间预估），导出时推荐「仅影响全员的 MOD」减少冗余体积。
- **便携模式与安全卸载**：如果希望新副本独立存储，可在首次运行前于主程序同级新建 `portable_data`。这会切换存储位置，旧数据不会自动迁移。独立卸载器 `Uninstall.exe` 默认保留用户方案与备份。
- **安全屋插件舱与崩溃诊断**：支持 VMT 模型材质 `LightmappedGeneric` 自动修复与联机配置开关；后台监控游戏内存与异常退出，生成可读崩溃结论并支持一键导出诊断报告。

---

## 下载、安装与首次运行（SmartScreen 指引）

| 文件 | 适用场景 |
| --- | --- |
| `L4D2ModManager-Setup-v3.5.6-win-x64-combined.exe` | **二合一安装版（推荐）**：默认选择普通版，仅旧系统确认存在 CET 兼容问题时手动选择兼容版 |
| `L4D2ModManager-Setup-v3.5.6-win-x64.exe` | **标准安装版**：向导安装、自动创建开始菜单与桌面快捷方式，支持控制面板卸载 |
| `L4D2ModManager-Portable-v3.5.6-win-x64.zip` | **绿色便携版（普通）**：解压即用，内置 `SafehouseLauncher.exe`、`L4D2Mods.Desktop.exe` 与安全卸载器 `Uninstall.exe`；默认使用本机数据目录 |
| `L4D2ModManager-Portable-v3.5.6-win-x64-compat.zip` | **绿色便携版（旧系统兼容）**：针对部分旧 Windows 早期运行时 CET 故障，仅在普通版无法启动时选用 |
| `L4D2Mods.Desktop.exe` | 独立单文件可执行程序（自包含 `.NET 10` ReadyToRun，无需额外安装运行时） |
| `L4D2ModManager-Update-v3.5.6-win-x64.zip` | 主程序签名在线更新包（普通版，供已安装 V1 签名更新客户端使用） |
| `L4D2ModManager-Update-v3.5.6-win-x64-compat.zip` | 主程序签名在线更新包（旧系统兼容版） |
| `SHA256SUMS.txt` | 全部发布成品的 SHA-256 校验清单 |

### Windows SmartScreen 首次运行说明
本项目为个人开源免费工具，暂未购买商业代码签名证书。Windows Defender SmartScreen 首次运行时可能会弹出「Windows 已保护你的电脑」蓝色提示：

1. 在发布页下载 `SHA256SUMS.txt`，在 PowerShell 中核对本地文件校验值完全一致：
   ```powershell
   Get-FileHash -Algorithm SHA256 .\L4D2ModManager-Setup-v3.5.6-win-x64-combined.exe
   ```
2. 确认哈希一致后，在 SmartScreen 弹窗中点击 **「更多信息」→「仍要运行」** 即可。

---

## 安全边界与非官方声明

- **实际操作范围**　管理器通过系统接口检查游戏进程，不向游戏进程注入代码。启停与排序会修改 addonlist.txt，插件可修改 CFG、创建补丁 VPK、硬链接或副本。确认退订后可能删除对应工坊文件。请先备份，不对第三方 MOD、服务器策略或反作弊结果作保证。
- **网络与隐私**　工坊自动同步默认关闭，软件正式版检查默认开启，两者各有独立开关。版本检查通过 HTTPS 匿名读取 GitHub 的公开发布信息，GitHub 能看到来源 IP 和常规请求头。检查不发送 Steam 账号、MOD 清单或本机目录。主动同步、读取合集、下载、账号操作和开启工坊自动同步会向相应服务发起请求。完整诊断包可能包含日志、路径和 MOD 名称，请先核对。
- **只读扫描保护**：目录发现、增量索引与冲突分析路径对游戏目录严格零写入。
- **非官方声明**：本项目为独立社区开源工具，与 Valve Corporation 无任何官方隶属、背书或合作关系；*Left 4 Dead 2* 与 *Steam* 商标归 Valve Corporation 所有。详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

---

## 从源码构建与测试

### 环境要求
- 当前仍受支持并安装适用更新的 Windows x64。旧系统及不同安装方式的限制见 [兼容说明](docs/WINDOWS-COMPATIBILITY.md)。
- PowerShell 7（测试和打包脚本使用 `pwsh.exe`）
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（`global.json` 锁定 `10.0.405`，与锁文件中的 ILLink 10.0.16 对齐）
- 可选：[Inno Setup 6](https://jrsoftware.org/isinfo.php)（仅用于打包 `Setup.exe` 安装程序）

### 开箱编译与全量测试（无需 `steam_api64.dll`）

```powershell
# 1. 锁定依赖还原
dotnet restore L4D2Mods.sln --locked-mode

# 2. UI 静态规范严检（Token 同构、0 Effect、0 硬编码色值、0 Emoji、命令契约）
pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict

# 3. Release 构建与隔离自动化测试（写入使用隔离目录，发现路径测试可能只读枚举本机 Steam 安装）
dotnet build L4D2Mods.sln -c Release --no-restore
dotnet test --project tests/L4D2Mods.Tests -c Release --no-build
dotnet test --project tests/L4D2Mods.Desktop.Tests -c Release --no-build
```

### 生成本地候选程序

在新的输出目录执行。项目已指定 Windows x64 自包含模式。构建原生启动器需要 Zig 0.14.1，在当前终端指定 `SAFEHOUSE_ZIG` 或把 zig.exe 放入 PATH。普通解决方案构建和 .NET 单元测试不需要 Zig。

~~~powershell
$out = Join-Path $PWD "artifacts\candidate"
pwsh -NoProfile -File tools/Publish-Desktop.ps1 -OutputDirectory $out
pwsh -NoProfile -File tools/Publish-Desktop.ps1 -OutputDirectory $out -Compatibility -LauncherExe "$out\win-x64\SafehouseLauncher.exe"
pwsh -NoProfile -File tools/Test-LauncherCheck.ps1 -Launcher "$out\win-x64\SafehouseLauncher.exe" -WorkRoot "$out\qa"
# 二合一。单独编译某一版时仅传其对应的 SourceDir，省略 CompatSourceDir。
ISCC.exe "/DSourceDir=$out\win-x64" "/DCompatSourceDir=$out\win-x64-compat" installer/L4D2ModManager.iss
~~~

安装时写入所选主程序、原生启动器、独立卸载器、许可和第三方声明。编译安装器需要 PowerShell 7.4+。两个目标共用同一次构建的原生启动器，版本源、离线打包及校验步骤见 [启动器独立发行约定](docs/LAUNCHER-PACKAGE.md)。免安装包默认不附带 `portable_data`，沿用现有数据位置。勿附带 PDB、测试结果、配置和签名密钥。当前候选不含 Valve 的 `steam_api64.dll`。使用真实 Steamworks 账号操作需要已获授权的兼容运行库和已登录的客户端。可参考 [Steamworks SDK](https://partner.steamgames.com/)。源工程检测到本地原生 DLL 时可能随发布嵌入。分发前须另行核对授权。

---

## 仓库结构

```text
src/
  L4D2Mods.Core            纯领域模型、效果/对象识别与边界接口（net10.0）
  L4D2Mods.Infrastructure  Steam 定位、VPK/KV 读取、SQLite 索引、冲突分析、覆盖补丁、联机包与事务恢复
  L4D2Mods.Desktop         WPF v3.5「Safehouse Ops」桌面端（自定义字体缩放、自适应排版、实时中英双语、16 套结构级主题、防篡改署名守护、自定义背景、异步缩略图、混搭矩阵、命令面板）
  L4D2Mods.Uninstaller     独立白名单安全卸载器（Uninstall.exe）
tools/
  L4D2Mods.Probe           命令行只读诊断与运维探针
  verify-ui.ps1            UI 静态门禁检查脚本（Draft / Strict）
installer/                 Inno Setup 6 安装包脚本
tests/
  L4D2Mods.Tests           Core + Infrastructure + 协调器测试
  L4D2Mods.Desktop.Tests   WPF STA、字体缩放/自适应排版、双语切换、16 主题结构差异/WCAG/内存回归、防篡改水印、自定义背景、焦点样式热切、DPI、缩略图 LRU、混搭矩阵与离屏渲染测试
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源；第三方组件归属与非官方声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
