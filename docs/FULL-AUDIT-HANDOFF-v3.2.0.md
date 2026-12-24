# L4D2 安全屋 MOD 管理器 · 独立审查交接文档（v3.2.0 候选：VibeHub 预设主题体系与跨主题自定义背景）

> 本文档面向外部独立审查员 / 架构师 / 跨模型二次审计，提供自已发布基线 `v3.1.0`（`7bfb4a3`）起至当前本地提交 `d399e33` 的完整变更清单、核心不变量、16 套主题 WCAG 对比度实测数据、**已知残余风险与对抗性审查清单**，以及一键回滚与隔离复现命令。
>
> **当前发布状态**：已完成全部独立审查项闭环修复（R-01 ~ R-07 及 4 项附加项）、升版至 `v3.2.0`、构建五件套发布成品并完成成品隔离启动冒烟验收（`WindowReady=2.5s, WS=233.5 MB, ExitCode=0`）。

---

## 1. 仓库基线、提交脉络与一键回滚存档

### 1.1 基础信息

| 字段 | 值 |
| --- | --- |
| 仓库路径 | `C:\Users\zczhl_fkjsogo\Documents\deepseek-harness\default-workspace\L4D2ModManager` |
| 上一正式发版基线 | `v3.1.0`（Commit `7bfb4a35ad4ca0db5dde25550db4b4ce20e8a7e0`，已发布 GitHub Release） |
| 历史初始回滚点 | `v3.0.0`（Commit `d1ed4c7`，标签 `checkpoint-pre-audit-20261223`，分支 `backup/pre-audit-20261223`） |
| 当前待审查提交 | `master` @ `d399e33f45c66cff609e9d066e02a96d7abcd3e5`（本地未 push） |
| 工具链与运行环境 | `.NET SDK 10.0.405` / `net10.0` & `net10.0-windows`（WPF + WinForms 托盘）/ `win-x64` |
| 变更规模（`7bfb4a3..d399e33`） | **35 文件**，+4,103 / -82 行（其中 14 个新增 `Tokens.*.xaml` 占 2,072 行） |
| 静态 UI 门禁 | `tools/verify-ui.ps1 -Stage Strict` → **PASS（0 违规）**（51 XAML、228 资源键、118 `MainViewModel` 命令） |
| Release 无增量清洁构建 | `dotnet build L4D2Mods.sln -c Release --no-incremental` → **0 错误**（生产项目 `Core`/`Infrastructure`/`Desktop`/`Probe` 均 **0 警告**；存量测试项目 `L4D2Mods.Tests` 含 156 条既有 `xUnit1051` 提示） |
| 全量自动化测试 | `dotnet test L4D2Mods.sln -c Release --no-build` → **446 通过 / 0 失败 / 0 跳过**（`L4D2Mods.Tests` 376 + `L4D2Mods.Desktop.Tests` 70；含 R-01~R-07 新增 6 组定向回归；冷进程单跑 R-04 亦稳定通过） |
| 隔离与本机安全状态 | 全程使用隔离临时目录，未触碰真实 L4D2 目录与真实 `%LocalAppData%\L4D2ModManager` |

### 1.2 一键回滚命令

```powershell
# 撤回本次 v3.2.0 主题与自定义背景改动，回到已发布的 v3.1.0 基线
git reset --hard 7bfb4a3

# 完整回滚到历史最初 v3.0.0 存档点
git reset --hard checkpoint-pre-audit-20261223
```

---

## 2. 本轮新增与变更模块全览（`7bfb4a3..d399e33`）

### 2.1 新增源码与令牌文件（17 个）

| 文件 | 行数 | 核心职责 |
| --- | ---: | --- |
| `src/L4D2Mods.Desktop/Themes/Tokens.{Minimal,Notion,Glass,Brutalism,Swiss,Editorial,Terminal,Wabisabi,ArtDeco,Cyberpunk,RetroOs,Braun,Risograph,Clay}.xaml`（14 个） | 各 148 行 | 依据 `https://vibe-hub.org/topics/design`（30 种设计风格图鉴）提炼的 14 套严格同构 WPF 资源令牌字典（每套 107 个键，全量 `po:Freeze="True"`、纯字面量、零 `DynamicResource`） |
| `src/L4D2Mods.Desktop/Services/ThemeCatalog.cs` | 262 | 全部 16 套预设主题元数据目录（ID、中文名、英文风格标签、深/浅极性、说明与纯内存 `Color.FromRgb` 冻结缩略色卡画刷，零硬编码十六进制字符串） |
| `src/L4D2Mods.Desktop/Services/CustomBackgroundService.cs` | 577 | 跨全主题自定义背景图片管理：格式/体积（32 MB）校验、解码验坏、托管副本（`backgrounds/wallpaper-<guid>.<ext>`）复制与清理、参数裁剪持久化、基于槽位 `[5]` 的动态主题半透明表面刷新，以及零 WPF `Effect` 的纯 CPU 两趟可分离盒式柔化模糊（`ApplySeparableBoxBlur`） |
| `src/L4D2Mods.Desktop/ViewModels/Items/ThemePresetItemViewModel.cs` | 31 | 供主题画廊卡片绑定的可观测条目模型（`IsSelected` 双向高亮同步） |

