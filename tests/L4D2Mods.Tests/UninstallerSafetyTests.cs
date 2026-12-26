using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class UninstallerSafetyTests : IDisposable
{
    private readonly string _root;
    private readonly string _builtUninstaller;

    public UninstallerSafetyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-uninst-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _builtUninstaller = Path.Combine(_root, "built", "Uninstall.exe");

        var repoRoot = FindRepoRoot();
        var buildScript = Path.Combine(repoRoot, "src", "L4D2Mods.Uninstaller", "build-uninstaller.ps1");
        var psi = new ProcessStartInfo
        {
            FileName = "pwsh.exe",
            Arguments = $"-NoProfile -File \"{buildScript}\" -OutputExe \"{_builtUninstaller}\" -Version \"1.0.5\" -FileVersion \"1.0.5.0\" -InformationalVersion \"1.0.5+test\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);
        Assert.True(proc.ExitCode == 0, $"Failed to build Uninstall.exe: {stdout}\n{stderr}");
        Assert.True(File.Exists(_builtUninstaller));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Fact]
    public void Portable_uninstall_handles_cjk_spaces_special_chars_and_preserves_unrelated_and_portable_data()
    {
        var dir = Path.Combine(_root, "安全屋 & (测试 空格) ^%! 目录");
        var unrelatedSubDir = Path.Combine(dir, "MyOtherGame");
        var portableDataDir = Path.Combine(dir, "portable_data");
        Directory.CreateDirectory(unrelatedSubDir);
        Directory.CreateDirectory(portableDataDir);

        var desktopExe = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var uninstExe = Path.Combine(dir, "Uninstall.exe");
        var unrelatedFile1 = Path.Combine(dir, "important_notes.txt");
        var unrelatedFile2 = Path.Combine(dir, "other_app.exe");
        var unrelatedSubFile = Path.Combine(unrelatedSubDir, "save.dat");
        var portableState = Path.Combine(portableDataDir, "workspace_state.json");

        File.WriteAllBytes(desktopExe, Encoding.UTF8.GetBytes("fake-desktop-exe"));
        File.Copy(_builtUninstaller, uninstExe);
        File.WriteAllText(unrelatedFile1, "DO NOT DELETE MY NOTES");
        File.WriteAllBytes(unrelatedFile2, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
        File.WriteAllText(unrelatedSubFile, "MY GAME SAVE");
        File.WriteAllText(portableState, "{\"schemaVersion\":1}");

        var sha1 = Sha256(unrelatedFile1);
        var sha2 = Sha256(unrelatedFile2);
        var shaSub = Sha256(unrelatedSubFile);

        var fakeLocalAppData = Path.Combine(_root, "localappdata");
        var otherMgrData = Path.Combine(fakeLocalAppData, "L4D2ModManager");
        Directory.CreateDirectory(otherMgrData);
        File.WriteAllText(Path.Combine(otherMgrData, "profiles.json"), "[{\"id\":\"keep\"}]");

        var psi = new ProcessStartInfo
        {
            FileName = uninstExe,
            Arguments = "--silent",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        };
        psi.Environment["LOCALAPPDATA"] = fakeLocalAppData;
        psi.Environment.Remove("L4D2MODS_DATA_DIR");

        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(15000);
            Assert.Equal(0, proc.ExitCode);
        }

        for (var i = 0; i < 40 && File.Exists(uninstExe); i++)
        {
            Thread.Sleep(200);
        }

        Assert.False(File.Exists(desktopExe));
        Assert.False(File.Exists(uninstExe));
        Assert.True(Directory.Exists(dir));
        Assert.Equal(sha1, Sha256(unrelatedFile1));
        Assert.Equal(sha2, Sha256(unrelatedFile2));
        Assert.Equal(shaSub, Sha256(unrelatedSubFile));
        Assert.True(File.Exists(portableState));
        Assert.True(File.Exists(Path.Combine(otherMgrData, "profiles.json")));
    }

    [Fact]
    public void Portable_purge_data_only_deletes_instance_portable_data_and_never_touches_localappdata()
    {
        var dir = Path.Combine(_root, "portable-purge");
        var portableData = Path.Combine(dir, "portable_data");
        Directory.CreateDirectory(portableData);

        var desktopExe = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var uninstExe = Path.Combine(dir, "Uninstall.exe");
        File.WriteAllBytes(desktopExe, Encoding.UTF8.GetBytes("fake-desktop-exe"));
        File.Copy(_builtUninstaller, uninstExe);
        File.WriteAllText(Path.Combine(portableData, "profiles.json"), "[]");

        var fakeLocalAppData = Path.Combine(_root, "localappdata-other-inst");
        var otherInstData = Path.Combine(fakeLocalAppData, "L4D2ModManager");
        Directory.CreateDirectory(otherInstData);
        File.WriteAllText(Path.Combine(otherInstData, "profiles.json"), "[{\"id\":\"other\"}]");

        var psi = new ProcessStartInfo
        {
            FileName = uninstExe,
            Arguments = "--silent --purge-data",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        psi.Environment["LOCALAPPDATA"] = fakeLocalAppData;
        psi.Environment.Remove("L4D2MODS_DATA_DIR");

        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(15000);
            Assert.Equal(0, proc.ExitCode);
        }

        for (var i = 0; i < 40 && Directory.Exists(dir); i++)
        {
            Thread.Sleep(200);
        }

        Assert.False(Directory.Exists(portableData));
        Assert.False(Directory.Exists(dir));
        // Other instance's LOCALAPPDATA must remain 100% untouched!
        Assert.True(File.Exists(Path.Combine(otherInstData, "profiles.json")));
    }

    [Fact]
    public void Untrusted_unins000_without_matching_registry_registration_is_refused()
    {
        var dir = Path.Combine(_root, "fake-inno-folder");
        Directory.CreateDirectory(dir);

        var desktopExe = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var uninstExe = Path.Combine(dir, "Uninstall.exe");
        var fakeInnoExe = Path.Combine(dir, "unins000.exe");
        var fakeInnoDat = Path.Combine(dir, "unins000.dat");
        File.WriteAllBytes(desktopExe, Encoding.UTF8.GetBytes("fake-desktop-exe"));
        File.Copy(_builtUninstaller, uninstExe);
        File.WriteAllBytes(fakeInnoExe, Encoding.UTF8.GetBytes("NOT-A-REAL-UNINSTALLER"));
        File.WriteAllBytes(fakeInnoDat, Encoding.UTF8.GetBytes("FAKE-DAT"));

        var psi = new ProcessStartInfo
        {
            FileName = uninstExe,
            Arguments = "--silent",
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        };

        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);

        Assert.Equal(8, proc.ExitCode);
        Assert.Contains("拒绝委托", stderr);
        // Nothing deleted, fake unins000.exe never executed
        Assert.True(File.Exists(desktopExe));
        Assert.True(File.Exists(fakeInnoExe));
    }

    [Fact]
    public void Uninstaller_source_never_invokes_cmd_exe()
    {
        var programCs = Path.Combine(FindRepoRoot(), "src", "L4D2Mods.Uninstaller", "Program.cs");
        var codeLines = File.ReadAllLines(programCs, Encoding.UTF8)
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("/*", StringComparison.Ordinal) && !l.StartsWith("*", StringComparison.Ordinal));
        var codeOnly = string.Join("\n", codeLines);
        Assert.DoesNotContain("cmd.exe", codeOnly, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("L4D2MODS_CLEANUP_EXE", codeOnly, StringComparison.Ordinal);
        Assert.Contains("-EncodedCommand", codeOnly, StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_data_location_is_never_recursively_purged()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(_root, "shared")).FullName;
        var sentinel = Path.Combine(shared, "notes.txt");
        File.WriteAllText(sentinel, "keep");
        var exe = Path.Combine(dir, "Uninstall.exe");
        File.Copy(_builtUninstaller, exe);
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        File.WriteAllText(app, "fixture");
        var psi = new ProcessStartInfo(exe, "--silent --purge-data")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root,
        };
        psi.Environment["L4D2MODS_DATA_DIR"] = shared;
        using var process = Process.Start(psi)!;
        Assert.True(process.WaitForExit(15000));
        Assert.Equal(5, process.ExitCode);
        Assert.Equal("keep", File.ReadAllText(sentinel));
        Assert.True(File.Exists(app));
    }

    [Fact]
    public void Dry_run_redirects_paths_as_utf8_and_modifies_nothing()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "安全屋 & Québec ギリシャ Δ")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(dir, "portable_data")).FullName;
        var profile = Path.Combine(data, "profiles.json");
        var exe = Path.Combine(dir, "Uninstall.exe");
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        File.Copy(_builtUninstaller, exe);
        File.WriteAllText(app, "fixture");
        File.WriteAllText(profile, "saved");
        var start = new ProcessStartInfo(exe, "--dry-run --silent --purge-data")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false, true),
            WorkingDirectory = dir,
        };
        start.Environment.Remove("L4D2MODS_DATA_DIR");
        using var proc = Process.Start(start)!;
        var result = proc.StandardOutput.ReadToEnd();
        Assert.True(proc.WaitForExit(15000));
        Assert.Equal(0, proc.ExitCode);
        Assert.Contains("INSTALL_DIR=" + dir, result);
        Assert.Contains("LOCAL_DATA_DIR=" + data, result);
        Assert.Contains("DATA_DIR_MODE=portable", result);
        Assert.Equal("saved", File.ReadAllText(profile));
        Assert.Equal("fixture", File.ReadAllText(app));
        Assert.True(File.Exists(exe));
    }
}
