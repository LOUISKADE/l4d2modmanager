using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class SafehousePluginTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public SafehousePluginTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-plugin-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        Directory.CreateDirectory(Path.Combine(gameData, "cfg"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\100.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Vmt_fix_plugin_fixes_only_broken_model_vmts_and_unplugs_cleanly()
    {
        var badMod = Path.Combine(_installation.WorkshopAddonsRoot, "100.vpk");
        VpkPatchWriter.WriteVpk1(badMod, new Dictionary<string, byte[]>
        {
            ["materials/models/props_doors/freezerdoor01.vmt"] = Encoding.UTF8.GetBytes("LightmappedGeneric\n{\n\t\"$basetexture\" \"metal/freezerdoor01\"\n}\n"),
            ["materials/custom/char_lance.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t\"$basetexture\" \"custom/lance\"\n\t\"$phong\" \"1\"\n}\n"),
            // Normal wall material must NOT be touched
            ["materials/concrete/wall01.vmt"] = Encoding.UTF8.GetBytes("\"LightmappedGeneric\"\n{\n\t\"$basetexture\" \"concrete/wall01\"\n}\n"),
        });

        var svc = new SafehousePluginService(_root);
        var scanned = svc.ScanBrokenModelVmts(new[] { badMod });
        Assert.Equal(2, scanned.Count);
        Assert.DoesNotContain(scanned, x => x.EntryPath.Contains("wall01"));

        var installed = svc.InstallVmtFixMod(_installation, new[] { badMod }, requireGameStopped: false);
        Assert.True(installed.Success, installed.Error);
        Assert.Equal(2, installed.AffectedCount);
        Assert.True(svc.IsVmtFixInstalled(_installation));

        var patchPath = Path.Combine(_installation.AddonsRoot, SafehousePluginService.VmtFixPatchFileName);
        Assert.True(File.Exists(patchPath));
        using (var pkg = Package.Open(patchPath, StringComparison.OrdinalIgnoreCase))
        {
            var e1 = pkg.FindEntry("materials/models/props_doors/freezerdoor01.vmt");
            Assert.NotNull(e1);
            pkg.ReadEntry(e1!, out var b1, false);
            Assert.StartsWith("VertexLitGeneric", Encoding.UTF8.GetString(b1!));

            var e2 = pkg.FindEntry("materials/custom/char_lance.vmt");
            Assert.NotNull(e2);
            pkg.ReadEntry(e2!, out var b2, false);
            Assert.StartsWith("\"VertexLitGeneric\"", Encoding.UTF8.GetString(b2!));

            Assert.Null(pkg.FindEntry("materials/concrete/wall01.vmt"));
            Assert.NotNull(pkg.FindEntry("addoninfo.txt"));
        }

        Assert.True(new AddonListReader().Read(_installation.AddonListPath).Find(SafehousePluginService.VmtFixPatchFileName)?.Enabled == true);

        var removed = svc.RemoveVmtFixMod(_installation, requireGameStopped: false);
        Assert.True(removed.Success, removed.Error);
        Assert.False(svc.IsVmtFixInstalled(_installation));
        Assert.False(File.Exists(patchPath));
    }

    [Fact]
    public void Coop_fast_join_plugin_inserts_and_unplugs_without_touching_user_cfg_lines()
    {
        var autoexec = Path.Combine(_installation.GameDataRoot, "cfg", "autoexec.cfg");
        var listen = Path.Combine(_installation.GameDataRoot, "cfg", "listenserver.cfg");
        File.WriteAllText(autoexec, "bind \"f\" \"impulse 100\"\r\n", new UTF8Encoding(false));
        File.WriteAllText(listen, "// my host cfg\r\n", new UTF8Encoding(false));

        var svc = new SafehousePluginService(_root);
        Assert.False(svc.IsCoopFastJoinInstalled(_installation));

        var on = svc.InstallCoopFastJoin(_installation);
        Assert.True(on.Success, on.Error);
        Assert.True(svc.IsCoopFastJoinInstalled(_installation));
        Assert.Contains("cl_downloadfilter none", File.ReadAllText(autoexec));
        Assert.Contains("bind \"f\" \"impulse 100\"", File.ReadAllText(autoexec));
        Assert.Contains("sv_consistency 0", File.ReadAllText(listen));

        var off = svc.RemoveCoopFastJoin(_installation);
        Assert.True(off.Success, off.Error);
        Assert.False(svc.IsCoopFastJoinInstalled(_installation));
        Assert.Equal("bind \"f\" \"impulse 100\"\r\n", File.ReadAllText(autoexec));
        Assert.Equal("// my host cfg\r\n", File.ReadAllText(listen));
    }

    [Fact]
    public void Coop_fast_join_install_and_remove_roll_back_first_file_when_second_file_is_locked()
    {
        var autoexec = Path.Combine(_installation.GameDataRoot, "cfg", "autoexec.cfg");
        var listen = Path.Combine(_installation.GameDataRoot, "cfg", "listenserver.cfg");
        var svc = new SafehousePluginService(_root);

        // Case 1: autoexec did NOT exist, listenserver is locked -> install fails and autoexec stays non-existent!
        File.WriteAllText(listen, "// locked host\r\n", new UTF8Encoding(false));
        var listenBefore = File.ReadAllBytes(listen);
        using (new FileStream(listen, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failInstall = svc.InstallCoopFastJoin(_installation);
            Assert.False(failInstall.Success);
        }
        Assert.False(File.Exists(autoexec));
        Assert.Equal(listenBefore, File.ReadAllBytes(listen));
        Assert.Equal(CoopFastJoinState.NotInstalled, svc.GetCoopFastJoinState(_installation));

        // Case 2: autoexec exists with UTF-8 BOM + LF + comment -> install succeeds, then lock listenserver during Remove -> autoexec rolls back byte-for-byte!
        var bomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var origAutoBytes = bomUtf8.GetPreamble().Concat(bomUtf8.GetBytes("// my comment\nbind \"k\" \"kill\"\n")).ToArray();
        File.WriteAllBytes(autoexec, origAutoBytes);

        Assert.True(svc.InstallCoopFastJoin(_installation).Success);
        Assert.Equal(CoopFastJoinState.Installed, svc.GetCoopFastJoinState(_installation));
        var installedAutoBytes = File.ReadAllBytes(autoexec);
        // Verify BOM preserved!
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, installedAutoBytes[..3]);

        using (new FileStream(listen, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failRemove = svc.RemoveCoopFastJoin(_installation);
            Assert.False(failRemove.Success);
        }
        Assert.Equal(installedAutoBytes, File.ReadAllBytes(autoexec));
        Assert.Equal(CoopFastJoinState.Installed, svc.GetCoopFastJoinState(_installation));

        // Unlock and remove cleanly -> exact original bytes (including BOM + LF) restored!
        Assert.True(svc.RemoveCoopFastJoin(_installation).Success);
        Assert.Equal(origAutoBytes, File.ReadAllBytes(autoexec));
        Assert.Equal(listenBefore, File.ReadAllBytes(listen));
    }

    [Fact]
    public void Coop_fast_join_detects_partially_installed_state()
    {
        var listen = Path.Combine(_installation.GameDataRoot, "cfg", "listenserver.cfg");
        var svc = new SafehousePluginService(_root);
        Assert.True(svc.InstallCoopFastJoin(_installation).Success);
        File.WriteAllText(listen, "// stripped\r\n");
        Assert.Equal(CoopFastJoinState.PartiallyInstalled, svc.GetCoopFastJoinState(_installation));
    }

    [Theory]
    [InlineData("// cfg")]
    [InlineData("// cfg\n\n\n")]
    [InlineData("// cfg\r\n\r\n")]
    [InlineData("中文注释\nbind a b")]
    [InlineData("legacy")]
    public void Coop_toggle_preserves_original_bytes_and_line_endings(string text)
    {
        var path = Path.Combine(_installation.GameDataRoot, "cfg", "autoexec.cfg");
        var bytes = text == "legacy" ? new byte[] { 47, 47, 32, 0xd6, 0xd0, 0xce, 0xc4 } : Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(path, bytes);
        var svc = new SafehousePluginService(_root);
        Assert.True(svc.InstallCoopFastJoin(_installation, false).Success);
        var once = File.ReadAllBytes(path);
        Assert.True(svc.InstallCoopFastJoin(_installation, false).Success);
        Assert.Equal(once, File.ReadAllBytes(path));
        Assert.True(svc.RemoveCoopFastJoin(_installation, false).Success);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("autoexec.cfg", "cl_downloadfilter none", "cl_downloadfilter all")]
    [InlineData("listenserver.cfg", "sv_consistency 0", "sv_consistency 1")]
    [InlineData("autoexec.cfg", "cl_downloadfilter none\n", "")]
    [InlineData("listenserver.cfg", "sv_consistency 0", "cl_downloadfilter none\nsv_consistency 0")]
    public void Coop_status_checks_the_managed_commands_for_each_file_and_recovers_after_repair(
        string name, string before, string after)
    {
        var service = new SafehousePluginService(_root);
        var path = Path.Combine(_installation.GameDataRoot, "cfg", name);
        const string original = "user_setting 1";
        File.WriteAllText(path, original);
        Assert.True(service.InstallCoopFastJoin(_installation, false).Success);
        Assert.True(service.IsCoopFastJoinInstalled(_installation));
        var installed = File.ReadAllText(path);
        Assert.Contains(before, installed);
        var changed = installed.Replace(before, after, StringComparison.Ordinal);
        File.WriteAllText(path, changed);
        Assert.Equal(CoopFastJoinState.Unavailable, service.GetCoopFastJoinState(_installation));
        Assert.False(service.InstallCoopFastJoin(_installation, false).Success);
        Assert.False(service.RemoveCoopFastJoin(_installation, false).Success);
        Assert.Equal(changed, File.ReadAllText(path));
        File.WriteAllText(path, installed);
        Assert.True(service.IsCoopFastJoinInstalled(_installation));
        Assert.True(service.RemoveCoopFastJoin(_installation, false).Success);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void Coop_keeps_user_edits_inside_marker_block_and_leaves_both_files_intact()
    {
        var svc = new SafehousePluginService(_root);
        Assert.True(svc.InstallCoopFastJoin(_installation, false).Success);
        var path = Path.Combine(_installation.GameDataRoot, "cfg", "listenserver.cfg");
        var other = Path.Combine(_installation.GameDataRoot, "cfg", "autoexec.cfg");
        File.WriteAllText(path, File.ReadAllText(path).Replace("sv_consistency 0", "custom_setting 1"));
        var a = File.ReadAllBytes(path);
        var b = File.ReadAllBytes(other);
        Assert.False(svc.RemoveCoopFastJoin(_installation, false).Success);
        Assert.Equal(a, File.ReadAllBytes(path));
        Assert.Equal(b, File.ReadAllBytes(other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Coop_updates_from_another_workspace_wait_for_the_same_cfg_directory(bool remove)
    {
        var cfg = Path.Combine(_installation.GameDataRoot, "cfg");
        var autoexec = Path.Combine(cfg, "autoexec.cfg");
        var service = new SafehousePluginService(Path.Combine(_root, "current"));
        File.WriteAllText(autoexec, "user preferences");
        if (remove) Assert.True(service.InstallCoopFastJoin(_installation, false).Success);
        var before = File.ReadAllBytes(autoexec);
        PluginOperationResult Change() => remove
            ? service.RemoveCoopFastJoin(_installation, false)
            : service.InstallCoopFastJoin(_installation, false);

        using (var gate = L4D2Mods.Infrastructure.Indexing.WriteLock.TryAcquireForTarget(
            Path.Combine(_root, "other", "safehouse_coop_cfg.lock"), "other workspace", cfg))
        {
            Assert.True(gate.IsHeld);
            Assert.False(Change().Success);
            Assert.Equal(before, File.ReadAllBytes(autoexec));
        }
        Assert.True(Change().Success);
        Assert.Equal(!remove, service.IsCoopFastJoinInstalled(_installation));
    }

    [Fact]
    public async Task Coop_config_directory_link_rejects_both_operations_then_allows_a_retry()
    {
        var service = new SafehousePluginService(_root);
        var cfg = Path.Combine(_installation.GameDataRoot, "cfg");
        var outside = Path.Combine(_root, "other-cfg");
        File.WriteAllText(Path.Combine(cfg, "autoexec.cfg"), "user preferences");
        Assert.True(service.InstallCoopFastJoin(_installation, false).Success);
        Directory.Move(cfg, outside);
        var original = File.ReadAllBytes(Path.Combine(outside, "autoexec.cfg"));

        // A junction needs no symlink privilege. Both paths belong to this fixture.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "pwsh.exe",
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "New-Item -ItemType Junction -Path 'left4dead2/cfg' -Target (Join-Path $PWD 'other-cfg') -ErrorAction Stop | Out-Null" },
        });
        Assert.NotNull(process);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        Assert.True(File.GetAttributes(cfg).HasFlag(FileAttributes.ReparsePoint));
        try
        {
            Assert.Equal(CoopFastJoinState.Unavailable, service.GetCoopFastJoinState(_installation));
            Assert.False(service.RemoveCoopFastJoin(_installation, false).Success);
            Assert.False(service.InstallCoopFastJoin(_installation, false).Success);
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(outside, "autoexec.cfg")));
        }
        finally { Directory.Delete(cfg, recursive: false); }

        Directory.Move(outside, cfg);
        Assert.True(service.RemoveCoopFastJoin(_installation, false).Success);
        Assert.Equal("user preferences", File.ReadAllText(Path.Combine(cfg, "autoexec.cfg")));
    }
}