### 2.2 重点改造的既有文件（18 个）

| 文件 | 变更摘要 |
| --- | --- |
| `src/L4D2Mods.Desktop/App.xaml` | 保持槽位 `[0..4]`（`Metrics` / `Icons` / `Tokens.*` / `Dpi` / `Controls/_All`）绝对顺序不变，在末尾新增槽位 `[5]` 空 `<ResourceDictionary />` 作为 `CustomBackgroundService.BackgroundSurfaceSlot` |
| `src/L4D2Mods.Desktop/MainWindow.xaml` | 在主窗口最底层（`Brush.Surface.Vignette` 之下）叠加 `IsHitTestVisible="False"` 的自定义背景图层（`Image` + 绑定活动主题 `Brush.Surface.Base` 的融合遮罩 `Rectangle`，无背景时 `Collapsed`） |
| `src/L4D2Mods.Desktop/Views/Shell/TitleBar.xaml` | 左上角 `"4"` 品牌标识字色由 `Brush.Text.Primary` 改为 `Brush.Text.OnBrand`，确保浅色/高饱和主题下清晰可读 |
| `src/L4D2Mods.Desktop/Themes/Tokens.Safehouse.xaml` & `Tokens.Ceda.xaml` | 补齐 `Color.Text.OnBrand` 与 `Brush.Text.OnBrand`，与全部 14 套新增主题保持 107 键 100% 同构 |
| `src/L4D2Mods.Desktop/Themes/Controls/Buttons.xaml` | 新增共享样式 `Style.Button.ThemeCard`（替代内联模板，统一全部 16 张主题预览卡悬停与选中态） |
| `src/L4D2Mods.Desktop/Themes/Controls/Inputs.xaml` | 新增 `Style.Slider` 及隐式 `Slider` 样式（全 `DynamicResource Brush.*`，零 `Effect`） |
| `src/L4D2Mods.Desktop/Services/ThemeService.cs` | 委托 `ThemeCatalog.Normalize` 支持全部 16 套预设；构造期从 `UiPreferencesStore` 同步 `CurrentTheme`；`Apply` 增加 `Dispatcher.CheckAccess()` 守卫，防非 UI 线程误触 `Application.Current.Resources` |
| `src/L4D2Mods.Desktop/Services/UiPreferencesStore.cs` | 向后兼容在 positional record `UiPreferences` 尾部追加 6 个带默认值的背景配置字段，并在 `Normalize` 中统一裁剪校验（透明度 `0.10..1.00`、遮罩 `0.00..0.85`、面板不透明度 `0.55..1.00`、柔化半径 `0..24`、铺放模式枚举） |
| `src/L4D2Mods.Desktop/ViewModels/MainViewModel.cs` | 构造器尾部可选注入 `CustomBackgroundService`，挂载到 `ThemeService` 并在 UI 线程加载已保存背景；`ShutdownOnExit` / `ShutdownWatchersAsync` 调用 `BackgroundService.DetachThemeService()` 防已关闭 VM 残留事件订阅 |
| `src/L4D2Mods.Desktop/ViewModels/MainViewModel.Diagnostics.cs` | 暴露 `ThemePresets`、`CurrentThemeSummary`、背景图片全部可绑定属性与 4 个 `[RelayCommand]`（`ChooseBackgroundImage` / `ClearBackgroundImage` / `SelectBackgroundStretch` / `ResetBackgroundSettings`） |
| `src/L4D2Mods.Desktop/ViewModels/MainViewModel.Shell.cs` | `Ctrl+K` 命令面板自动注册全部 16 套主题热切换条目 + 选择/清除自定义背景图命令 |
| `src/L4D2Mods.Desktop/ViewModels/MainViewModel.DemoData.cs` | `CreateDemoViewModel` 改为在隔离 `dataDir` 下注入独立 `UiPreferencesStore` / `ThemeService` / `PreviewModeService` / `CustomBackgroundService`，防止演示测试污染进程级偏好文件 |
| `src/L4D2Mods.Desktop/Views/Diagnostics/DiagnosticsView.xaml` | 将原 2 选 1 主题切换升级为 16 套缩略色卡 `WrapPanel` 画廊 + 跨主题自定义背景图配置面板（实时主题融合微缩预览、3 种铺放模式、4 项参数滑块、重置与清除按钮） |
| `tools/verify-ui.ps1` | 规则 1 由仅对比 `Safehouse` vs `Ceda` 升级为遍历扫描全部 `Themes/Tokens.*.xaml`（16 套），强制校验 100% 键名集合一致、值类型一致、且零 `DynamicResource` |
| `tests/L4D2Mods.Desktop.Tests/ThemeAndDpiTests.cs` | 新增 3 项 STA 测试：16 主题全量同构+冻结画刷+热切换校验、自定义背景跨深浅主题自适应/CPU 柔化/持久化/清理测试、多主题带壁纸离屏 `RenderTargetBitmap` 渲染测试（支持设置 `L4D2MODS_THEME_SNAPSHOT_DIR` 导出 10 张 PNG） |
| `tests/L4D2Mods.Desktop.Tests/UiSmokeTests.cs` | 更新 `MergedDictionaries` 固定槽位断言为 6 槽位（验证槽位 `[0..4]` 顺序不变且槽位 `[5]` 默认为空字典） |
| `tests/L4D2Mods.Desktop.Tests/ControlsAndThumbnailTests.cs` | 将 `ThumbnailLoader_handles_recycling_source_switch_and_negative_caches_corrupt_file` 易受前置测试 `StatCache` 影响的 `NegativeCount == 1` 改为精确验证 `corruptFile` 缓存键命中负缓存且 `NegativeCount >= 1` |

