using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace L4D2Mods.Uninstaller
{
    internal static class Program
    {
        private const string MainExeName = "L4D2Mods.Desktop.exe";
        private const string UninstallerExeName = "Uninstall.exe";
        private const string InnoUninsExeName = "unins000.exe";
        private const string InnoUninsDatName = "unins000.dat";
        private const string LocalDataFolderName = "L4D2ModManager";
        private const string PortableDataFolderName = "portable_data";
        private const string InnoUninstallRegSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9D4F2A-4D2B-4B5A-9C3E-71F6A8C5D402}_is1";

        private static readonly HashSet<string> AllowlistedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            MainExeName,
            UninstallerExeName
        };

        private const string HelperPrefix = "l4d2mods-selfclean-";
        private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

        [STAThread]
        private static int Main(string[] args)
        {
            // 内部自清理辅助模式（无 cmd.exe，直接按字面路径执行 File.Delete / 非递归 Directory.Delete）
            if (args.Length > 0 && string.Equals(args[0], "--self-clean", StringComparison.OrdinalIgnoreCase))
            {
                return args.Length == 2 ? RunSelfCleanHelper(args[1]) : 1;
            }

            bool silent = false;
            bool dryRun = false;
            bool purgeData = false;
            bool closeRunning = false;
            string overrideDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? string.Empty;
                if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/S", StringComparison.OrdinalIgnoreCase))
                    silent = true;
                else if (a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                    dryRun = true;
                else if (a.Equals("--purge-data", StringComparison.OrdinalIgnoreCase))
                    purgeData = true;
                else if (a.Equals("--close-running", StringComparison.OrdinalIgnoreCase))
                    closeRunning = true;
                else if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                    overrideDir = a.Substring("--dir=".Length).Trim('"');
            }

            try
            {
                return Uninstall(silent, dryRun, purgeData, closeRunning, overrideDir);
            }
            catch (Exception ex)
            {
                ReportError(silent, "无法安全确认安装或数据目录，卸载已中止。" + ex.Message);
                return 2;
            }
        }

        private static int Uninstall(bool silent, bool dryRun, bool purgeData, bool closeRunning, string overrideDir)
        {
            string selfPath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            string installDir = Path.GetDirectoryName(selfPath);
            // External directories are for inspection only. A real operation always uses
            // the executing uninstaller's directory, even for paths differing only by case.
            if (overrideDir != null)
            {
                if (string.IsNullOrWhiteSpace(overrideDir)) return 2;
                if (dryRun) installDir = Path.GetFullPath(overrideDir);
                else if (!IsDirectChildOf(selfPath, overrideDir))
                {
                    ReportError(silent, "请使用要卸载的管理器目录中的 Uninstall.exe。");
                    return 2;
                }
            }

            if (string.IsNullOrEmpty(installDir) || !Directory.Exists(installDir))
            {
                ReportError(silent, "无法定位程序所在目录，卸载已安全中止。");
                return 2;
            }

            if (IsRootDirectory(installDir))
            {
                ReportError(silent, "安全拦截：禁止在磁盘根目录执行卸载操作。");
                return 3;
            }

            string innoExeCandidate = Path.Combine(installDir, InnoUninsExeName);
            string innoDatCandidate = Path.Combine(installDir, InnoUninsDatName);
            bool hasInnoFiles = File.Exists(innoExeCandidate) || File.Exists(innoDatCandidate);

            string verifiedInnoExe = null;
            string innoVerifyError = null;
            bool isVerifiedInnoSetup = false;
            if (hasInnoFiles)
            {
                isVerifiedInnoSetup = VerifyRegisteredInnoSetup(installDir, out verifiedInnoExe, out innoVerifyError);
            }

            // 解析当前实例实际使用的数据目录（与主程序 AppDataPaths 优先级完全对齐）
            string dataDirMode;
            string activeDataDir = ResolveInstanceDataDir(installDir, out dataDirMode);
            bool hasActiveData = !string.IsNullOrEmpty(activeDataDir) && Directory.Exists(activeDataDir);

            List<string> targetFiles = FindAllowlistedFiles(installDir);
            int unrelatedFileCount;
            int unrelatedDirCount;
            CountUnrelatedEntries(installDir, isVerifiedInnoSetup, out unrelatedFileCount, out unrelatedDirCount);

            if (dryRun)
            {
                // A redirected WinExe stream otherwise uses the system code page, losing
                // non-ANSI filenames and disagreeing with ReportError's UTF-8 output.
                using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                {
                    output.WriteLine("MODE=" + (isVerifiedInnoSetup ? "InnoSetup" : (hasInnoFiles ? "InnoRefused" : "Portable")));
                    output.WriteLine("INSTALL_DIR=" + installDir);
                    output.WriteLine("TARGET_FILES=" + string.Join(";", targetFiles.ToArray()));
                    output.WriteLine("UNRELATED_FILES_PRESERVED=" + unrelatedFileCount);
                    output.WriteLine("UNRELATED_DIRS_PRESERVED=" + unrelatedDirCount);
                    output.WriteLine("DATA_DIR_MODE=" + dataDirMode);
                    output.WriteLine("LOCAL_DATA_DIR=" + (activeDataDir ?? string.Empty));
                    output.WriteLine("PURGE_DATA=" + purgeData);
                    if (!string.IsNullOrEmpty(innoVerifyError))
                    {
                        output.WriteLine("INNO_REFUSE_REASON=" + innoVerifyError);
                    }
                }
                return hasInnoFiles && !isVerifiedInnoSetup ? 8 : 0;
            }

            // 若同目录出现 unins000.exe/dat 但系统卸载登记校验未通过，严禁委托执行不受信任程序！
            if (hasInnoFiles && !isVerifiedInnoSetup)
            {
                ReportError(silent, "安全拦截：检测到同目录存在 unins000.exe/unins000.dat，但系统正式安装登记校验未通过（" + innoVerifyError + "），已拒绝委托并中止卸载。");
                return 8;
            }

            string mainExePath = Path.Combine(installDir, MainExeName);
            if (!IsDesktopBinary(mainExePath))
            {
                ReportError(silent, "未找到可确认的安全屋主程序。文件和设置均已保留。");
                return 2;
            }

            if (!silent)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var dlg = new ConfirmUninstallForm(installDir, isVerifiedInnoSetup, targetFiles, unrelatedFileCount, unrelatedDirCount, activeDataDir, dataDirMode, hasActiveData, purgeData))
                {
                    if (dlg.ShowDialog() != DialogResult.OK)
                    {
                        return 0;
                    }
                    purgeData = dlg.PurgeLocalData;
                    closeRunning = true;
                }
            }

            // 1. 检查是否仅在当前目录运行着 L4D2Mods.Desktop.exe（绝不误杀其他目录进程）
            if (!EnsureSameDirProcessStopped(mainExePath, closeRunning, silent))
            {
                return 4;
            }

            // Files and the portable directory can change while confirmation is open.
            if (!IsDesktopBinary(mainExePath)) return 2;

            // 2. 可选清理当前实例实际使用的数据目录（默认保留，绝不触碰其他实例的数据或游戏目录）
            if (purgeData && hasActiveData)
            {
                try
                {
                    if (!IsSafeDataDirForInstance(activeDataDir, installDir, dataDirMode))
                    {
                        ReportError(silent, "无法确认数据目录只属于本实例。已保留目录并中止清理，请取消清除数据选项。");
                        return 5;
                    }
                    Directory.Delete(activeDataDir, true);
                }
                catch (Exception ex)
                {
                    ReportError(silent, "清理当前实例数据目录失败：" + ex.Message);
                    return 5;
                }
            }

            // 3A. 已核验的 Inno Setup 安装模式：委托给经 AppId/InstallLocation/UninstallString/PE 核验的 unins000.exe
            if (isVerifiedInnoSetup)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = verifiedInnoExe,
                        Arguments = silent ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : "/SILENT /NORESTART",
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetTempPath()
                    };
                    int code = 0;
                    using (Process p = Process.Start(psi))
                    {
                        if (p == null) return 6;
                        if (silent) code = p.WaitForExit(60000) ? p.ExitCode : 6;
                    }
                    if (code == 0 && IsDirectChildOf(selfPath, installDir))
                    {
                        ScheduleLiteralSelfCleanup(selfPath, installDir, !IsProtectedDirectory(installDir));
                    }
                    return code;
                }
                catch (Exception ex)
                {
                    ReportError(silent, "启动 Inno Setup 卸载程序失败：" + ex.Message);
                    return 6;
                }
            }

            // 3B. 便携版 / 单文件模式：严格白名单逐文件删除，无 cmd.exe，绝不递归删除目录！
            try
            {
                if (!IsDesktopBinary(mainExePath)) return 2;
                File.Delete(mainExePath);

                if (!silent)
                {
                    string msg = "已完成 L4D2 安全屋 MOD 管理器的安全卸载。\r\n\r\n" +
                                 "· 仅移除了管理器自身文件；\r\n" +
                                 (unrelatedFileCount + unrelatedDirCount > 0
                                     ? string.Format("· 同目录下的 {0} 个其他文件与 {1} 个文件夹已完整保留，未做任何修改；\r\n", unrelatedFileCount, unrelatedDirCount)
                                     : "· 空程序目录将在关闭本提示后自动移除；\r\n") +
                                 "· L4D2 游戏本体、创意工坊 MOD 与 addonlist.txt 均未触碰。";
                    MessageBox.Show(msg, "卸载完成 · L4D2 安全屋 MOD 管理器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }

                // Start the helper only when ready to exit. The user can leave the dialog open.
                ScheduleLiteralSelfCleanup(selfPath, installDir, !IsProtectedDirectory(installDir));
                return 0;
            }
            catch (Exception ex)
            {
                ReportError(silent, "卸载过程中发生错误：" + ex.Message);
                return 7;
            }
        }

        /// <summary>
        /// 严格核验 Inno Setup 正式安装登记：AppId 存在 + InstallLocation 与当前目录完全一致 + UninstallString 指向同目录 unins000.exe + PE 身份有效。
        /// </summary>
        private static bool VerifyRegisteredInnoSetup(string installDir, out string verifiedExe, out string error)
        {
            verifiedExe = null;
            error = null;

            string expectedDir = NormalizeDir(installDir);
            string expectedExe = Path.GetFullPath(Path.Combine(expectedDir, InnoUninsExeName));
            string expectedDat = Path.GetFullPath(Path.Combine(expectedDir, InnoUninsDatName));

            if (!File.Exists(expectedExe) || !File.Exists(expectedDat))
            {
                error = "缺少完整的 unins000.exe 或 unins000.dat";
                return false;
            }

            RegistryKey[] roots = new[] { Registry.CurrentUser, Registry.LocalMachine };
            bool foundAppId = false;
            string mismatchDetail = null;

            foreach (RegistryKey root in roots)
            {
                try
                {
                    using (RegistryKey key = root.OpenSubKey(InnoUninstallRegSubKey, false))
                    {
                        if (key == null) continue;
                        foundAppId = true;

                        string regInstallLoc = key.GetValue("InstallLocation") as string;
                        string regUninstall = key.GetValue("UninstallString") as string;
                        string regDisplayName = key.GetValue("DisplayName") as string;

                        if (string.IsNullOrWhiteSpace(regInstallLoc))
                        {
                            mismatchDetail = "注册表缺少 InstallLocation";
                            continue;
                        }

                        string normRegDir = NormalizeDir(regInstallLoc);
                        if (!string.Equals(normRegDir, expectedDir, StringComparison.OrdinalIgnoreCase))
                        {
                            mismatchDetail = string.Format("注册表 InstallLocation（{0}）与当前目录（{1}）不一致", normRegDir, expectedDir);
                            continue;
                        }

                        string parsedUninsExe = ExtractExecutablePath(regUninstall);
                        if (string.IsNullOrWhiteSpace(parsedUninsExe)
                            || !string.Equals(Path.GetFullPath(parsedUninsExe), expectedExe, StringComparison.OrdinalIgnoreCase))
                        {
                            mismatchDetail = "注册表 UninstallString 未指向本目录的 unins000.exe";
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(regDisplayName)
                            || (regDisplayName.IndexOf("L4D2", StringComparison.OrdinalIgnoreCase) < 0
                                && regDisplayName.IndexOf("LEFT 4 DEAD 2", StringComparison.OrdinalIgnoreCase) < 0))
                        {
                            mismatchDetail = "注册表 DisplayName 与 L4D2 MOD 管理器不符";
                            continue;
                        }

                        // 校验 PE 文件身份信息，拒绝伪造脚本/无关可执行文件
                        if (!IsValidInnoUninstallerBinary(expectedExe))
                        {
                            mismatchDetail = "unins000.exe 文件版本信息不符合 Inno Setup 卸载器特征";
                            continue;
                        }

                        verifiedExe = expectedExe;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    mismatchDetail = ex.Message;
                }
            }

            error = foundAppId
                ? (mismatchDetail ?? "卸载登记校验不匹配")
                : "系统中未找到本应用 AppId 的正式安装登记";
            return false;
        }

        private static bool IsDesktopBinary(string path)
        {
            if (!IsPlainFile(path)) return false;
            var version = FileVersionInfo.GetVersionInfo(path);
            return version.ProductName == "L4D2ModManager" &&
                (version.FileDescription == "L4D2Mods.Desktop" ||
                 version.FileDescription == "L4D2Mods.Desktop (Compatibility)");
        }

        private static bool IsPlainFile(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            for (var dir = file.Directory; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        private static bool IsValidInnoUninstallerBinary(string exePath)
        {
            try
            {
                // 校验 MZ 头与 Inno Setup 卸载器 PE 版本资源特征
                byte[] header = new byte[2];
                using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Read(header, 0, 2) < 2 || header[0] != 0x4D || header[1] != 0x5A)
                        return false;
                }

                FileVersionInfo vi = FileVersionInfo.GetVersionInfo(exePath);
                string combined = ((vi.FileDescription ?? "") + " " + (vi.ProductName ?? "") + " " + (vi.Comments ?? "") + " " + (vi.LegalCopyright ?? "")).ToLowerInvariant();
                return combined.Contains("inno") || combined.Contains("uninstall") || combined.Contains("setup") || combined.Contains("l4d2");
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractExecutablePath(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return null;
            string trimmed = commandLine.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int endQuote = trimmed.IndexOf('"', 1);
                if (endQuote > 1) return trimmed.Substring(1, endQuote - 1);
            }

            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                return trimmed.Substring(0, exeIdx + 4).Trim('"');
            }

            return trimmed.Trim('"');
        }

        /// <summary>
        /// 无 cmd.exe 自清理：将自身复制到 %TEMP%，通过 UTF-8 字面清单文件传递精确路径，
        /// 等待父进程退出后仅删除单个 Uninstall.exe 并以非递归 Directory.Delete(dir, false) 清理空目录。
        /// </summary>
        private static void ScheduleLiteralSelfCleanup(string selfPath, string installDir, bool tryRemoveEmptyDir)
        {
            if (!string.Equals(Path.GetFileName(selfPath), UninstallerExeName, StringComparison.OrdinalIgnoreCase))
                return;
            string tempDir = Path.GetTempPath();
            string token = Guid.NewGuid().ToString("N");
            string helperExe = Path.Combine(tempDir, HelperPrefix + token + ".exe");
            string specFile = Path.Combine(tempDir, HelperPrefix + token + ".spec");

            File.Copy(selfPath, helperExe, false);
            string specContent = string.Join("\n", new[]
            {
                "PID=" + CurrentProcessId(),
                "SELF=" + Path.GetFullPath(selfPath),
                "DIR=" + Path.GetFullPath(installDir),
                "RMDIR=" + (tryRemoveEmptyDir ? "1" : "0")
            });
            using (var stream = new FileStream(specFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(specContent);

            var psi = new ProcessStartInfo
            {
                FileName = helperExe,
                Arguments = "--self-clean \"" + specFile + "\"",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false,
                WorkingDirectory = tempDir
            };
            using (Process helper = Process.Start(psi))
                if (helper == null) throw new IOException("无法启动卸载清理程序。");
        }

        private static int CurrentProcessId()
        {
            using (Process self = Process.GetCurrentProcess()) return self.Id;
        }

        private static bool IsCleanupPair(string helper, string spec)
        {
            var name = Path.GetFileNameWithoutExtension(helper);
            Guid token;
            return IsDirectChildOf(helper, Path.GetTempPath()) &&
                name.StartsWith(HelperPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.Substring(HelperPrefix.Length), "N", out token) &&
                string.Equals(Path.GetExtension(helper), ".exe", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(spec, Path.ChangeExtension(helper, ".spec"), StringComparison.OrdinalIgnoreCase) &&
                IsPlainFile(helper) && IsPlainFile(spec);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int value, int size);

        // Verify and remove the same open file, not whatever happens to be at the path later.
        private static bool DeleteMatchingUninstaller(string helper, string target)
        {
            const uint ReadAndDelete = 0x80010000;
            const uint OpenReparsePoint = 0x00200000;
            const int FileDispositionInfo = 4;
            if (!IsPlainFile(target)) return false;
            using (var handle = CreateFileW(target, ReadAndDelete, FileShare.Read, IntPtr.Zero,
                FileMode.Open, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid) return false;
                using (var source = File.OpenRead(helper))
                using (var file = new FileStream(handle, FileAccess.Read))
                using (var hash = SHA256.Create())
                {
                    if (file.Length != source.Length ||
                        Convert.ToBase64String(hash.ComputeHash(file)) != Convert.ToBase64String(hash.ComputeHash(source)))
                        return false;
                    int delete = 1;
                    return SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, sizeof(int));
                }
            }
        }

        private static int RunSelfCleanHelper(string specPath)
        {
            string helperPath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            bool paired = false;
            try
            {
                if (!IsCleanupPair(helperPath, specPath)) return 1;
                paired = true;
                if (new FileInfo(specPath).Length > 8192) return 1;
                string[] lines = File.ReadAllLines(specPath, Encoding.UTF8);
                int pid;
                if (lines.Length != 4 || !lines[0].StartsWith("PID=", StringComparison.Ordinal) ||
                    !int.TryParse(lines[0].Substring(4), out pid) || pid <= 0 ||
                    !lines[1].StartsWith("SELF=", StringComparison.Ordinal) ||
                    !lines[2].StartsWith("DIR=", StringComparison.Ordinal) ||
                    (lines[3] != "RMDIR=0" && lines[3] != "RMDIR=1")) return 1;

                string target = lines[1].Substring(5);
                string dir = lines[2].Substring(4);
                if (!string.Equals(target, Path.GetFullPath(Path.Combine(dir, UninstallerExeName)), StringComparison.OrdinalIgnoreCase)
                    || !IsDirectChildOf(target, dir) || IsRootDirectory(dir)) return 1;

                try
                {
                    using (var parent = Process.GetProcessById(pid))
                        if (!parent.WaitForExit(15000)) return 1;
                }
                catch (ArgumentException) { /* Parent already exited. */ }

                if (!DeleteMatchingUninstaller(helperPath, target)) return 1;
                if (lines[3] == "RMDIR=1" && !IsProtectedDirectory(dir))
                    TryRemoveEmptyDirectory(dir);
                return 0;
            }
            catch { return 1; }
            finally
            {
                if (paired)
                {
                    try { File.Delete(specPath); } catch { }
                    TryScheduleSelfDelete(helperPath);
                    try { MoveFileEx(helperPath, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }
                }
            }
        }

        /// <summary>
        /// 零 cmd.exe / 零命令行路径拼接的自删调度：
        /// 1. 严格校验待删副本必须直接位于 %TEMP% 且文件名符合 l4d2mods-selfclean-*.exe；
        /// 2. 仅通过环境变量（L4D2MODS_CLEANUP_EXE / L4D2MODS_CLEANUP_PID）把字面路径传给静态常量脚本，
        ///    彻底杜绝 %VAR%、&amp;、|、^、空格、CJK 等字符注入风险。
        /// </summary>
        private const string StaticSelfDeletePsScript =
            "$p = $env:L4D2MODS_CLEANUP_EXE; " +
            "$id = 0; " +
            "if ([int]::TryParse($env:L4D2MODS_CLEANUP_PID, [ref]$id) -and $id -gt 0) { " +
            "  try { $pr = Get-Process -Id $id -ErrorAction SilentlyContinue; if ($pr) { $pr.WaitForExit(10000) | Out-Null } } catch {} " +
            "}; " +
            "if ($p -and (Test-Path -LiteralPath $p)) { " +
            "  for ($i = 0; $i -lt 25; $i++) { " +
            "    try { Remove-Item -LiteralPath $p -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 150 } " +
            "  } " +
            "}";

        private static void TryScheduleSelfDelete(string helperPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(helperPath)) return;
                string fullHelper = Path.GetFullPath(helperPath);
                string tempDir = NormalizeDir(Path.GetTempPath());
                string helperDir = NormalizeDir(Path.GetDirectoryName(fullHelper) ?? string.Empty);
                string helperName = Path.GetFileName(fullHelper);

                if (!string.Equals(helperDir, tempDir, StringComparison.OrdinalIgnoreCase)) return;
                if (!helperName.StartsWith(HelperPrefix, StringComparison.OrdinalIgnoreCase)) return;
                if (!helperName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;

                string encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(StaticSelfDeletePsScript));
                string psExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(psExe)) psExe = "powershell.exe";

                var psi = new ProcessStartInfo(
                    psExe,
                    "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encodedScript)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = tempDir
                };
                psi.EnvironmentVariables["L4D2MODS_CLEANUP_EXE"] = fullHelper;
                psi.EnvironmentVariables["L4D2MODS_CLEANUP_PID"] = CurrentProcessId().ToString();
                using (Process cleanup = Process.Start(psi)) { }
            }
            catch
            {
            }
        }

        private static string ResolveInstanceDataDir(string installDir, out string mode)
        {
            string envOverride = Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                mode = "env-override";
                return Path.GetFullPath(envOverride.Trim().Trim('"'));
            }

            string portableDir = Path.Combine(Path.GetFullPath(installDir), PortableDataFolderName);
            // Access denied or a non-directory collision must never redirect a purge
            // to the shared LocalAppData folder. Only true absence enables fallback.
            try
            {
                var attributes = File.GetAttributes(portableDir);
                if ((attributes & FileAttributes.Directory) == 0)
                    throw new IOException("portable_data 不是目录。");
                mode = "portable";
                return portableDir;
            }
            catch (FileNotFoundException) { }

            mode = "localappdata";
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
            {
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            if (string.IsNullOrWhiteSpace(local)) return null;
            local = local.Trim().Trim('"');
            if (!Path.IsPathRooted(local) || Path.GetPathRoot(local).Length < 3)
                throw new IOException("LOCALAPPDATA 不是完整路径。");
            return Path.Combine(Path.GetFullPath(local), LocalDataFolderName);
        }

        private static bool IsSafeDataDirForInstance(string dir, string installDir, string mode)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            string normDir = NormalizeDir(dir);
            if (IsProtectedDirectory(normDir)) return false;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;

            if (mode == "portable")
            {
                string expected = NormalizeDir(Path.Combine(installDir, PortableDataFolderName));
                return string.Equals(normDir, expected, StringComparison.OrdinalIgnoreCase);
            }

            if (mode == "env-override")
            {
                // 自定义位置可能与其他应用或个人文件共用，不允许递归移除。
                return false;
            }

            string currentMode;
            string current = ResolveInstanceDataDir(installDir, out currentMode);
            return currentMode == mode && current != null &&
                string.Equals(normDir, NormalizeDir(current), StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> FindAllowlistedFiles(string installDir)
        {
            var result = new List<string>();
            foreach (string name in AllowlistedFiles)
            {
                string full = Path.Combine(installDir, name);
                if (File.Exists(full) && IsDirectChildOf(full, installDir))
                {
                    result.Add(name);
                }
            }
            return result;
        }

        private static void CountUnrelatedEntries(string installDir, bool isInnoSetup, out int files, out int dirs)
        {
            files = 0;
            dirs = 0;
            foreach (string f in Directory.GetFiles(installDir))
            {
                string name = Path.GetFileName(f);
                if (AllowlistedFiles.Contains(name)) continue;
                if (isInnoSetup && (name.Equals(InnoUninsExeName, StringComparison.OrdinalIgnoreCase) || name.Equals(InnoUninsDatName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                files++;
            }
            dirs = Directory.GetDirectories(installDir).Length;
        }

        private static bool EnsureSameDirProcessStopped(string mainExePath, bool allowClose, bool silent)
        {
            string error = CheckInstances(Path.GetFullPath(mainExePath), allowClose,
                () => Process.GetProcessesByName("L4D2Mods.Desktop"), p => p.HasExited,
                p => { using (var module = p.MainModule) return module == null ? null : module.FileName; },
                p => { p.CloseMainWindow(); return p.WaitForExit(10000); });
            if (error == null) return true;
            ReportError(silent, error);
            return false;
        }

        private static string CheckInstances<T>(string expected, bool allowClose, Func<T[]> enumerate,
            Func<T, bool> exited, Func<T, string> imagePath, Func<T, bool> closeAndWait) where T : IDisposable
        {
            const string unknown = "无法确认同名管理器进程的状态或路径。请关闭其他管理器，再重试卸载。";
            T[] instances = null;
            try
            {
                // Verify the whole group before sending a close request to any window.
                instances = enumerate();
                var matched = new List<T>();
                foreach (T p in instances)
                {
                    if (exited(p)) continue;
                    string image;
                    try { image = imagePath(p); }
                    catch (InvalidOperationException)
                    {
                        if (exited(p)) continue;
                        return unknown;
                    }
                    if (string.IsNullOrWhiteSpace(image) || !Path.IsPathRooted(image) || Path.GetPathRoot(image).Length < 3)
                        return unknown;
                    if (!string.Equals(Path.GetFullPath(image), expected, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!allowClose)
                        return "检测到本目录下的 L4D2Mods.Desktop.exe 正在运行，请先关闭后再卸载（或传入 --close-running）。";
                    matched.Add(p);
                }
                foreach (T p in matched)
                {
                    if (exited(p)) continue;
                    if (!string.Equals(imagePath(p), expected, StringComparison.OrdinalIgnoreCase)) return unknown;
                    if (!closeAndWait(p)) return "管理器仍在运行，可能正在保存配置。请正常退出程序后再卸载。";
                }
                return null;
            }
            catch (Exception ex)
            {
                return unknown + " " + ex.Message;
            }
            finally
            {
                if (instances != null) foreach (T p in instances) p.Dispose();
            }
        }

        private static void TryRemoveEmptyDirectory(string dir)
        {
            try
            {
                if (Directory.GetFileSystemEntries(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch
            {
            }
        }

        private static string NormalizeDir(string dir)
        {
            return Path.GetFullPath(dir).TrimEnd('\\', '/');
        }

        private static bool IsDirectChildOf(string filePath, string parentDir)
        {
            string normFileParent = NormalizeDir(Path.GetDirectoryName(filePath) ?? string.Empty);
            string normParent = NormalizeDir(parentDir);
            return string.Equals(normFileParent, normParent, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRootDirectory(string dir)
        {
            string full = NormalizeDir(dir);
            string root = (Path.GetPathRoot(full) ?? string.Empty).TrimEnd('\\', '/');
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProtectedDirectory(string dir)
        {
            if (IsRootDirectory(dir)) return true;
            string norm = NormalizeDir(dir);
            var protectedPaths = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.GetTempPath()
            };

            foreach (string p in protectedPaths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (string.Equals(norm, NormalizeDir(p), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void ReportError(bool silent, string message)
        {
            if (silent)
            {
                try
                {
                    using (var sw = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)))
                    {
                        sw.WriteLine(message);
                        sw.Flush();
                    }
                }
                catch
                {
                    Console.Error.WriteLine(message);
                }
            }
            else
            {
                MessageBox.Show(message, "卸载提示 · L4D2 安全屋 MOD 管理器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    internal sealed class ConfirmUninstallForm : Form
    {
        private readonly CheckBox _chkPurge;

        public bool PurgeLocalData
        {
            get { return _chkPurge.Checked; }
        }

        public ConfirmUninstallForm(
            string installDir,
            bool isInnoSetup,
            List<string> targetFiles,
            int unrelatedFiles,
            int unrelatedDirs,
            string activeDataDir,
            string dataDirMode,
            bool hasActiveData,
            bool initialPurge)
        {
            Text = "安全卸载 · LEFT 4 DEAD 2 安全屋 MOD 管理器";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(550, 365);
            BackColor = Color.FromArgb(24, 24, 27);
            ForeColor = Color.FromArgb(244, 244, 245);
            Font = new Font("Microsoft YaHei UI", 9.5f);

            var lblTitle = new Label
            {
                Text = "确认卸载 L4D2 安全屋 MOD 管理器？",
                Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
                ForeColor = Color.FromArgb(250, 250, 250),
                Location = new Point(22, 18),
                AutoSize = true
            };

            var sb = new StringBuilder();
            sb.AppendLine("卸载模式：" + (isInnoSetup ? "已核验安装版（按系统登记委托 Inno Setup 逐文件卸载）" : "便携版（严格白名单逐文件卸载）"));
            sb.AppendLine("程序目录：" + installDir);
            sb.AppendLine("当前实例数据目录（" + dataDirMode + "）：" + (activeDataDir ?? "-"));
            sb.AppendLine();
            sb.AppendLine("仅移除以下管理器自身文件：");
            if (isInnoSetup)
            {
                sb.AppendLine("  · L4D2Mods.Desktop.exe、Uninstall.exe、unins000.exe/dat 及安装快捷方式/卸载项");
            }
            else
            {
                foreach (string f in targetFiles)
                    sb.AppendLine("  · " + f);
            }
            sb.AppendLine();
            sb.AppendLine("安全承诺（绝不误删无关文件）：");
            sb.AppendLine(string.Format("  · 同目录内其余 {0} 个文件、{1} 个子文件夹将 100% 原样保留；", unrelatedFiles, unrelatedDirs));
            sb.AppendLine("  · 默认保留你的方案、草稿与备份数据，仅当下方主动勾选时才清理当前实例数据目录；");
            sb.AppendLine("  · 绝不触碰 L4D2 游戏本体、创意工坊 VPK 或 addonlist.txt。");

            var txtInfo = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(32, 32, 36),
                ForeColor = Color.FromArgb(212, 212, 216),
                Location = new Point(22, 54),
                Size = new Size(506, 206),
                Text = sb.ToString()
            };

            _chkPurge = new CheckBox
            {
                Text = dataDirMode == "env-override" ? "自定义数据目录将保留，请自行管理。"
                    : hasActiveData
                    ? "同时清理当前实例数据目录（" + activeDataDir + "）"
                    : "同时清理当前实例数据目录（当前不存在）",
                Checked = initialPurge && hasActiveData && dataDirMode != "env-override",
                Enabled = hasActiveData && dataDirMode != "env-override",
                Location = new Point(22, 272),
                Size = new Size(506, 24),
                ForeColor = Color.FromArgb(251, 191, 36)
            };

            var btnUninstall = new Button
            {
                Text = "确认安全卸载",
                DialogResult = DialogResult.OK,
                Location = new Point(302, 310),
                Size = new Size(118, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(185, 28, 28),
                ForeColor = Color.White
            };
            btnUninstall.FlatAppearance.BorderSize = 0;

            var btnCancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Location = new Point(432, 310),
                Size = new Size(96, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(63, 63, 70),
                ForeColor = Color.White
            };
            btnCancel.FlatAppearance.BorderSize = 0;

            Controls.Add(lblTitle);
            Controls.Add(txtInfo);
            Controls.Add(_chkPurge);
            Controls.Add(btnUninstall);
            Controls.Add(btnCancel);

            AcceptButton = btnCancel;
            CancelButton = btnCancel;
        }
    }
}
