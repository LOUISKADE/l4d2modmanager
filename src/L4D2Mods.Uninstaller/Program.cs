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
        private const string LauncherExeName = "SafehouseLauncher.exe";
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

            bool hasInnoEvidence = HasInnoEvidence(installDir, ReadInnoRegistration());

            string verifiedInnoExe = null;
            string innoVerifyError = null;
            bool isVerifiedInnoSetup = false;
            if (hasInnoEvidence)
            {
                isVerifiedInnoSetup = VerifyRegisteredInnoSetup(installDir, out verifiedInnoExe, out innoVerifyError);
            }

            // 解析当前实例实际使用的数据目录（与主程序 AppDataPaths 优先级完全对齐）
            string dataDirMode;
            string activeDataDir = ResolveInstanceDataDir(installDir, out dataDirMode);
            bool canPurge = CanPurgePortableData(installDir, activeDataDir, dataDirMode, hasInnoEvidence);

            string launcherPath = Path.Combine(installDir, LauncherExeName);
            string launcherDigest = IdentifyLauncher(launcherPath);
            List<string> targetFiles = FindAllowlistedFiles(installDir);
            if (launcherDigest != null) targetFiles.Add(LauncherExeName);
            int unrelatedFileCount;
            int unrelatedDirCount;
            CountUnrelatedEntries(installDir, isVerifiedInnoSetup, launcherDigest != null, out unrelatedFileCount, out unrelatedDirCount);

            if (dryRun)
            {
                // A redirected WinExe stream otherwise uses the system code page, losing
                // non-ANSI filenames and disagreeing with ReportError's UTF-8 output.
                using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                {
                    output.WriteLine("MODE=" + (isVerifiedInnoSetup ? "InnoSetup" : (hasInnoEvidence ? "InnoRefused" : "Portable")));
                    output.WriteLine("INSTALL_DIR=" + installDir);
                    output.WriteLine("TARGET_FILES=" + string.Join(";", targetFiles.ToArray()));
                    output.WriteLine("UNRELATED_FILES_PRESERVED=" + unrelatedFileCount);
                    output.WriteLine("UNRELATED_DIRS_PRESERVED=" + unrelatedDirCount);
                    output.WriteLine("DATA_DIR_MODE=" + dataDirMode);
                    output.WriteLine("LOCAL_DATA_DIR=" + (activeDataDir ?? string.Empty));
                    output.WriteLine("PURGE_DATA=" + (purgeData && canPurge));
                    output.WriteLine("PURGE_ALLOWED=" + canPurge);
                    if (!string.IsNullOrEmpty(innoVerifyError))
                    {
                        output.WriteLine("INNO_REFUSE_REASON=" + innoVerifyError);
                    }
                }
                return hasInnoEvidence && !isVerifiedInnoSetup ? 8 : 0;
            }

            // Missing uninstall files do not turn a registered installation into a portable copy.
            if (hasInnoEvidence && !isVerifiedInnoSetup)
            {
                ReportError(silent, "检测到本目录的安装记录或卸载文件，但校验未通过（" + innoVerifyError + "），已拒绝委托并中止卸载。请先修复安装，程序和数据已保留。");
                return 8;
            }

            string mainExePath = Path.Combine(installDir, MainExeName);
            if (!CanRemoveDesktop(mainExePath, isVerifiedInnoSetup))
            {
                ReportError(silent, "无法确认主程序归属，已保留原件和设置。请核对同名文件，必要时使用完整安装包修复。");
                return 2;
            }

            string desktopDigest = null;
            if (!isVerifiedInnoSetup)
            {
                using (var desktop = File.OpenRead(mainExePath))
                {
                    if (!IsDesktopBinary(mainExePath)) return 2;
                    desktopDigest = FileDigest(desktop);
                }
            }

            if (silent && purgeData && !canPurge)
            {
                ReportError(true, "仅可清理独立便携版的 portable_data。已保留程序和数据，请去掉 --purge-data 后重试。");
                return 5;
            }

            if (!silent)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var dlg = new ConfirmUninstallForm(installDir, isVerifiedInnoSetup, targetFiles, activeDataDir, dataDirMode, canPurge, purgeData))
                {
                    if (dlg.ShowDialog() != DialogResult.OK)
                    {
                        return 0;
                    }
                    purgeData = dlg.PurgeLocalData;
                    closeRunning = true;
                }
            }

            // A launcher may still be diagnosing startup. Do not terminate it or other copies.
            if (launcherDigest != null && !EnsureSameDirProcessStopped(launcherPath, false, silent))
                return 4;

            if (!EnsureSameDirProcessStopped(mainExePath, closeRunning, silent))
            {
                return 4;
            }

            // Files and the portable directory can change while confirmation is open.
            if (!CanRemoveDesktop(mainExePath, isVerifiedInnoSetup))
            {
                ReportError(silent, "确认后主程序发生变化，已中止卸载。请核对文件后重试。");
                return 2;
            }

            // Inno owns its installed files, including this launcher. Exit promptly to release
            // the executable. A successful handoff does not prove that removal completed.
            if (isVerifiedInnoSetup)
            {
                if (!VerifyRegisteredInnoSetup(installDir, out verifiedInnoExe, out innoVerifyError))
                {
                    ReportError(silent, "卸载登记发生变化，已取消委托。" + innoVerifyError);
                    return 8;
                }
                try
                {
                    using (Process p = Process.Start(InnoStartInfo(verifiedInnoExe, silent)))
                        return p == null ? 6 : 0;
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    if (ex.NativeErrorCode == 1223) return 1223; // UAC canceled. No portable fallback.
                    ReportError(silent, "启动 Inno Setup 卸载程序失败：" + ex.Message);
                    return 6;
                }
                catch (Exception ex)
                {
                    ReportError(silent, "启动 Inno Setup 卸载程序失败：" + ex.Message);
                    return 6;
                }
            }

            // Only the explicitly selected portable_data beside this standalone app may be purged.
            try
            {
                if (HasInnoEvidence(installDir, ReadInnoRegistration()))
                {
                    ReportError(silent, "确认后检测到新的安装记录，已中止便携卸载。请重新检查安装目录。");
                    return 8;
                }
                if (!IsPlainDirectory(new DirectoryInfo(Path.GetTempPath())))
                {
                    ReportError(silent, "临时目录不存在或为重定向目录，已暂停便携卸载并保留原件。");
                    return 7;
                }
                if (purgeData && !CanPurgePortableData(installDir, activeDataDir, dataDirMode, false))
                {
                    ReportError(silent, "便携数据目录发生变化，已中止卸载。");
                    return 5;
                }
                RemovePortableFiles(installDir, desktopDigest, launcherDigest, purgeData);

                if (!silent)
                {
                    string msg = "已完成 L4D2 安全屋 MOD 管理器的安全卸载。\r\n\r\n" +
                                 (purgeData ? "· 已移除程序和选定的 portable_data 目录。\r\n" : "· 已移除程序并保留数据。\r\n") +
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

        // Keep the verified programs available for retry if a portable data file
        // is busy. Neither executable can be replaced while the purge runs.
        private static void RemovePortableFiles(string installDir, string desktopDigest, string launcherDigest, bool purgeData)
        {
            using (var desktop = OpenMatchingFile(Path.Combine(installDir, MainExeName), desktopDigest))
            using (var launcher = launcherDigest == null ? null : OpenMatchingFile(Path.Combine(installDir, LauncherExeName), launcherDigest))
            {
                if (desktop == null || (launcherDigest != null && launcher == null))
                    throw new IOException("主程序或启动器已被替换或占用，已保留程序和数据。");

                if ((File.GetAttributes(Path.Combine(installDir, MainExeName)) & FileAttributes.ReadOnly) != 0 ||
                    (launcher != null && (File.GetAttributes(Path.Combine(installDir, LauncherExeName)) & FileAttributes.ReadOnly) != 0))
                    throw new IOException("主程序或启动器为只读，请解除只读后重试。");

                if (purgeData)
                {
                    var data = new DirectoryInfo(Path.Combine(installDir, PortableDataFolderName));
                    if (!IsPlainDirectory(data)) throw new IOException("便携数据目录已变化，请重新核对。");
                    data.Delete(true);
                }

                if (launcher != null && !MarkForDeletion(launcher))
                    throw new IOException("启动器无法移除，请关闭占用程序后重试。");
                if (!MarkForDeletion(desktop))
                    throw new IOException("主程序无法移除，请关闭占用程序后重试。");
            }
        }

        private static ProcessStartInfo InnoStartInfo(string verifiedExe, bool silent)
        {
            // Only the exact executable just reverified against registration. Let Windows
            // honor its manifest without elevating this launcher or forwarding arbitrary flags.
            return new ProcessStartInfo
            {
                FileName = verifiedExe,
                Arguments = silent ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : "/SILENT /NORESTART",
                UseShellExecute = true,
                WorkingDirectory = Environment.SystemDirectory
            };
        }

        // A partial record may block removal, never authorize delegation. Use the same
        // views for detection and verification; unreadable registration fails closed.
        private static IEnumerable<RegistryKey> OpenInnoKeys()
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var key = root.OpenSubKey(InnoUninstallRegSubKey, false))
                {
                    if (key != null) yield return key;
                }
            }
        }

        private static IEnumerable<KeyValuePair<string, string>> ReadInnoRegistration()
        {
            foreach (var key in OpenInnoKeys())
                foreach (string name in new[] { "InstallLocation", "Inno Setup: App Path", "UninstallString", "QuietUninstallString" })
                    yield return new KeyValuePair<string, string>(name, key.GetValue(name) as string);
        }

        private static bool HasInnoEvidence(string installDir, IEnumerable<KeyValuePair<string, string>> registration)
        {
            if (File.Exists(Path.Combine(installDir, InnoUninsExeName)) ||
                File.Exists(Path.Combine(installDir, InnoUninsDatName))) return true;
            string expected = NormalizeDir(installDir);
            foreach (var pair in registration)
            {
                if (string.IsNullOrWhiteSpace(pair.Value)) continue;
                bool command = pair.Key == "UninstallString" || pair.Key == "QuietUninstallString";
                string path = command ? ExtractExecutablePath(pair.Value) : pair.Value.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) continue;
                string directory = command ? Path.GetDirectoryName(path) : path;
                if (!string.IsNullOrWhiteSpace(directory) &&
                    string.Equals(NormalizeDir(directory), expected, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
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

            if (!IsPlainFile(expectedExe) || !IsPlainFile(expectedDat))
            {
                error = "缺少完整的 unins000.exe 或 unins000.dat";
                return false;
            }

            bool foundAppId = false;
            string mismatchDetail = null;

            foreach (var key in OpenInnoKeys())
            {
                try
                {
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

        private static bool CanRemoveDesktop(string path, bool verifiedInno)
        {
            // Only a verified registered uninstall may proceed with a missing desktop.
            // An occupied, foreign or redirected name must never be removed as a repair.
            if (verifiedInno)
            {
                try { File.GetAttributes(path); }
                catch (FileNotFoundException) { return true; }
            }
            return IsDesktopBinary(path);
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
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && IsPlainDirectory(file.Directory);
        }

        private static bool IsPlainDirectory(DirectoryInfo directory)
        {
            if (directory == null || !directory.Exists) return false;
            for (var dir = directory; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        // A 3.5.x installation or desktop-only update need not include a launcher.
        // Unrecognized, linked or unreadable neighbors are not uninstall targets.
        private static string IdentifyLauncher(string path)
        {
            try
            {
                if (!IsPlainFile(path)) return null;
                using (var file = File.OpenRead(path))
                {
                    var version = FileVersionInfo.GetVersionInfo(path);
                    if (version.ProductName != "L4D2ModManager" || version.FileDescription != "Safehouse Launcher")
                        return null;
                    return FileDigest(file);
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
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
            if (!IsPlainDirectory(new DirectoryInfo(tempDir))) throw new IOException("临时目录已变化，未启动清理程序。");
            string token = Guid.NewGuid().ToString("N");
            string helperExe = Path.Combine(tempDir, HelperPrefix + token + ".exe");
            string specFile = Path.Combine(tempDir, HelperPrefix + token + ".spec");

            File.Copy(selfPath, helperExe, false);
            long started;
            using (Process self = Process.GetCurrentProcess()) started = self.StartTime.ToUniversalTime().Ticks;
            string specContent = string.Join("\n", new[]
            {
                "PID=" + CurrentProcessId(),
                "SELF=" + Path.GetFullPath(selfPath),
                "DIR=" + Path.GetFullPath(installDir),
                "RMDIR=" + (tryRemoveEmptyDir ? "1" : "0"),
                "STARTED=" + started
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

        private static string FileDigest(Stream file)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(file));
        }

        private static FileStream OpenMatchingFile(string target, string expected)
        {
            const uint ReadAndDelete = 0x80010000;
            const uint OpenReparsePoint = 0x00200000;
            if (!IsPlainFile(target)) return null;
            var handle = CreateFileW(target, ReadAndDelete, FileShare.Read, IntPtr.Zero,
                FileMode.Open, OpenReparsePoint, IntPtr.Zero);
            FileStream file = null;
            try
            {
                if (handle.IsInvalid) return null;
                file = new FileStream(handle, FileAccess.Read);
                if (FileDigest(file) == expected) return file;
                file.Dispose();
                return null;
            }
            catch
            {
                if (file != null) file.Dispose();
                throw;
            }
            finally { if (file == null) handle.Dispose(); }
        }

        private static bool MarkForDeletion(FileStream file)
        {
            const int FileDispositionInfo = 4;
            int delete = 1;
            return SetFileInformationByHandle(file.SafeFileHandle, FileDispositionInfo, ref delete, sizeof(int));
        }

        // Verify and remove the same open file, not whatever happens to be at the path later.
        private static bool DeleteMatchingUninstaller(string helper, string target)
        {
            string expected;
            using (var source = File.OpenRead(helper)) expected = FileDigest(source);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (attempt != 0) Thread.Sleep(125);
                using (var file = OpenMatchingFile(target, expected))
                    if (file != null && MarkForDeletion(file)) return true;
                if (!IsPlainFile(target)) return false;
            }
            return false;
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
                long started;
                if (lines.Length != 5 || !lines[4].StartsWith("STARTED=", StringComparison.Ordinal) ||
                    !long.TryParse(lines[4].Substring(8), out started) || started <= 0 ||
                    !lines[0].StartsWith("PID=", StringComparison.Ordinal) ||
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
                        if (parent.StartTime.ToUniversalTime().Ticks != started || !parent.WaitForExit(15000))
                            return 1;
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
            // A file with the portable folder name must be preserved. Never fall back
            // to the shared data directory or allow a purge in this case.
            try
            {
                var attributes = File.GetAttributes(portableDir);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    mode = "portable-conflict";
                    return portableDir;
                }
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

        private static bool CanPurgePortableData(string installDir, string dir, string mode, bool hasInnoEvidence)
        {
            if (hasInnoEvidence || mode != "portable" || string.IsNullOrWhiteSpace(dir)) return false;
            string normDir = NormalizeDir(dir);
            string expected = NormalizeDir(Path.Combine(installDir, PortableDataFolderName));
            if (!string.Equals(normDir, expected, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(dir) || IsProtectedDirectory(normDir)) return false;
            for (var parent = new DirectoryInfo(normDir); parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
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

        private static void CountUnrelatedEntries(string installDir, bool isInnoSetup, bool hasLauncher, out int files, out int dirs)
        {
            files = 0;
            dirs = 0;
            foreach (string f in Directory.GetFiles(installDir))
            {
                string name = Path.GetFileName(f);
                if (AllowlistedFiles.Contains(name)) continue;
                if (hasLauncher && name.Equals(LauncherExeName, StringComparison.OrdinalIgnoreCase)) continue;
                if (isInnoSetup && (name.Equals(InnoUninsExeName, StringComparison.OrdinalIgnoreCase) || name.Equals(InnoUninsDatName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                files++;
            }
            dirs = Directory.GetDirectories(installDir).Length;
        }

        private static bool EnsureSameDirProcessStopped(string mainExePath, bool allowClose, bool silent)
        {
            string error = CheckInstances(Path.GetFullPath(mainExePath), allowClose,
                () => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(mainExePath)), p => p.HasExited,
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
                        return "检测到本目录下的 " + Path.GetFileName(expected) + " 正在运行，请先关闭后再卸载。";
                    matched.Add(p);
                }
                foreach (T p in matched)
                {
                    if (exited(p)) continue;
                    try
                    {
                        string image = imagePath(p);
                        if (string.IsNullOrWhiteSpace(image) || !Path.IsPathRooted(image) || Path.GetPathRoot(image).Length < 3 ||
                            !string.Equals(Path.GetFullPath(image), expected, StringComparison.OrdinalIgnoreCase)) return unknown;
                        if (!closeAndWait(p) && !exited(p))
                            return "管理器仍在运行，可能正在保存配置。请正常退出程序后再卸载。";
                    }
                    catch (InvalidOperationException)
                    {
                        if (!exited(p)) return unknown;
                    }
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
            string activeDataDir,
            string dataDirMode,
            bool canPurge,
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
            sb.AppendLine("数据位置（" + dataDirMode + "）：" + (activeDataDir ?? "-"));
            sb.AppendLine();
            sb.AppendLine("仅移除以下管理器自身文件：");
            if (isInnoSetup)
            {
                sb.AppendLine("  · L4D2Mods.Desktop.exe、Uninstall.exe、unins000.exe/dat 及安装快捷方式/卸载项");
                if (targetFiles.Contains("SafehouseLauncher.exe"))
                    sb.AppendLine("  · SafehouseLauncher.exe（仅移除与安装包一致的启动器）");
            }
            else
            {
                foreach (string f in targetFiles)
                    sb.AppendLine("  · " + f);
            }
            sb.AppendLine();
            sb.AppendLine(canPurge
                ? "默认保留便携数据。勾选清理将删除 portable_data 中所有账号的方案、草稿、备份和其他文件。"
                : "卸载将保留各账号的方案、草稿和备份。");
            if (isInnoSetup) sb.AppendLine("卸载由系统登记的卸载程序完成，请以其最终结果为准。");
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
                Text = canPurge ? "同时删除此便携版 portable_data 下所有账号的数据和备份"
                    : dataDirMode == "portable-conflict" ? "同名文件 portable_data 将被保留，无法清理便携目录。"
                    : dataDirMode == "localappdata" ? "保留共享数据目录，其他安装和账号也可能使用它。"
                    : dataDirMode == "env-override" ? "保留自定义数据目录，请自行管理。"
                    : isInnoSetup ? "安装版卸载时保留数据目录。" : "无法确认独立便携数据目录，已禁用清理。",
                Checked = initialPurge && canPurge,
                Enabled = canPurge,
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
