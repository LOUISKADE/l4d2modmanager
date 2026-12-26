# 项目接续 · 3.5.1-rc.1

## 目标与基线

在 3.5.0 上优先防止误写、误删和错误成功提示，改善紧凑屏幕、草稿与加载顺序的可撤销性，保留主题及作者标识。基线 master 为 c032c8c7921cdaa49d1f365b5abd816c7632f0c5。开发在独立 dev 分支进行。程序代码与测试提交为 fd3b23d1ca00598a6b634d65572a47343e65f547，当前 HEAD 以 git rev-parse HEAD 为准。文档与示例截图随后单独提交。

## 已完成

- 详见 [缺陷台账和后续计划](docs/REVIEW-3.5.1-rc.1.md)。主要涉及目录选择、写入与撤销、配置块、Steam 状态确认、分享包、文件监视、恢复及桌面布局。
- Windows。使用官方 .NET SDK 10.0.405。旧 global.json 引用的 10.0.404 与桌面 ILLink 10.0.16 锁不一致。没有改动第三方包锁。以后升级 SDK 要同时复验锁定还原、自包含发布和新旧用户目录。
- 工程内不包含真实 MOD、Steam 原生 DLL、用户配置、私密文件、编译产物或本机路径。示例截图由隔离的演示数据渲染。

## 自检与复现

在 Windows 上于仓库根目录执行下列命令。桌面测试创建离屏 WPF 窗口，文件写入使用隔离环境。目录识别测试可只读枚举本机 Steam 安装。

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
pwsh -NoProfile -File src/L4D2Mods.Uninstaller/build-uninstaller.ps1 -OutputExe "$PWD/artifacts/publish-clean/Uninstall.exe" -Version 3.5.1 -FileVersion 3.5.1.0 -InformationalVersion 3.5.1-rc.1
~~~

实际结果为 Release 编译 0 错误、162 条 xUnit 分析提示，核心测试 446/446，桌面测试 85/85，界面静态检查 0 违规。独立桌面启动单文件程序和解压后的便携包，正常退出。测试用的窗口及库副本不等于联机对局验收。原版曾观察到一次快速更换缩略图超时，候选版复测通过，持续关注。

## 待办与交接

1. 无真实 Steam 订阅、退订、多人联机、UAC 跨权限进程及安装向导验收。下一步在获授权的专用测试账号、测试库上补齐；不要用个人主库做破坏性验证。
2. 补合包、导入、代理的跨文件断电恢复与旧清单身份检查，验证用户替换过的同名文件能保留。跨显示器 DPI、滚动边界、读屏、长英文动态提示及测试取消标记仍可改进。
3. 新进程和预热后的两组 A/B 数据均不足以证明整体提速。优先分析摘要复核耗时，记录硬件、并行度和缓存状态。
4. 此次只保存在本地，未向 GitHub 推送，未合并 master，未发布安装包或 Release。接续前先检查远端是否有新提交，不强推。若要保留旧版，使用基线新建独立工作区，别覆盖当前开发分支。游戏配置回滚应使用对应工作区的日志和快照，切换代码版本不会回滚游戏文件。
