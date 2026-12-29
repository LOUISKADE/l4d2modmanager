# 启动器与主程序单源发行约定 · v3.5.3（方案 A）

## 架构结论（方案 A）

经两轮独立架构审查（2026-12-30），`v3.5.3` 收敛为 **Desktop 单一 V1 在线更新源 + 官方完整包维护启动器**：

1. **单一在线更新源（`LOUISKADE/l4d2modmanager`）**：不再创建第二个启动器公开仓库，不再维护双源更新界面，也不启用进程内自动替换启动器（方案 S1 的 `LauncherSyncService` 与主程序内嵌资源已移除，彻底消除多实例并发覆盖、断电未确认跳过与双标签误删风险）。
2. **启动器维护方式**：`SafehouseLauncher.exe`（当前版本 `1.0.0`，协议 `Safehouse.Launcher.Protocol/1`，最低宿主版本 `3.5.3`）仅由官方完整安装包和便携包安装与维修。软件更新面板只读展示同目录启动器状态（`Present` / `Missing` / `Unrecognized`），并明确提示在线更新仅更新主程序。
3. **只读目录阻断**：在线更新在检查、下载与重启前实时复核目标目录及宿主文件可写性（排除 UNC 与盘根）；不可写时阻断下载/重启并引导使用官方完整安装包。
4. **卸载精确归属**：`installer/L4D2ModManager.iss` 恢复原包精确 `LauncherHash`（二合一含 `CompatLauncherHash`）SHA-256 校验，仅删除与安装包逐字节一致的启动器；删除被占用失败时记录日志并在交互式卸载下提示用户手动清理。

## 版本和构建

- 主程序沿用 `Directory.Build.props`（当前 `3.5.3` / `3.5.3.0`）。原生启动器只读 `src/SafehouseLauncher/version.txt`（当前 `1.0.0`），拒绝低于 `3.5.3` 的旧宿主。
- `tools/Get-DesktopTarget.ps1`、`tools/Get-LauncherVersion.ps1`、`tools/New-UpdatePackage.ps1` 与 `installer/Verify-CombinedSources.ps1` 均兼容长路径（`\\?\` 前缀）读取 PE `FileVersionInfo`。
- 两个主程序目标（`win-x64` 与 `win-x64-compat`）共用同一次 Zig `0.14.1` 构建的原生 `SafehouseLauncher.exe`。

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

每包恰好包含 `L4D2Mods.Desktop.exe` 和 `update.sig`。签名算法保持 V1 不变（ECDSA P-256、SHA-256、64 字节 IEEE P1363），公钥嵌入 `src/L4D2Mods.Infrastructure/Updates/ReleaseKey.pem`。私钥由 Windows 当前用户 DPAPI 保护保存在仓库外（`%LOCALAPPDATA%\L4D2ModManager-ReleaseKeys\release-key.dpapi`），严禁提交或外泄。

## 仍待实机验收项

- Windows 10 21H2 `19044.1826` 硬件 CET 影子栈实机/来宾对照。
- 正式注册表路径与 UAC 权限下的真实安装、升级、二合一宿主切换与系统设置卸载。
- 真实 Steam / Left 4 Dead 2 端到端冒烟验证。