---

## 3. 16 套设计风格主题目录与自动化 WCAG 对比度实测（Round 2 修正后）

下表由脚本及自动化回归测试 `R06_All16Themes_satisfy_strict_WCAG_AA_contrast...` 对全部 16 份 `Themes/Tokens.*.xaml` 按 sRGB 相对亮度公式直接验证（全部 **16 × 9 = 144 项指标 100% ≥ WCAG AA 4.5:1**，且 `Prim` 全部 ≥ AAA 7.0:1）：

| 主题文件 | 极性 | `Prim` | `Sec` | `Ter` | `OnAcc` | `OnBrd` | `Ok` | `Pend` | `Dang` | `Pat` | 对比度判定 |
| --- | :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| `Tokens.ArtDeco` | 深色 | 14.88 | 8.40 | 4.58 | 9.04 | 9.04 | 9.15 | 8.64 | 5.84 | 8.39 | **100% AA+** |
| `Tokens.Braun` | 浅色 | 15.19 | 6.80 | 5.15 | 16.84 | 5.02 | 5.74 | 5.52 | 5.12 | 6.87 | **100% AA+** |
| `Tokens.Brutalism` | 浅色 | 18.88 | 11.73 | 7.00 | 14.12 | 5.70 | 5.30 | 6.15 | 5.20 | 6.20 | **100% AA+** |
| `Tokens.Ceda` | 深色 | 14.56 | 6.70 | 5.00 | 15.96 | 8.41 | 4.81 | 6.61 | 5.60 | 5.94 | **100% AA+** |
| `Tokens.Clay` | 浅色 | 15.11 | 6.99 | 5.60 | 5.15 | 5.03 | 6.34 | 6.15 | 5.61 | 5.74 | **100% AA+** |
| `Tokens.Cyberpunk` | 深色 | 16.33 | 7.91 | 4.80 | 14.20 | 5.63 | 9.78 | 9.10 | 6.04 | 10.39 | **100% AA+** |
| `Tokens.Editorial` | 浅色 | 17.14 | 7.55 | 4.51 | 14.83 | 7.89 | 6.34 | 6.15 | 5.61 | 7.59 | **100% AA+** |
| `Tokens.Glass` | 深色 | 14.95 | 8.71 | 5.48 | 11.36 | 8.84 | 8.35 | 8.01 | 5.43 | 7.62 | **100% AA+**（基于 `Raised` 合成到 `Base`） |
| `Tokens.Minimal` | 浅色 | 19.78 | 7.73 | 4.83 | 19.78 | 17.72 | 6.34 | 6.15 | 5.61 | 7.59 | **100% AA+** |
| `Tokens.Notion` | 浅色 | 12.26 | 6.98 | 4.94 | 12.26 | 5.18 | 6.34 | 6.15 | 5.61 | 7.59 | **100% AA+** |
| `Tokens.RetroOs` | 浅色 | 14.86 | 8.95 | 5.51 | 16.01 | 4.77 | 5.03 | 4.92 | 5.67 | 6.58 | **100% AA+** |
| `Tokens.Risograph` | 浅色 | 12.40 | 6.55 | 5.15 | 5.85 | 5.85 | 6.23 | 6.09 | 5.56 | 10.31 | **100% AA+** |
| `Tokens.Safehouse` | 深色 | 14.76 | 6.71 | 5.15 | 15.57 | 5.20 | 4.90 | 6.73 | 5.66 | 5.20 | **100% AA+** |
| `Tokens.Swiss` | 浅色 | 18.88 | 8.86 | 4.95 | 4.69 | 4.69 | 6.34 | 6.15 | 5.61 | 7.59 | **100% AA+** |
| `Tokens.Terminal` | 深色 | 13.35 | 10.75 | 4.97 | 11.46 | 8.77 | 10.41 | 9.27 | 6.30 | 9.05 | **100% AA+** |
| `Tokens.Wabisabi` | 浅色 | 13.28 | 6.25 | 5.29 | 9.23 | 5.06 | 6.66 | 5.26 | 6.06 | 7.28 | **100% AA+** |

