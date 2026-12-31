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

    // Metadata-only executable. Tests never need the app or an actual installation.
    private void CreateDesktop(string path, bool compatibility = false)
    {
        var title = compatibility ? "L4D2Mods.Desktop (Compatibility)" : "L4D2Mods.Desktop";
        CreateProductFile(path, title);
    }

    private void CreateProductFile(string path, string title, string product = "L4D2ModManager")
    {
        var source = Path.Combine(_root, "desktop.cs");
        File.WriteAllText(source, $$"""
            using System.Reflection;
            [assembly: AssemblyProduct("{{product}}")]
            [assembly: AssemblyTitle("{{title}}")]
            class Example { static void Main() {} }
            """);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var csc = Path.Combine(windows, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        var start = new ProcessStartInfo(csc)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root,
            ArgumentList = { "/nologo", "/target:winexe", "/out:" + path, source },
        };
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(15000));
        Assert.Equal(0, process.ExitCode);
    }

    private int Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root,
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        start.Environment["TEMP"] = start.Environment["TMP"] = _root;
        start.Environment["LOCALAPPDATA"] = Path.Combine(_root, "local");
        start.Environment.Remove("L4D2MODS_DATA_DIR");
        using var proc = Process.Start(start)!;
        Assert.True(proc.WaitForExit(20000));
        return proc.ExitCode;
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("absent")]
    [InlineData("unrelated")]
    [InlineData("invalid-portable")]
    public void Unconfirmed_installation_or_data_location_cannot_be_purged(string kind)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var exe = Path.Combine(dir, "Uninstall.exe");
        File.Copy(_builtUninstaller, exe);
        if (kind == "unrelated") File.Copy(_builtUninstaller, app);
        else if (kind != "absent") CreateDesktop(app);
        var portable = Path.Combine(dir, "portable_data");
        if (kind == "invalid-portable") File.WriteAllText(portable, "unrelated");
        else Directory.CreateDirectory(portable);
        var data = kind == "invalid-portable"
            ? Directory.CreateDirectory(Path.Combine(_root, "local", "L4D2ModManager")).FullName : portable;
        var marker = Path.Combine(data, "keep.txt");
        File.WriteAllText(marker, "keep");
        var tool = kind == "outside" ? _builtUninstaller : exe;
        Assert.NotEqual(0, Run(tool, "--silent", "--purge-data", "--dir=" + dir));
        Assert.True(File.Exists(exe));
        Assert.Equal(kind != "absent", File.Exists(app));
        Assert.Equal("keep", File.ReadAllText(marker));
        if (kind == "outside") Assert.Equal(0, Run(_builtUninstaller, "--silent", "--dry-run", "--dir=" + dir));
    }

    [Fact]
    public void A_regular_uninstaller_cannot_consume_a_file_as_a_cleanup_spec()
    {
        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "private");
        Assert.NotEqual(0, Run(_builtUninstaller, "--self-clean", notes));
        Assert.Equal("private", File.ReadAllText(notes));
    }

    [Theory]
    [InlineData("other-spec")]
    [InlineData("other-uninstaller")]
    [InlineData("desktop")]
    public void Helper_rejects_unpaired_specs_or_unrelated_targets(string kind)
    {
        var stem = Path.Combine(_root, "l4d2mods-selfclean-" + Guid.NewGuid().ToString("N"));
        var helper = stem + ".exe";
        File.Copy(_builtUninstaller, helper);
        var spec = kind == "other-spec" ? Path.Combine(_root, "other.spec") : stem + ".spec";
        var dir = Directory.CreateDirectory(Path.Combine(_root, "product")).FullName;
        var target = Path.Combine(dir, kind == "desktop" ? "L4D2Mods.Desktop.exe" : "Uninstall.exe");
        if (kind == "other-uninstaller") File.WriteAllText(target, "not this uninstaller");
        else File.Copy(_builtUninstaller, target);
        var original = Sha256(target);
        File.WriteAllText(spec, $"PID=2147483647\nSELF={target}\nDIR={dir}\nRMDIR=1");
        Assert.NotEqual(0, Run(helper, "--self-clean", spec));
        Assert.Equal(original, Sha256(target));
        if (kind == "other-spec") Assert.True(File.Exists(spec));
    }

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

        CreateDesktop(desktopExe);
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
    public void Portable_cleanup_requires_both_launcher_markers_and_preserves_other_names()
    {
        var host = Path.Combine(_root, "host.exe");
        CreateDesktop(host);
        foreach (var kind in new[] { "ours", "other-product", "other-title", "data" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, "portable " + kind)).FullName;
            var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
            var launcher = Path.Combine(dir, "SafehouseLauncher.exe");
            var exe = Path.Combine(dir, "Uninstall.exe");
            File.Copy(host, app);
            File.Copy(_builtUninstaller, exe);
            if (kind == "data") File.WriteAllText(launcher, "keep unrelated file");
            else if (kind == "other-title") File.Copy(host, launcher);
            else CreateProductFile(launcher, "Safehouse Launcher", kind == "ours" ? "L4D2ModManager" : "AnotherProduct");
            var original = Sha256(launcher);
            var renamed = Path.Combine(dir, "Copy.exe");
            File.Copy(launcher, renamed);
            var start = new ProcessStartInfo(exe, "--silent --dry-run")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = _root,
            };
            start.Environment.Remove("L4D2MODS_DATA_DIR");
            start.Environment["LOCALAPPDATA"] = Path.Combine(_root, "local");
            using var dry = Process.Start(start)!;
            var preview = dry.StandardOutput.ReadToEnd().Split('\n');
            Assert.True(dry.WaitForExit(15000));
            Assert.Equal(0, dry.ExitCode);
            var files = preview.Single(s => s.StartsWith("TARGET_FILES=", StringComparison.Ordinal));
            Assert.Equal(kind == "ours", files.Contains("SafehouseLauncher.exe", StringComparison.Ordinal));
            Assert.Equal(original, Sha256(launcher));
            Assert.Equal(0, Run(exe, "--silent"));
            Assert.False(File.Exists(app));
            if (kind == "ours") Assert.False(File.Exists(launcher));
            else Assert.Equal(original, Sha256(launcher));
            Assert.Equal(original, Sha256(renamed));
        }
    }

    [Fact]
    public void An_occupied_launcher_blocks_removal_before_the_desktop_or_profile_is_touched()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "launcher-locked")).FullName;
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var exe = Path.Combine(dir, "Uninstall.exe");
        var launcher = Path.Combine(dir, "SafehouseLauncher.exe");
        var data = Directory.CreateDirectory(Path.Combine(dir, "portable_data")).FullName;
        var marker = Path.Combine(data, "profile.json");
        File.WriteAllText(marker, "keep");
        CreateDesktop(app, compatibility: true);
        CreateProductFile(launcher, "Safehouse Launcher");
        File.Copy(_builtUninstaller, exe);
        using var locked = File.Open(launcher, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(7, Run(exe, "--silent", "--purge-data"));
        Assert.True(File.Exists(app));
        Assert.True(File.Exists(exe));
        Assert.True(File.Exists(launcher));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Fact]
    public void A_launcher_replaced_after_preview_is_not_a_deletion_target()
    {
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic;
        var identify = program.GetMethod("IdentifyLauncher", flags)!;
        var reopen = program.GetMethod("OpenMatchingFile", flags)!;
        var launcher = Path.Combine(_root, "SafehouseLauncher.exe");
        CreateProductFile(launcher, "Safehouse Launcher");
        var preview = Assert.IsType<string>(identify.Invoke(null, [launcher]));
        File.AppendAllText(launcher, "changed since preview");
        var changed = Sha256(launcher);
        Assert.Null(reopen.Invoke(null, [launcher, preview]));
        Assert.Equal(changed, Sha256(launcher));
    }

    [Fact]
    public void Portable_purge_data_only_deletes_instance_portable_data_and_never_touches_localappdata()
    {
        var dir = Path.Combine(_root, "portable-purge");
        var portableData = Path.Combine(dir, "portable_data");
        Directory.CreateDirectory(portableData);

        var desktopExe = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var uninstExe = Path.Combine(dir, "Uninstall.exe");
        CreateDesktop(desktopExe, compatibility: true);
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
    public void Two_installations_cannot_purge_the_shared_local_data_of_other_accounts()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(_root, "local", "L4D2ModManager", "accounts")).FullName;
        var marker = Path.Combine(data, "other-account.json");
        File.WriteAllText(marker, "keep");
        var app = Path.Combine(first, "L4D2Mods.Desktop.exe");
        var other = Path.Combine(second, "L4D2Mods.Desktop.exe");
        CreateDesktop(app);
        File.Copy(app, other);
        var exe = Path.Combine(first, "Uninstall.exe");
        File.Copy(_builtUninstaller, exe);

        Assert.Equal(5, Run(exe, "--silent", "--purge-data"));
        Assert.True(File.Exists(app));
        Assert.True(File.Exists(exe));
        Assert.Equal(0, Run(exe, "--silent"));
        Assert.False(File.Exists(app));
        Assert.True(File.Exists(other));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Fact]
    public void Inno_registration_disables_portable_purge_even_if_the_data_folder_exists()
    {
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        var guard = program.GetMethod("CanPurgePortableData", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic)!;
        var app = Directory.CreateDirectory(Path.Combine(_root, "sandbox")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(app, "portable_data")).FullName;
        bool Allowed(string mode, bool registered) =>
            (bool)guard.Invoke(null, [app, data, mode, registered])!;
        Assert.True(Allowed("portable", false));
        Assert.False(Allowed("portable", true));
        Assert.False(Allowed("localappdata", false));
        Assert.False(Allowed("env-override", false));
    }

    [Fact]
    public void Missing_inno_files_still_block_this_registered_directory_but_not_neighboring_portable_copies()
    {
        // Supply registration values in memory. No machine or user registry changes.
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic;
        var evidence = program.GetMethod("HasInnoEvidence", flags)!;
        var purge = program.GetMethod("CanPurgePortableData", flags)!;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "安全屋 Test")).FullName;
        var neighbor = Directory.CreateDirectory(dir + "-portable").FullName;
        foreach (var path in new[] { dir, neighbor }) Directory.CreateDirectory(Path.Combine(path, "portable_data"));
        bool Detected(string path, params KeyValuePair<string, string>[] values) =>
            (bool)evidence.Invoke(null, [path, values])!;
        bool CanPurge(string path, bool detected) =>
            (bool)purge.Invoke(null, [path, Path.Combine(path, "portable_data"), "portable", detected])!;

        Assert.False(Detected(dir));
        var other = KeyValuePair.Create("InstallLocation", neighbor);
        Assert.False(Detected(dir, other));
        foreach (var field in new Dictionary<string, string>
        {
            ["InstallLocation"] = dir.ToUpperInvariant() + Path.DirectorySeparatorChar,
            ["Inno Setup: App Path"] = $"\"{dir}\"",
            ["UninstallString"] = $"\"{Path.Combine(dir, "unins000.exe")}\" /NORESTART",
            ["QuietUninstallString"] = Path.Combine(dir, "unins000.exe") + " /VERYSILENT",
        })
        {
            Assert.True(Detected(dir, other, field));
            Assert.False(CanPurge(dir, Detected(dir, field)));
            Assert.True(CanPurge(neighbor, Detected(neighbor, field)));
        }
        foreach (var file in new[] { "unins000.exe", "unins000.dat" })
        {
            var stub = Path.Combine(dir, file);
            File.WriteAllText(stub, "fixture");
            Assert.True(Detected(dir));
            File.Delete(stub);
        }
        Assert.False(Detected(dir));
    }

    [Fact]
    public void Portable_data_is_preserved_if_the_desktop_file_cannot_be_removed()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "locked")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(dir, "portable_data")).FullName;
        var marker = Path.Combine(data, "keep.txt");
        File.WriteAllText(marker, "keep");
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        CreateDesktop(app);
        var exe = Path.Combine(dir, "Uninstall.exe");
        File.Copy(_builtUninstaller, exe);
        using var locked = File.Open(app, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.NotEqual(0, Run(exe, "--silent", "--purge-data"));
        Assert.True(File.Exists(app));
        Assert.True(File.Exists(exe));
        Assert.Equal("keep", File.ReadAllText(marker));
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
    public void Platform_registered_handoff_uses_manifest_and_never_authorizes_a_foreign_desktop()
    {
        // Reflect the compiled decision helpers only. No registry access or process launch.
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic;
        var start = program.GetMethod("InnoStartInfo", flags)!;
        var expected = Path.Combine(_root, "unins000.exe");
        foreach (var silent in new[] { false, true })
        {
            var psi = Assert.IsType<ProcessStartInfo>(start.Invoke(null, [expected, silent]));
            Assert.True(psi.UseShellExecute);
            Assert.Equal(expected, psi.FileName);
            Assert.Equal(string.Empty, psi.Verb);
            Assert.Equal(silent ? "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" : "/SILENT /NORESTART", psi.Arguments);
        }
        var path = Path.Combine(_root, "L4D2Mods.Desktop.exe");
        var guard = program.GetMethod("CanRemoveDesktop", flags)!;
        bool Allowed(bool registered) => (bool)guard.Invoke(null, [path, registered])!;
        Assert.True(Allowed(true));
        Assert.False(Allowed(false));
        File.WriteAllText(path, "unrelated file");
        Assert.False(Allowed(true));
        Assert.False(Allowed(false));
        Assert.Equal("unrelated file", File.ReadAllText(path));
    }

    [Fact]
    public void Portable_data_file_is_preserved_without_authorizing_a_purge_or_falling_back()
    {
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic;
        var path = Path.Combine(_root, "portable_data");
        File.WriteAllText(path, "keep");
        var previous = Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", null);
            object?[] args = [_root, null];
            var selected = program.GetMethod("ResolveInstanceDataDir", flags)!.Invoke(null, args);
            Assert.Equal(path, selected);
            Assert.Equal("portable-conflict", args[1]);
            var allowed = program.GetMethod("CanPurgePortableData", flags)!.Invoke(null, [_root, selected, args[1], false]);
            Assert.False((bool)allowed!);
            Assert.Equal("keep", File.ReadAllText(path));
        }
        finally { Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", previous); }
    }

    [Fact]
    public void AG001_uninstaller_verifies_all_instances_before_requesting_close_and_disposes_each_handle()
    {
        // Exercise the actual Framework-compiled guard with disposable stand-ins, never a live application.
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        var guard = program.GetMethod("CheckInstances", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(typeof(MemoryStream));
        var target = Path.Combine(_root, "L4D2Mods.Desktop.exe");
        var other = Path.Combine(_root, "other", Path.GetFileName(target));
        foreach (var mode in new[] { "exited-between-checks", "normalized-recheck", "denied", "unknown", "missing", "relative", "enumeration", "exited",
                     "no-consent", "timeout", "close-denied", "other", "close" })
        {
            var handles = new[] { new MemoryStream(), new MemoryStream(), new MemoryStream() };
            var requests = new List<MemoryStream>();
            MemoryStream[] Enumerate() => mode == "enumeration" ? throw new System.ComponentModel.Win32Exception(5) : handles;
            var imageReads = 0;
            bool Exited(MemoryStream p) => mode == "exited" && p == handles[1]
                || mode == "exited-between-checks" && imageReads == 2 && p == handles[0];
            string? Image(MemoryStream p)
            {
                if (p == handles[0])
                {
                    imageReads++;
                    if (imageReads == 2 && mode == "exited-between-checks") throw new InvalidOperationException();
                    if (imageReads == 2 && mode == "normalized-recheck") return Path.Combine(_root, ".", Path.GetFileName(target));
                    return mode is "other" or "exited" ? other : target;
                }
                if (p == handles[2]) return other;
                return mode switch
                {
                    "denied" => throw new System.ComponentModel.Win32Exception(5),
                    "unknown" or "exited" => throw new InvalidOperationException(),
                    "missing" => null,
                    "relative" => Path.GetFileName(target),
                    _ => other,
                };
            }
            bool Close(MemoryStream p)
            {
                requests.Add(p);
                if (mode == "close-denied") throw new System.ComponentModel.Win32Exception(5);
                return mode != "timeout";
            }
            var result = guard.Invoke(null, [target, mode != "no-consent", (Func<MemoryStream[]>)Enumerate,
                (Func<MemoryStream, bool>)Exited, (Func<MemoryStream, string?>)Image, (Func<MemoryStream, bool>)Close]);
            Assert.True((result is null) == (mode is "other" or "exited" or "close" or "exited-between-checks" or "normalized-recheck"), mode);
            if (mode is "timeout" or "close-denied" or "close" or "normalized-recheck") Assert.Same(handles[0], Assert.Single(requests));
            else Assert.Empty(requests);
            if (mode != "enumeration") Assert.All(handles, p => Assert.False(p.CanRead));
            else foreach (var p in handles) p.Dispose();
        }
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
        // Modal dialogs may outlive the cleanup helper's bounded wait.
        var deleted = codeOnly.IndexOf("RemovePortableFiles(installDir,", StringComparison.Ordinal);
        var message = codeOnly.IndexOf("MessageBox.Show(msg,", deleted, StringComparison.Ordinal);
        var helper = codeOnly.IndexOf("ScheduleLiteralSelfCleanup(", deleted, StringComparison.Ordinal);
        Assert.True(deleted >= 0 && message > deleted && helper > message);
        // Inno owns its files. Waiting here can lock the launcher, and a canceled
        // handoff must not have deleted data or queued an independent cleanup.
        var handoff = codeOnly.IndexOf("if (isVerifiedInnoSetup)", StringComparison.Ordinal);
        Assert.True(handoff > 0 && handoff < deleted);
        Assert.DoesNotContain("ScheduleLiteralSelfCleanup(", codeOnly[..deleted], StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.Delete(", codeOnly[..deleted], StringComparison.Ordinal);
        Assert.DoesNotContain("WaitForExit(", codeOnly[handoff..deleted], StringComparison.Ordinal);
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
        CreateDesktop(app);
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

    [Theory]
    [InlineData("desktop")]
    [InlineData("launcher")]
    [InlineData("data")]
    [InlineData("desktop-readonly")]
    [InlineData("launcher-readonly")]
    public void Portable_commit_holds_both_images_and_can_retry_a_busy_data_file(string locked)
    {
        // Use the actual file commit routine without registration lookup, elevation or self-cleanup.
        var program = System.Reflection.Assembly.Load(File.ReadAllBytes(_builtUninstaller))
            .GetType("L4D2Mods.Uninstaller.Program", throwOnError: true)!;
        var commit = program.GetMethod("RemovePortableFiles", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic)!;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "private-app")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(dir, "portable_data")).FullName;
        var marker = Path.Combine(data, "keep.txt");
        File.WriteAllText(marker, "test");
        var app = Path.Combine(dir, "L4D2Mods.Desktop.exe");
        var launcher = Path.Combine(dir, "SafehouseLauncher.exe");
        CreateDesktop(app);
        CreateProductFile(launcher, "Safehouse Launcher");
        static string Digest(string path) => Convert.ToBase64String(SHA256.HashData(File.ReadAllBytes(path)));
        object[] args = [dir, Digest(app), Digest(launcher), true];
        var path = locked.Split('-')[0] switch { "desktop" => app, "launcher" => launcher, _ => marker };
        var readOnly = locked.EndsWith("-readonly", StringComparison.Ordinal);
        var attributes = File.GetAttributes(path);
        try
        {
            if (readOnly) File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
            using var held = readOnly ? null : File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var failure = Assert.Throws<System.Reflection.TargetInvocationException>(() => commit.Invoke(null, args));
            Assert.IsAssignableFrom<IOException>(failure.InnerException);
        }
        finally
        {
            if (readOnly && File.Exists(path)) File.SetAttributes(path, attributes);
        }
        Assert.True(File.Exists(app));
        Assert.True(File.Exists(launcher));
        Assert.Equal("test", File.ReadAllText(marker));
        commit.Invoke(null, args);
        Assert.False(File.Exists(app));
        Assert.False(File.Exists(launcher));
        Assert.False(Directory.Exists(data));
    }
}
