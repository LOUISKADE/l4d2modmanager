# 项目接续 · 3.5.2-rc.1 · 2026-12-28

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
