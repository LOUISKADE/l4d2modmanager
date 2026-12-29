# 安全屋 3.6 换机接续 · 2026-12-29

**下一台电脑从私库 `LOUISKADE/l4d2modmanager-private` 的 `work/3.6` 分支接手。** 版本为 `3.6.0-rc.1`。仓库默认分支和历史分支不是本次接续入口。公开发行仍是 v3.5.0。本次只同步开发成果，没有创建 Release、发布或使用生产密钥。

## 第一次打开

在有权访问私库的电脑上用 PowerShell 7 运行。先确认目标目录不存在，已有同名目录时另选新目录，保护任何旧改动。

~~~powershell
git clone --branch work/3.6 https://github.com/LOUISKADE/l4d2modmanager-private.git safehouse-36
Set-Location -LiteralPath .\safehouse-36
git status --short --branch
git rev-parse HEAD
git rev-list --left-right --count HEAD...origin/work/3.6
git log -5 --oneline
~~~

全新检出应在 `work/3.6`，无本地改动，两边差异为 0 / 0。首次登录 GitHub 用正常的 Git 凭据管理器即可，不把访问令牌写进 URL、文档或配置。接下来读 [STATUS](../STATUS.md)、[开发与构建说明](../README.md)、[3.6 复核报告](REVIEW-3.6.0-rc.1.md) 和 [启动指南](COMPATIBILITY-3.6.md)。

## 已带过来的改动

| 领域 | 实现和遇到的问题 | 下一步先看 |
| --- | --- | --- |
| 账号和草稿 | 另一账号刚好把清单改成同一个开关时，原个人草稿曾在刷新后丢失。现保留未应用的个人选择，外部改动或删除相关行时拦截写入。外部已完成全部开关时记住结果，不虚构撤销记录。 | `MainViewModel.Accounts.cs`、`MainViewModel.Draft.cs`、`AccountDraftIsolationScenarios.cs` |
| 工坊 | 实机启动后游戏曾先移除启用行。一次大地图下载完成约半秒后，两项恢复。95 个订阅文件齐备后的 15 组清单恢复用时为 60.2–136.8 秒，不宜设置固定等待时间。判断优先级要看启用项的相对顺序。 | `WorkshopListContinuity.cs`、`MainViewModel.WorkshopList.cs` |
| 原生启动 | 原玩家在 Windows 10 专业版 21H2 19044.1826 遇到 .NET 初始化早退。原生启动器负责提示、首帧确认和诊断，安全模式跳过偏好、扫描和更新。普通版保留 CET，兼容版单独选择。 | `src/SafehouseLauncher`、`App.xaml.cs`、`SafeModeWindow.xaml`、`StartupDiagnostics.cs` |
| 依赖和写入 | SQLite 缺失、加载不兼容或损坏时直接浏览当前目录。故障出现后立即锁定游戏写入，防止取消刷新时沿用旧快照权限。Steam 组件失败保留本地资料，硬链接不可用时检查复制条件。 | `LibraryScanCoordinator.cs`、`MainViewModel.IndexHealth.cs`、`DependencyCompatibilityTests.cs` |
| 安装和更新 | 识别注册残留，保护共享资料和无关文件。二合一安装器二选一。两份宿主共用全部 DLL 会误判更新目标，复制目录版小宿主单独执行也会缺程序集。保留两种独立的单文件主程序。 | `installer/`、`src/L4D2Mods.Uninstaller`、`tools/Publish-Desktop.ps1` |

## 如何复验