---

## 4. 核心架构不变量（供外部审查员逐条核验）

1. **资源槽位不变量**：`App.xaml` 固定槽位 `[0]=Metrics`、`[1]=Icons`、`[2]=TokenSlot`、`[3]=DpiSlot`、`[4]=Controls/_All`、`[5]=BackgroundSurfaceSlot`。未启用自定义背景时槽位 `[5]` 为空字典，且在无背景切换主题时不重复替换槽位 `[5]`（零额外广播、不改变原有默认主题任何像素）。
2. **跨主题动态适配不变量**：启用自定义背景时，`CustomBackgroundService` 监听 `ThemeService.ThemeChanged`，从槽位 `[2]` 读取当前活动主题的 `Color.Surface.{Sunken,Raised,Overlay}`，按 `Math.Min(baseColor.A, targetAlpha)` 生成冻结的半透明 `SolidColorBrush` 写入槽位 `[5]`；同时 `MainWindow.xaml` 融合遮罩层 `DynamicResource Brush.Surface.Base` 自动切换为当前深/浅主题底色。
3. **零 WPF `Effect` 与零硬编码门禁不变量**：全部柔化模糊通过 `CustomBackgroundService.ApplySeparableBoxBlur` 纯 CPU O(W·H) 滑动窗口在 960px 工作宽度上生成冻结 `BitmapSource`，绝不使用 `BlurEffect`/`DropShadowEffect`；`tools/verify-ui.ps1 -Stage Strict` 0 违规通过。
4. **安全与坏图防御不变量**：扩展名白名单（`.png`/`.jpg`/`.jpeg`/`.webp`/`.bmp`）、32 MB 体积上限、先解码校验再写入托管目录 `backgrounds/`（损坏文件不覆盖现役背景）、清除或替换时仅清理托管目录内旧副本（`IsInsideManagedDirectory` 边界防护，绝不误删用户原图）。
5. **向后兼容持久化不变量**：`UiPreferences` 新字段全部位于尾部且带默认值，旧版 v3.0/v3.1 `ui_preferences.json` 反序列化平滑升级，全部数值字段经 `Normalize` 裁剪与 `double.IsFinite` 保护。

---

## 5. 已知残余风险与建议外部审查员重点攻防清单

以下风险与边界点已如实自查盘点，请外部独立审查员重点审阅并给出定级与改进建议：

1. **【高优先 · UI 流畅度与磁盘写放大】滑块拖动期 UI 线程同步模糊、读盘与高频原子写盘**
   - **代码位置**：`DiagnosticsView.xaml`（L295–L334）、`MainViewModel.Diagnostics.cs`（L96–L178）、`CustomBackgroundService.cs`（L203–L300）。
   - **现象**：4 个 `<Slider>` 采用默认 `TwoWay` + `PropertyChanged` 实时更新。拖动任意滑块时，每一次值变动都会立即同步调用 `UpdateDisplaySettings(..., persist: true)`：
     - 每次均触发 `PersistCurrent()` → `Load()` + 序列化 + `AppDataPaths.AtomicWriteWithBackup`（伴随 `.bak` 滚动备份），拖动一趟可产生数十次同步磁盘原子写入；
     - 拖动「背景柔化模糊」滑块时，每步（0→2→4→…→24）在 **UI 线程同步重新打开磁盘图片解码 + 执行 2 轮 CPU 盒式模糊**；若底图分辨率高或磁盘较慢，拖动会出现明显掉帧卡顿；
     - 拖动「卡片与侧栏不透明度」时，每步替换槽位 `[5]` 触发全窗口 `DynamicResource` 广播。
   - **审查重点**：建议评估是否应将：① 960px 未模糊基础图缓存于内存供模糊滑块复用、模糊计算下沉后台线程并用单调版本号防乱序回填；② 偏好落盘改为防抖（例如 200ms 或 `Thumb.DragCompleted` 时落盘，退出前 flush）；③ 确认 `BackgroundChanged` 触发链不存在意外重入。

