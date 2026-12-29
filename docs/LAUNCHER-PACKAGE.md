# 启动器独立发行约定 · 3.6 阶段 3

## 支持范围

主程序和启动器独立编号、独立校验，在同一源码树维护。阶段 3 的开发版已接入两个固定来源、分项下载与验签。验证只使用模拟发行源。未创建启动器公开仓库，未启用启动器替换、跨重启恢复和更新后卸载清理。

## 版本和构建

- 主程序沿用 `Directory.Build.props`。原生启动器只读 `src/SafehouseLauncher/version.txt`，当前值为 `1.0.0`。每段为无前导零的十进制数，范围 0–65535。内部构建可用 `-rc.N`，N 为正整数。正式签名脚本只接收稳定三段版本。
- 启动器 ProductVersion 为完整版本，FileVersion 由核心三段追加 .0 派生。Comments 的 `Safehouse.Launcher.Protocol/1` 标识本代启动接口，普通和兼容目标共用一份原生 x64 启动器。版本资源仅用于构建识别和诊断。
- 只有实际发行新启动器时提升启动器版本。不得用同一个正式版本号重新分发不同字节。先在可信的本地工作区构建一份 L，分别传给两个主程序目标。单独构建 Desktop 时省略 `-LauncherExe` 仍会自动构建 L。复用既有 EXE 之前必须确认其可信来源，构建脚本会运行其 `--check`。
- 双目标编译前仍检查主程序各自的 CET 标志、相同版本和修订、卸载器身份。两套启动器须通过同一版本源、协议、原生 GUI PE 核验及字节比较。保持选择的宿主，绝不靠启动器改目标。

在仓库根目录用 PowerShell 7.4+，指定 Zig 0.14.1。以下命令不签名、不上传、不安装。输出目录应是新路径。

~~~powershell
$out = Join-Path $PWD "artifacts\candidate"
& ./tools/Build-Launcher.ps1 -OutputDirectory "$out\native"
$launcher = Join-Path $out 'native\SafehouseLauncher.exe'
& ./tools/Publish-Desktop.ps1 -OutputDirectory $out -LauncherExe $launcher
& ./tools/Publish-Desktop.ps1 -OutputDirectory $out -Compatibility -LauncherExe $launcher
& ./installer/Verify-CombinedSources.ps1 -StandardExe "$out\win-x64\L4D2Mods.Desktop.exe" -CompatibilityExe "$out\win-x64-compat\L4D2Mods.Desktop.exe"
~~~

## 签名包

| 项目 | 主程序 V1 | 启动器 |
|---|---|---|
| 仓库标识 | `LOUISKADE/l4d2modmanager` | `LOUISKADE/l4d2modmanager-launcher`（预留，未建仓） |
| 目标标识 | `win-x64` 或 `win-x64-compat` | `launcher-win-x64` |
| 资产 | `L4D2ModManager-Update-v{版本}-{目标}.zip` | `SafehouseLauncher-Update-v{版本}-win-x64.zip` |
| 根目录 EXE | `L4D2Mods.Desktop.exe` | `SafehouseLauncher.exe` |
| 归档与解压后单文件上限 | 各 512 MiB | 各 8 MiB |
| 暂存叶名 | `candidate.exe` | `launcher-candidate.exe` |

每包恰好有表中固定 EXE 和 `update.sig`。固定签名原文为 ASCII，顺序是仓库标识、目标标识、小写 v 加稳定版号、实际 EXE 十进制字节数、大写 SHA-256 十六进制摘要。每行用 LF 结束，末尾保留一个 LF。签名为 ECDSA P-256、SHA-256、64 字节 IEEE P1363。组件和目标由本地受信调用方选择。改 ZIP 名、改条目名或互换签名都不能转换用途。

