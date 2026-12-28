# Windows 启动与升级兼容性

## 如何选择

优先使用正常更新、仍在维护期内的 Windows x64 和普通版。安全屋是自包含的 WPF 桌面程序，已经带有运行时。目标体系结构为 win-x64。32 位 Windows 不能运行。Windows 11 ARM64 的 x64 模拟能力、Windows Server 图形环境、远程桌面和第三方兼容层均不在本轮已验证范围。

| 情况 | 先做什么 | 如何判断 |
| --- | --- | --- |
| 刚启动就退出，连窗口都没有 | 先核对来源、主程序版本和哈希。在事件查看器的应用程序日志中对照同一时刻的 Application Error 和 .NET Runtime | 只有与已知样本的运行时、二进制和崩溃位置相符时，才能按同一故障处理 |
| 系统补丁较老且确认遇到 CET 初始化问题 | 优先完成适用的 Windows 更新。若无法更新，了解保护差异后单独选择兼容版 | 兼容版仅对该程序关闭 CET 兼容标记。系统策略、其他应用及普通版不变。系统更新后可以切回普通版 |
| 解包失败、临时目录不可用 | 检查当前账户的临时目录权限、空间和防护软件拦截记录。只使用本人可写且隔离的位置 | 单文件程序启动前会解包本机组件。无法进入托管代码时，界面异常处理也无法运行 |
| 数据目录不可读写 | 查看中英文提示中的目标，检查路径、磁盘、引号和读写权限。便携版确认 portable_data 和主程序同级 | 不自动建立另一套配置。启动成功后固定所选目录，避免移动设备断连导致切换工作区 |
| Steam 库或 MOD 突然变少 | 先恢复盘符、挂载和访问权限，再刷新。核对所选安装目录 | 读取来源失败时保留索引并提示，只有来源实际可枚举后才确认删除 |
| 数字同名的工坊单包和分卷同时出现 | 复查未应用的旧草稿，再确认清单预览 | 旧版只存工坊编号时无法推断原物理文件。新版给分卷单独的路径键。不自动迁移含歧义的旧数据 |

Windows 10 专业版 21H2 19044.1826 的已知案例发生在 .NET 初始化阶段，详见 [RC1 的事件与符号核对](REVIEW-3.5.2-rc.1.md#启动故障跟进)。不能把同一个错误码直接等同于同一个原因。不要替换系统 DLL、全局关闭硬件保护、清除 MOD 或反复重装运行时。

微软资料包括 [.NET 的 CET 设置与保护作用](https://learn.microsoft.com/en-us/dotnet/core/compatibility/interop/9.0/cet-support)、[维护者对旧系统补丁的说明](https://github.com/dotnet/runtime/issues/108589#issuecomment-2396857957)、[.NET 10 同类启动故障](https://github.com/dotnet/runtime/issues/128540)、[.NET 10 支持的操作系统](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) 和 [单文件解包机制](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)。运行时支持列表不能代替安全屋自身的系统测试。

## 升级与回退

1. 关闭管理器并保留原安装包或主程序。备份需要保留的用户数据。不要用旧版程序处理新版留下的未完成恢复操作。
2. 从 3.5.0 升级时需手动运行经核对的安装程序，或用对应便携版替换同目录主程序。安装器沿用 AppId、原安装范围和原目录，核对目标文件的产品标记。便携版保留原有 portable_data。请勿直接在压缩包内启动。
3. 兼容版安装会明确提示保护差异。切回普通版时也会提示。遇到同名无关程序或无法识别原文件时停止安装，保留现场。产品名称检查是防误覆盖措施，不能代替数字签名。
4. 内置更新仅采用正式发布中的匹配包。普通版和兼容版的文件名、签名目标和程序标识分别核对。缺少匹配包时只提示查看官方发布页。兼容版不会自动换成普通版，两种程序共用原数据。
5. 更新操作只替换主程序。启动健康确认失败且目标未被外部更改时尝试还原。若有其他进程占用、原文件变动或备份不符，保留恢复副本供人工核查。手动安装、手动复制和内置更新的恢复能力不同，安装前的备份仍需保留。

安装器行为可查阅 [Inno Setup 原安装范围](https://jrsoftware.org/inno-setup/documentation/topic_setup_usepreviousprivileges.htm) 和 [原目录](https://jrsoftware.org/ishelp/topic_setup_usepreviousappdir.htm)。

## 开发者复跑

Windows x64、仓库锁定的 .NET SDK 10.0.405 和 PowerShell 7.4 以上。卸载器使用 Windows 的 .NET Framework 编译器。普通版与兼容版必须用独立构建目录。以下命令只生成本地文件，不签名、不发布。

```powershell
$out = Join-Path $env:TEMP ("safehouse-" + [guid]::NewGuid().ToString("N"))
pwsh -NoProfile -File tools/Publish-Desktop.ps1 -OutputDirectory $out
pwsh -NoProfile -File tools/Publish-Desktop.ps1 -OutputDirectory $out -Compatibility
```

脚本每次使用新的中间目录，拒绝覆盖目标。仅在本机依赖已缓存时可用 `-OfflineSource` 指向本地包源，走锁定的离线还原。构建结束会核对 EXE 中的扩展标志、架构和描述，再执行无窗口检查。该检查加载 WPF 资源和内存数据库，不读取游戏库或配置，不发出网络请求。它不能证明完整主窗口、驱动或 Steam 能正常运行。

| 检查 | 预期 |
| --- | --- |
| 主程序加 `--safehouse-check-startup win-x64` | 普通版返回 0，兼容版返回 41 |
| 主程序加 `--safehouse-check-startup win-x64-compat` | 兼容版返回 0，普通版返回 41 |
| 数据库本机组件无法加载或查询不通过 | 已进入诊断路径时返回 42，宿主更早退出时可能得到系统错误码 |
| 无法读写数据目录 | 正常启动显示原因，更新确认进程不弹窗，返回 28 |

使用安装脚本时，SourceDir 指向匹配目录，普通版为 win-x64，兼容版为 win-x64-compat。仅做隔离验证时，必须在临时目录编译 IsolatedSmoke 变体，禁用卸载登记、快捷方式与启动操作。无交互验证切换保护设置需要显式传入 `/ConfirmHostChange=1`。不得用测试签名替换正式公钥。

继续兼容性验收时应按补丁水平、系统架构、安装方式和目录权限分组。优先验证目标旧系统首次启动、普通版到兼容版、原目录升级后再次启动、升级失败恢复、兼容版回到普通版。另查非 ASCII 路径、较长路径、受限的 TEMP、便携盘断连、企业应用控制和多显示器缩放。无法取得对应系统的项目要继续标为待验。