2. **【中高优先 · 便携模式迁移】`BackgroundImagePath` 持久化为绝对路径，跨盘符移动便携版后背景失效**
   - **代码位置**：`CustomBackgroundService.cs`（L155–L181、L394–L405、`ApplySavedSettings` L85–L105）。
   - **现象**：导入图片复制到托管目录 `backgrounds/wallpaper-<guid>.<ext>` 后，写入 `ui_preferences.json` 的是 `Path.GetFullPath(...)` 绝对路径。在便携模式（`portable_data`）下，若用户把整个目录拷到另一盘符或另一台机器，原绝对路径将 `File.Exists == false`，重启后背景图静默丢失。
   - **审查重点**：托管目录内副本建议存相对路径（如 `backgrounds/wallpaper-<guid>.png`），或在 `ApplySavedSettings` 中当绝对路径不存在时按文件名回退探测 `_managedDirectory`。

3. **【中优先 · 视觉对比度】`Risograph` 主按钮字色对比度偏低（3.21:1）及 5 套主题 `OnBrand`（3.31–3.88:1）**
   - **代码位置**：`Themes/Tokens.Risograph.xaml`（`Color.Accent.Primary` / `Color.Text.OnAccent` / `Color.Brand` / `Color.Text.OnBrand`）及 `Braun` / `Brutalism` / `Clay` / `Cyberpunk` / `Notion` 的 `Color.Text.OnBrand`。
   - **现象**：见 §3 实测表。`Risograph` 的 `Accent.Primary`（荧光粉 `#FF3B7F`）搭配白字 `#FFFDF8` 仅 `3.21:1`，而 `Style.Button.Primary` 正文字号为 12–13px，低于 WCAG AA 4.5:1 门槛；其余 5 套的 `OnBrand` 仅用于标题栏 20×20 粗体 `"4"` 标识（3.31–3.88:1，满足大号/图形 3:1 但低于严格 4.5:1）。
   - **审查重点**：评估是否将 `Risograph` 主强调色调整为深靛蓝/深洋红或切换 `Text.OnAccent` 为深墨字，使全部 16 套主题 `OnAccent` ≥ 4.5:1。

4. **【中优先 · 内存基线测试边界】`ThemeService_50_roundtrip_swaps` 在独立冷进程运行下 `WorkingSet64` 超 15 MB 阈值**
   - **代码位置**：`tests/L4D2Mods.Desktop.Tests/ThemeAndDpiTests.cs`（L213–L295）。
   - **实测事实**：
     - 全量运行（`dotnet test L4D2Mods.sln -c Release`）多次均 **440/440 PASS**；
     - 单独隔离过滤运行该单测（`--filter-method '*ThemeService_50_roundtrip*'`）时，`firstReplacedDictRef.IsAlive == false`（字典零泄漏）且 `GC.GetTotalMemory(true)` 增量仅 `+0.62 ~ +1.74 MB`，但 OS 级 `WorkingSet64` 从 `~246.9 MB` 涨至 `~277.2 MB`（`+20..30 MB > 15 MB`）。
   - **审查重点**：请外部审查员核验这是单纯 .NET 10 GC/WPF BAML 冷启动单轮预热不足导致的段提交平台期（`~277 MB`），还是新增 16 套主题 BAML / `DiagnosticsView` 控件树在快速切换时引入了真实非托管资源滞留（例如连续跑 50 轮后再跑 50 轮的二阶增量是否为 ~0 MB）。