`tools/New-UpdatePackage.ps1` 使用互斥输入 `-DesktopExe` 和 `-LauncherExe`，其余仍是 `-SigningKeyPath` 与 `-OutputDirectory`。不接受命令行公钥或自定义仓库。签名私钥必须匹配固定公钥，并在获授权的 Windows 用户环境中解封。签名只在离线发行流程使用。写入压缩包的同时计算摘要，避免二次读取大 EXE。

可选 `-ProofPath` 将五行原文与 64 字节签名直接拼接成该文件的本地凭据。使用已有目录下各不相同的新路径。它不进入 ZIP。准备完整包时只保留对应组件的凭据，现阶段安装器尚未接管其落盘和清理。输出不覆盖同名文件。若凭据已经生成但 ZIP 目标在最后一步被占用，脚本报错并保留该凭据，此轮不能作为完整产物交付。

## 读取与恢复边界

- `SignedUpdate.Verify` 仍仅验证当前 Desktop，返回 SHA-256。需要独立凭据时调用 `VerifyPackage` 并显式传入 `UpdateTarget.Current` 或 `UpdateTarget.Launcher`，版本只同本组件比较。
- 无暂存目录时只确认更新包结构、目标、稳定版递增、实际字节数、摘要和签名。指定私有暂存目录后，L 会关闭写句柄，重新锁住小文件复核摘要、原生 PE、接口与版本。D 原有助手仍单独核对宿主身份。不能将 ZIP 通过等同于真实启动成功。
- `VerifyFile` 按持有的签名凭据核对现有文件的实际内容，允许核对已安装的同版本。此接口不授予安装、删除、跨版本降级、接管未知目录或执行程序的权限。调用方仍须保护目录、文件身份、进程占用、备份和健康确认。
- 为保护 V1 旧客户端，后续在线发行须维持旧 L + 新 D、新 L + 旧 D、新 L + 新 D、原组合和直接打开 D 的兼容性。若破坏兼容，不能指望两个仓库同时更新，需另行安排完整迁移。
- 现有助手只接受 D。即使 L 已验签，勾选 L 时也不能交接给该助手。安装器防降级、更新后卸载归属、独立回退和正式注册验收仍待完成。

## 阶段 3 的双来源行为

1. 每轮由一个调度器预约，先检查当前 D，再检查本地可识别的 L。自动检查可关闭，手查仍受限流。未识别或缺失的 L 引导使用完整包，不假定一个可覆盖的低版本。PE 元数据只用于比较，不授予写权限。
2. 两个客户端复用 HTTP 连接和固定的 `UpdateTarget`。按目标缓存 1 分钟及 ETag。API 请求串行，明确限流时等待 Retry-After 和适用的额度重置时间中较晚的一个。下载域单独退避。冷却和缓存只在当前进程内。某源 404、超时、资产缺失不影响另一源的检查结果。
3. 旧版偏好文件的跳过和提醒字段保留给首次写入的主程序目标，另一主程序目标和启动器分别存储。多窗口共用检查时间和预约，仅在本机目录读取启动器状态。自动检查不下载。每个版本的提醒间隔为 24 小时。
4. 用户确认后按所选项串行下载，核对大小、地址、可用摘要及固定角色的签名。普通传输失败后保留另一项，重试先核对已验文件的卷、文件 ID、长度、SHA-256 和路径，再补缺项。不做跨窗口或跨重启的下载续传。取消、清理或关闭仅删除本次拥有且未变动的文件。
5. 元数据冲突、摘要不符或签名失败会阻止重启，不能通过去掉勾选绕开。仅选 D 时沿用重启前复验、保存草稿和原有单文件更新。L 此处只验容器，实际暂存时的原生身份、协议及本机可信归属检查属于独立安装流程。
6. 自动化回归覆盖 `Rc7ReleaseClientTests`、`DualFeedPreferencesTests`、`DualDownloadTests`、`Rc7UpdateArchiveTests` 与 `DualPanel_compact_choices_status_and_notes_in_both_languages`，均不需要访问真实发行源。
