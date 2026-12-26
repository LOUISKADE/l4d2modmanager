# 项目接续 · 3.5.1-rc.3（2026-12-26 阶段暂停）

## 当前进度

- 从本地 RC2 `82d1ee4` 继续，分支 `work/rc3`，本次最后一个代码提交 `16361fc`。文档提交另计，当前版本用 `git rev-parse HEAD` 核实。只在本地保存。已核对远端 `dev` 仍为 RC1 `0eb19ef`，`master` 为 `c032c8c`。不推送、不合并、不发布。
- 本阶段已改进工坊账号与共享库检查、批量确认和取消、合包与代理还原、写入准备阶段的中断恢复。界面已调整首页引导、窄窗冲突选择、导入范围、搜索快捷键、长列表滚动和游戏启动反馈。
- 中途全量自测通过 501 项核心与 111 项桌面测试。后续界面专项通过 15 项，恢复专项通过 104 项，另有 29 个进程中断场景通过。各轮范围有重叠。当前代码尚待从干净检出重新执行全量回归、构建安装包和验证升级卸载。
- 在隔离副本验证了实际模组库的搜索、开关、应用与撤销、合包与拆包、代理与还原。修复后各操作均能还原原始启用清单字节。原游戏目录、订阅记录及游戏配置已与测试前对照，未发现变化。游戏副本启动后退出，未进入主菜单。没有执行真实订阅或退订。
- 已按用户要求暂停。下次优先离线复核冲突补丁在预览后禁用模组、源文件变化或丢失时的处理，以及长文本确认与恢复窗口的可用性。之后再做整版回归和本地交付。继续使用隔离数据。用户暂不便登录 Steam，暂缓真实账号及进游戏测试。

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