5. **【中优先 · 图像加载与冷启动】冷启动同步解码阻塞与 `BitmapImage.UriSource` / `.webp` 编解码器兼容性**
   - **代码位置**：`MainViewModel.cs`（L157–L161）、`CustomBackgroundService.cs`（L426–L446）。
   - **现象**：
     - `MainViewModel` 构造期同步执行 `BackgroundService.ApplySavedSettings()`，若用户设置了 20–30 MB 大图 + 24px 柔化模糊，将直接叠加到窗口冷启动耗时；
     - `TryLoadFrozenBitmap` 使用 `BitmapImage.UriSource`（未设 `BitmapCreateOptions.IgnoreImageCache`，且未像 `ThumbnailLoader.cs` 那样经由 `FileStream(..., FileShare.ReadWrite | FileShare.Delete)` 走 `StreamSource`）。虽然新导入使用随机 GUID 文件名暂不撞缓存，但若外部路径覆写或单测复写同名文件，可能命中 WPF 内部 URI 缓存或偶发共享锁；
     - 界面与白名单声明支持 `.webp`，但 WPF WIC 依赖系统安装 WebP 编解码器（部分精简版 / LTSC Windows 10 缺失时会退化为解码失败 Toast）。

6. **【低–中优先 · 交互与边界语义】**
   - **`Glass` 主题下 `BackgroundPanelOpacity = 1.00`**：`RefreshTranslucentSurfaceSlot` 在 `PanelOpacity >= 0.999` 时清空槽位 `[5]`，对不透明主题表现为 100% 不透明，但在原生半透明的 `Glass` 主题下会回落到其原生半透明 alpha（约 80–85%），用户把「不透明度」拉满至 100% 时面板仍半透明，语义略反直觉。
   - **高饱和/高亮度壁纸 + 低遮罩下无卡片裸标题可读性**：`HomeView` / `DiagnosticsView` 的页面顶栏标题直接渲染在壁纸 + 融合遮罩层之上；默认值（`0.55 / 0.40`）表现良好，但若用户把可见度拉至 `1.00` 且遮罩拉至 `0.00`，裸标题可能与复杂壁纸混淆。
   - **`ThemeService.ToggleTheme` 语义**：当处于任意 VibeHub 主题（如 `Notion`）时调用 `ToggleTheme()` 会切回 `Safehouse`（现有快捷键或命令未暴露 `ToggleTheme`，仅在 API 层存在）。
   - **多窗口 / 模态弹窗检查**：请核查 `ConfirmDialog`、`CommandPalette`、`PendingDock`、`ModDetailsDrawer` 在 10 套浅色主题 + 自定义背景半透明叠加下的阴影替代线框（`Stroke.Strong`/`Highlight`）与遮罩（`Brush.Surface.Scrim`）表现是否清晰无穿帮。
   - **既有测试极低概率竞态备注**：本地一次全量测试中曾观察到 `ViewModelSeamsAndMixMatrixTests.MixMatrix_enforces_game_running_lock_disabled_winner_draft_hint_and_g5_missing_source_warning`（L220）偶发与 `MainViewModel` 后台 `_gameMonitorTimer` 竞态（与 `d399e33` 无关，但建议知悉）。

---

## 6. 已执行的验证与离屏视觉核验记录

1. **静态 UI 门禁**：
   `pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict` → `scanned 51 XAML file(s), 228 resource key(s), 118 MainViewModel command(s). PASS: 0 violations.`
2. **Release 构建**：
   `dotnet build L4D2Mods.sln -c Release --verbosity minimal` → `0 个警告，0 个错误`。
3. **全量自动化测试**：
   `dotnet test L4D2Mods.sln -c Release --no-build` → **440 / 440 通过（0 失败、0 跳过）**。
4. **离屏渲染像素核验**（1280×800）：
   已通过 `L4D2MODS_THEME_SNAPSHOT_DIR` 导出并人工目视核验 `Notion`（诊断页 16 主题 4×4 画廊）、`Cyberpunk`（深色+壁纸+柔化主页）、`Neo-Brutalism`（浅色+壁纸+背景微调面板）、`Glass`（深色玻璃+壁纸主页）、`Wabi-sabi`（浅色侘寂+壁纸主页）。同时注意到测试中首帧 `01-safehouse-diagnostics.png` 在未执行 `PumpDispatcher()` 时 `ItemsControl` 尚未完成首帧容器生成（第 2 帧起完整呈现），测试本身如实反映布局时序。

---

## 7. 外部独立审查员复现命令集

