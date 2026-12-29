# 启动器与主程序同源随包 · 3.6（方案 S1）

## 架构结论（方案 S1）

自 3.6 起，启动器不再单独建仓、不再维护第二套在线更新源，也不采用 `H -> L -> D` 三跳替换。在线更新收敛为单一 V1 发行源（`LOUISKADE/l4d2modmanager`）：

1. 构建期（`tools/Publish-Desktop.ps1`）先构建/核验原生 `SafehouseLauncher.exe`（当前版本 `1.0.0`，协议 `Safehouse.Launcher.Protocol/1`），再通过 MSBuild 属性 `SafehouseEmbeddedLauncher` 将其作为托管内嵌资源 `Safehouse.EmbeddedLauncher` 编译进 `L4D2Mods.Desktop.exe`，同时在发布目录保留同字节 `SafehouseLauncher.exe` 并在加读锁状态下二次复核 SHA-256。
2. 运行期（`LauncherSyncService`）仅在主程序正常启动、健康确认信号置位（非恢复模式）且首帧加载成功后，将内嵌启动器解出到 `%TEMP%` 校验。仅在本地缺失/不可识别（经安全策略允许）或内嵌稳定版严格递增，且目录可写、游戏与启动器均未运行时，通过 `File.Replace` 带备份原子替换并执行 `--check` 自检（移除 `SAFEHOUSE_READY_TOKEN`）。自检失败（含进程无法启动的长路径场景返回 `-1`）立即回滚并清理临时目录；若回滚遇冲突或篡改，保留备份并标为 `NeedsManualRepair`。
3. 更新界面收敛为单源（`Components = [Desktop]`），仅在只读文本中展示同目录启动器与内嵌版本的同步状态。在只读安装目录下，更新入口在下载和重启前直接阻断并提示使用完整安装包（管理员权限）。`UpdatePreferences` 保留可空 `Launcher` 属性以兼容旧版 JSON。

## 版本和构建

- 主程序沿用 `Directory.Build.props`。原生启动器只读 `src/SafehouseLauncher/version.txt`，当前值为 `1.0.0`。每段为无前导零的十进制数，范围 0–65535。内部构建可用 `-rc.N`，N 为正整数。正式签名脚本只接收稳定三段版本。
- 启动器 ProductVersion 为完整版本，FileVersion 由核心三段追加 `.0` 派生。Comments 的 `Safehouse.Launcher.Protocol/1` 标识本代启动接口，普通和兼容目标共用一份原生 x64 启动器。
- 只有实际升级启动器时提升 `src/SafehouseLauncher/version.txt`。先构建一份确认来源的 L，再分别传入普通版与兼容版 `Publish-Desktop.ps1`。脚本会自动将其嵌入主程序资源。
- `installer/Verify-CombinedSources.ps1` 与 `tools/Get-LauncherVersion.ps1` 已兼容长路径（`\\?\` 前缀）读取 `FileVersionInfo`。

在仓库根目录用 PowerShell 7.4+，指定 Zig 0.14.1。以下命令不签名、不上传、不安装。输出目录应是新路径。

~~~powershell
$out = Join-Path $PWD "artifacts\candidate"
& ./tools/Build-Launcher.ps1 -OutputDirectory "$out\native"
$launcher = Join-Path $out 'native\SafehouseLauncher.exe'
& ./tools/Publish-Desktop.ps1 -OutputDirectory $out -LauncherExe $launcher
& ./tools/Publish-Desktop.ps1 -OutputDirectory $out -Compatibility -LauncherExe $launcher
& ./installer/Verify-CombinedSources.ps1 -StandardExe "$out\win-x64\L4D2Mods.Desktop.exe" -CompatibilityExe "$out\win-x64-compat\L4D2Mods.Desktop.exe"
~~~

## 签名包（主程序单一 V1 源）

| 项目 | 主程序 V1 |
|---|---|
| 仓库标识 | `LOUISKADE/l4d2modmanager` |
| 目标标识 | `win-x64` 或 `win-x64-compat` |
| 资产 | `L4D2ModManager-Update-v{版本}-{目标}.zip` |
| 根目录 EXE | `L4D2Mods.Desktop.exe` |
| 归档与解压后单文件上限 | 各 512 MiB |
| 暂存叶名 | `candidate.exe` |

每包恰好包含 `L4D2Mods.Desktop.exe` 和 `update.sig`。签名算法与格式保持 V1 不变（ECDSA P-256、SHA-256、64 字节 IEEE P1363）。`SignedUpdate.ReadVersionInfo` 与 `SignedUpdate.VerifyLauncherImage` 统一处理 `LongPathsEnabled=0` 下的长路径（`>= 248` 字符自动加 `\\?\` 前缀）PE 元数据与协议核验。

## 安装器与卸载器加固

- `installer/L4D2ModManager.iss` 已移除硬编码启动器哈希，改为解析打包启动器四段版本（`LauncherVer0..3`），通过 `ShouldInstallLauncher` 在维修或二合一宿主切换时保留严格更新的正版 `SafehouseLauncher.exe`。
- 卸载步骤 `CurUninstallStepChanged` 在删除 `SafehouseLauncher.exe` 前校验 `ProductLabel(Dir, '{#LauncherName}') = 'Safehouse Launcher'` 且非重解析点，避免误删外部同名文件，并确保在线同步升级后的新版正版启动器也能被正确移除。
- `src/L4D2Mods.Uninstaller/Program.cs` 确认文案同步更新为 `SafehouseLauncher.exe（仅移除经核验的安全屋启动器）`。

## 仍待实机验收项

- Windows 10 21H2 `19044.1826` 硬件 CET 影子栈实机/来宾对照。
- 正式注册表路径下的真实安装、升级、二合一宿主切换与卸载。
- 真实 Steam / Left 4 Dead 2 端到端冒烟验证。
- 离线生产私钥签名流程（本轮未使用生产私钥，未创建公开启动器仓库，未推送）。