- 使用 Windows x64、PowerShell 7.4+、[.NET SDK 10.0.405](https://dotnet.microsoft.com/download/dotnet/10.0)。`global.json` 禁止自动换 SDK。新电脑首次锁定还原需要正常的 NuGet 来源或已备齐相同版本的缓存。单元测试不需要 Steam 原生 DLL。
- 只在没有同名管理器、游戏或其他卸载演练运行时执行完整回归。曾有并行卸载测试因无法确认进程状态而返回 4，停止测试实例后完整串行复跑通过。不要为跑通测试取消写入保护或强退用户程序。原生显示专项必须在非输入桌面完成，不能在日用桌面强行开启。
- 打包原生启动器需要 [Zig 0.14.1](https://ziglang.org/download/)，Windows x64 原版归档的 SHA-256 为 `554f5378228923ffd558eac35e21af020c73789d87afeabf4bfd16f2e6feed2c`。设置当前终端的 `SAFEHOUSE_ZIG` 指向解压后的 zig.exe。安装器基准为 Inno Setup 6.7.4。具体命令见 README。
- 本机两个目标各通过 1,018 项核心和 357 项桌面测试，零跳过。另有启动器 15 项、安装隔离演练 9+11 组、打包自检 10 次、清单回放 64+3 项。3.6 的主窗验证使用隔离模拟安装与账号，真实发布体实测安全模式与诊断。3.5.2 已做真实游戏与 A → B → A 会话验证。不能将历史实机或回放当作本次新版本实机验收。
- 老电脑保留测试光盘、原游戏备份、安装包、截图及原始日志。本仓库仅含代码、测试和脱敏结论。不要将旧电脑的 Steam 身份、真实库、个人偏好、签名材料、编译缓存或虚拟磁盘导入新工作区。

## 发布前首要任务

1. 在新电脑先用两种候选执行启动诊断、安全模式和实际主窗冒烟。复核受限解包路径下主动选用备用缓存。真实游戏测试先独立备份，等待工坊加载完成，取得实际挂载和退出恢复证据。
2. 虚拟机保持断网。在许可有效的可恢复 Windows 测试机验证常规注册安装、原目录升级、快捷方式、双向切换与取消、卸载和资料留存。原有来宾为 19044.1288 评估版，缺硬件影子栈，不能替代目标设备。另找能复现原故障的 19044.1826 环境核对 v3.5.0、普通版、兼容版。
3. 确认稳定版号与授权后重建、校验并签名。不要直接改名发布 RC，也不要把 `IsolatedSmoke` 构建当作常规安装器。旧版内置更新只换主 EXE，获得新启动器和卸载器需要完整包。

## 换机时怎样对应旧的提交号

这次使用 GitHub 连接器同步。提交人和时间由 GitHub 重新记录，因此新提交号与本机原始编号不同。21 个提交的 Git 文件树、父子顺序和三处合并关系已分别核对。每条同步提交带 `Original-local-commit`，可搜索原始完整提交号。历史文档、旧的本地候选包及其校验值沿用原编号。新电脑检出请用右栏，重新构建会嵌入新的提交号，不能拿旧安装包的哈希作为新构建的验收值。

- 本轮 3.6 代码对应远端 `34ee5b88b36cd15529ca47a391161e6938c5b1c0`。
- 安装器空间估算与第三方声明对应远端 `566f821d08871bc1f1c7adb32dcf6436d9fb93b4`。
- **后续开发直接取 `work/3.6` 最新提交**，其中包括前两个节点以及接续文档，不必切回旧节点。

| 旧电脑提交 | 私有仓库提交 | 内容 |
| --- | --- | --- |
| `c52b61530e` | [`ae5c4b1e92`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/ae5c4b1e9265676677048ba1c41cd3b27c033855) | fix(accounts): keep matching personal choices across refresh, review and update checks |
| `a8b86c4789` | [`1aa2dabde7`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/1aa2dabde72241e8e5d2e427ea5e0cd3fd8ca6a1) | fix(accounts): retain personal switches through missing rows and stop stale writes |
| `a30bd59ebf` | [`1283ad75ca`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/1283ad75ca6906202827608ac00c76e15801869a) | fix(setup): preserve shared profiles, hand off registered removal and separate test installers |
| `3072710574` | [`e78698343c`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/e78698343c8d991b0f1c2a78edbabab792270ebd) | docs: record RC3 review, local test results and outstanding release checks |
| `ce47225966` | [`cf68c9b7d7`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/cf68c9b7d7190fe9031a9b7c9fbb63289cfa0ff3) | fix(uninstall): refuse portable removal when matching registration survives missing Inno files |
| `929183ad33` | [`0f48f4f510`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/0f48f4f51001228d531664f97d315415a535fc27) | fix(accounts): remember verified choices when all requested edits already match |
| `7c5fb8b98c` | [`c1045d7ea6`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/c1045d7ea65722c0d936a56f742d1751d2b125c6) | fix(workshop): explain transient gaps during downloads and keep repairs unavailable while playing |
| `ec97c939b4` | [`dac3565ba0`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/dac3565ba0f7d81384631bcbc3f630629f190668) | docs: record Workshop recovery timing, live campaign checks and offline release limits |
| `91d6d4743f` | [`a42e340d13`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/a42e340d136c7f2a05f3da9866b7b85f98889e68) | docs: record the verified Steam account round trip with isolated preferences |
| `081aa6a001` | [`0fca9f61ca`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/0fca9f61cac10e17df3d0be64244471e14616c64) | fix(compatibility): keep local scans read-only when SQLite fails and isolate optional Windows and Steam APIs |
| `5b9e212c25` | [`e704c89705`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/e704c89705bca8758260ac35d5c9d03622f843b0) | feat(3.6): explain unavailable index components and keep live fallback browsing read-only |
| `c8dfe1c669` | [`f728596133`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/f728596133fdf046692c0510a94fe7cb373dd941) | feat(desktop): add isolated safe diagnostics and one-session software rendering |
| `0352ac3249` | [`ba26a16e1b`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/ba26a16e1b62c757e583ed67b22440b074e406e4) | Integrate 3.6 safe changes |
| `396a33b006` | [`4224067d26`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/4224067d262e7d70e4fd3780dcbcc905ec27f91c) | feat(setup): install native launcher entries and preserve unknown binaries on removal |
| `0debc7db98` | [`a45a135bea`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/a45a135bea6283f16301f563e1a006f2d32e532c) | Integrate 3.6 setup changes |
| `ed1cd96fe5` | [`a429d95aea`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/a429d95aea7ee12e0cf86e5f536fc79a6f8c8592) | feat(launcher): diagnose before the CLR, acknowledge first frame and offer explicit recovery |
| `b6a969488e` | [`9c6e14d842`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/9c6e14d84224143e6152b1449c2c1868d5bc9b3c) | feat(setup): offer explicit host selection in an optional combined installer |
| `68db912c0d` | [`2eece29887`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/2eece29887774b62f32a215b49b6ce088a3e4ead) | Integrate optional two-target installer and verify payload identities |
| `280ddbb317` | [`34ee5b88b3`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/34ee5b88b36cd15529ca47a391161e6938c5b1c0) | fix(3.6): latch index failures before cancellation and validate managed uninstall entry points |
| `ddc8a0ab02` | [`566f821d08`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/566f821d08871bc1f1c7adb32dcf6436d9fb93b4) | build(3.6): account for selected installer payload size and include native runtime notices |
| `04e8ce458f` | [`6ca022f2ac`](https://github.com/LOUISKADE/l4d2modmanager-private/commit/6ca022f2ac1399a8b2f127cfd06d9758af773b98) | docs: describe 3.6 safe startup, deployment choices and release verification |