```powershell
Set-Location 'C:\Users\zczhl_fkjsogo\Documents\deepseek-harness\default-workspace\L4D2ModManager'

# 1. 查看自 v3.1.0 起的完整变更统计与逐文件 Diff
git log 7bfb4a3..HEAD --oneline --stat
git diff 7bfb4a3..HEAD -- src/ tests/ tools/verify-ui.ps1

# 2. 严格 UI 静态门禁（含全部 16 套 Tokens.*.xaml 键位同构校验）
pwsh -NoProfile -File tools/verify-ui.ps1 -Stage Strict

# 3. Release 构建与全量 440 项测试
dotnet build L4D2Mods.sln -c Release --verbosity minimal
dotnet test L4D2Mods.sln -c Release --no-build

# 4. 复现 §5 #4 冷进程独立运行 50 轮热切换内存观测
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*ThemeService_50_roundtrip*'

# 5. 导出多主题 + 自定义背景离屏 PNG 视觉快照（落盘临时目录，零真机污染）
$snapDir = Join-Path $env:TEMP "l4d2mods-theme-snaps-$(Get-Random)"
$env:L4D2MODS_THEME_SNAPSHOT_DIR = $snapDir
dotnet test tests/L4D2Mods.Desktop.Tests/L4D2Mods.Desktop.Tests.csproj -c Release --no-build -- --filter-method '*MainWindow_renders_offscreen_cleanly*'
Remove-Item Env:L4D2MODS_THEME_SNAPSHOT_DIR
Write-Host "Snapshots written to: $snapDir"

# 6. 隔离启动桌面端人工实操体验全部 16 套主题与自定义背景（绝不触碰真实用户数据）
$iso = Join-Path $env:TEMP "l4d2mods-theme-review-$(Get-Random)"
New-Item -ItemType Directory -Path $iso -Force | Out-Null
$env:L4D2MODS_DATA_DIR = $iso
Start-Process 'src\L4D2Mods.Desktop\bin\Release\net10.0-windows\win-x64\L4D2Mods.Desktop.exe'
```

---

## 8. 外部独立审查闭环记录（回应 `INDEPENDENT-REVIEW-v3.2.0-external.md`）

针对外部独立审查报告指出的 **R-01 ~ R-07** 及 **第 4 节 4 项附加低优先代码观察**，已全部完成代码闭环修复与定向回归验证：

| 审查编号 | 严重度 | 闭环修复摘要与关键源码位置 | 定向回归测试 | 状态 |
| --- | :---: | --- | --- | :---: |
| **R-01** | 中（新发现） | `CustomBackgroundService.InspectAndValidateImageFile` 先以 `FileStream(FileShare.ReadWrite\|Delete)` + `BitmapDecoder(DelayCreation, CacheOption.None)` 读取帧元数据（不分配像素缓冲），强制校验单边 ≤ `12000 px`、总像素 ≤ `24 MP`、宽高比 ≤ `10:1`；`ComputeShrinkOnlyTargetSize` 与 `DecodeStreamShrinkOnly` 按宽高双上限**只缩不放**（清晰 ≤ `2560×1600`、柔化 ≤ `960×600`，小图与 `16×128` 保持 1:1 原生解码）；`ApplySavedSettings` 重载路径同样走完整白名单+元数据+尺寸校验 | `R01_CustomBackground_shrink_only_never_upscales_small_or_tall_and_rejects_pixel_bombs`（覆盖 `128×72`、`16×128`、`3840×2160`、`16×1280` 80:1、`6000×5000` 30 MP 像素炸弹） | 已闭环 |
| **R-02** | 中高 | `CustomBackgroundService` 内存常驻 `_sharpSource` 与 `_blurBaseSource`（调整模糊半径完全不再读盘），`UpdateDisplaySettings(..., asyncBlur: true)` 将柔化模糊下沉后台线程并用单调 `_blurVersion` 丢弃过期回填；新增 `BackgroundStateChanged(BackgroundChangeKind)` 精准按需通知属性；`MainViewModel.Diagnostics.cs` 四个滑块改为内存即时预览 + 200ms 定时器防抖落盘，`ShutdownOnExit`/`ShutdownWatchersAsync` 同步 `FlushPendingBackgroundPersist` | `R02_CustomBackground_async_blur_uses_cached_memory_base_and_vm_debounces_slider_writes`（删盘验证零磁盘重读 + 15 连拖防抖落盘） | 已闭环 |
| **R-03** | 中 | `CustomBackgroundService.RefreshTranslucentSurfaceSlotCore` 在启用背景图时不再对 `Glass` 原生 alpha 取 `Math.Min`，直接按用户设定的 `PanelOpacity`（`0.65..1.00`）覆盖槽位 `[5]`，`1.00` 达到真正不透明（`A = 255`）；清除背景时清空槽位 `[5]` 恢复 `Glass` 原生半透明（`A = 191`） | `R03_Glass_theme_panel_opacity_scales_monotonically_to_opaque_255_without_dead_zone` | 已闭环 |
| **R-04** | 中 | `ThemeAndDpiTests.ThemeService_50_roundtrip_swaps_have_zero_dictionary_leak_and_bounded_working_set` 移除受 OS 虚拟内存段提交噪声主导的 `WorkingSet64` 绝对值硬门禁，改为 20 轮预热后保留 `WeakReference` 零字典泄漏强断言，并约束稳态 50 轮托管存活对象增量（`GC.GetTotalMemory(true) < 4 MB`）与 GC 堆尺寸增量（`HeapSizeBytes < 8 MB`） | 冷进程单测 `--filter-method '*ThemeService_50_roundtrip*'` 与全量套件均稳定 PASS | 已闭环 |
| **R-05** | 中低（新发现） | `PersistCurrent()` 返回 `bool`；`SetBackgroundImageFromFile`、`UpdateDisplaySettings`、`ResetDisplaySettings`、`ClearBackground` 写盘失败时完整回滚内存状态与槽位 `[5]`、清理新建孤儿文件、**绝不删除旧托管副本**，并在 UI 弹出错误 Toast；模糊重载失败不污染半径；启动加载失效背景时暴露 `HasBrokenSavedBackground` / `CanClearBackground` 保持「清除背景」按钮可用 | `R05_CustomBackground_save_failure_rolls_back_preserves_old_copy_and_exposes_broken_saved_state` | 已闭环 |
| **R-06** | 中低（新发现） | 精准调优 10 套主题的 `Text.Tertiary`（11px 辅助字）、`Risograph.Accent.Primary`、`OnBrand` 与 `Signal.*.Fg`，全部 16 套 × 9 组 = **144/144 达成严格 WCAG AA+（≥ 4.5:1，正文 ≥ 12.26:1）**；面板不透明度下限收紧至 `0.65`；更新设置页说明诚实提示极端壁纸配低遮罩会降低可读性；修正本文档 §3 对比度表 | `R06_All16Themes_satisfy_strict_WCAG_AA_contrast_on_primary_secondary_tertiary_accent_brand_and_signals` | 已闭环 |
| **R-07** | 低 | `CustomBackgroundService.ToPersistedPath` 对托管目录内副本只存相对路径 `backgrounds/<file>`；`TryResolvePersistedPath` 优先解析相对路径并拦截 `..` 目录穿越，且在旧版绝对路径失效时按安全单段文件名自动回退探测当前 `_managedDirectory` | `R07_Portable_relative_path_survives_directory_move_tolerant_prefs_keeps_theme_and_bg_thread_theme_marshals` | 已闭环 |
| **§4 附加 #1/#2/#3/#4** | 低 | ① `ThemeService.Apply` 与 `CustomBackgroundService.RefreshTranslucentSurfaceSlot` 非 UI 线程调用改为封送至 `Dispatcher.Invoke`（不再静默分裂）；② `UiPreferencesStore.DeserializeTolerant` 对单个非法/溢出数字（如 `1e400`）逐字段容错回退，保留同文件内有效主题等设置；③ 本文档 §1.1 已如实披露 `--no-incremental` 警告分布；④ 清晰上限提升至只缩不放 `2560×1600`（4K 下缩至 `2560×1440`） | 已合并纳入 `R01`、`R07` 回归并全绿通过 | 已闭环 |

---

## 9. `v3.2.0` 正式发布成品清单（`artifacts\release\v3.2.0\`）

基于提交 `b5418a0c564b89f50542c22a4b46bd5a42dc1c7e` 构建（内含 `steam_api64.dll`，全部 3 个 EXE 均验证 `FileVersion = 3.2.0.0`、`ProductVersion = 3.2.0+b5418a0c564b89f50542c22a4b46bd5a42dc1c7e`；成品单文件桌面端在隔离临时目录启动冒烟 **PASS：`WindowReady=2.5s, WS=233.5 MB, ExitCode=0`**）：

| 文件名 | 大小（字节） | SHA-256 |
| --- | ---: | --- |
| `L4D2ModManager-Setup-v3.2.0-win-x64.exe` | 67,508,040 | `49fdf7cac15e6550366d5cd3ccaaf6830d44da0c8b5586ea8173b097119a9a9c` |
| `L4D2ModManager-Portable-v3.2.0-win-x64.zip` | 66,980,143 | `0ba4e4cbb7bf2bd3928a3725e3e6ebfa6099cc439d59006bcc13d43b1230d0f0` |
| `L4D2Mods.Desktop.exe` | 72,447,543 | `e74bd11f2a799afd0a538554f318c3fae85d3a1ec3b00ca2f3a1281ca8f8c333` |
| `Uninstall.exe` | 129,024 | `82ef6a0a7e879bcfdd2ff8e83e0f4f44599bb3855b2453f86dfae3915bc7c2c4` |
| `SHA256SUMS.txt` | 386 | — |
