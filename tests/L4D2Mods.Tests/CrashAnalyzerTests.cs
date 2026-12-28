using System.IO.Compression;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class CrashAnalyzerTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public CrashAnalyzerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-crash-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\t\"workshop\\999999.vpk\"\t\t\"1\"\n}\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Session_startup_rejections_survive_long_maps_without_linking_old_or_successful_loads()
    {
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        var badFile = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        File.WriteAllText(badFile, "manual installation");
        File.WriteAllText(log, "Engine Error: old session\n");
        var checkpoint = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
        File.AppendAllText(log,
            $"Can't load malformed vpk \"{badFile.ToLowerInvariant()}\"\n" +
            ">>> Loading addon script workshop/77.vpk/scripts/vscripts/director_base_addon.nut\n" +
            "VSCRIPT: Running mapspawn.nut\n" + new string('x', 480000) + "\n" +
            string.Concat(Enumerable.Repeat("normal activity\n", 230)) +
            "Attempted to precache unknown particle system \"missing_effect\"!\n");
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(20), consoleCheckpoint: checkpoint);
        Assert.False(report.IsAbnormalExit);
        Assert.Equal(200, report.ConsoleLogTail.Count);
        Assert.DoesNotContain(report.ConsoleLogTail, l => l.Contains("malformed", StringComparison.Ordinal));
        Assert.Equal(2, report.KeyErrorLines.Count);
        Assert.Contains(report.KeyErrorLines, l => l.Contains("malformed vpk", StringComparison.Ordinal));
        Assert.Contains(report.KeyErrorLines, l => l.Contains("unknown particle system", StringComparison.Ordinal));
        Assert.Equal("workshop:999999", Assert.Single(report.SuspectMods).StableKey);
        Assert.StartsWith("Engine Error: old session", File.ReadAllText(log));
    }

    [Fact]
    public void Runtime352_matches_verified_text_issues_and_particle_dependency_without_changing_any_files()
    {
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        var path = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        var dependency = Path.Combine(_installation.WorkshopAddonsRoot, "111.vpk");
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\"workshop\\999999.vpk\" \"1\"\n\"workshop\\111.vpk\" \"0\"\n}\n");
        VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]>
        {
            ["materials/items/pack.vmt"] = "Shader\n{\n$flag 1\n$flag 1\n}"u8.ToArray(),
            ["resource/ui/hud/panel.res"] = "Panel\n{\n\"test\" \"}\"\n// }"u8.ToArray(),
            ["materials/vgui/bg.vmt"] = "Shader\n{\n｝"u8.ToArray(),
            ["models/test.mdl"] = "\0my_effect follow attachment\0"u8.ToArray(),
            ["models/no.mdl"] = "\0my_effect_longer\0"u8.ToArray(),
        });
        VpkPatchWriter.WriteVpk1(dependency, new Dictionary<string, byte[]>
        {
            ["particles/example.pcf"] = "\0my_effect\0"u8.ToArray(),
        });
        File.WriteAllText(log, """
            Error! Flag "$flag" is multiply defined in material "items/pack"!
            KeyValues Error: RecursiveLoadFromBuffer: got EOF instead of keyname in file resource/UI/HUD/panel.res
            KeyValues Error: RecursiveLoadFromBuffer: got NULL key in file materials/vgui/bg.vmt
            Attempted to precache unknown particle system "my_effect"!
            """);
        var before = new[] { path, dependency, _installation.AddonListPath, log }.ToDictionary(p => p, File.ReadAllBytes);
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 400, 800,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(20));
        Assert.False(report.IsAbnormalExit);
        var match = Assert.Single(report.SuspectMods);
        Assert.Equal(4, match.ResourceWarnings.Count);
        Assert.Contains(match.ResourceWarnings, w => w.Kind == ResourceWarningKind.DuplicateMaterialKey && w.Symbol == "$flag");
        Assert.Contains(match.ResourceWarnings, w => w.Kind == ResourceWarningKind.MissingBrace && w.Path.EndsWith("panel.res", StringComparison.Ordinal));
        Assert.Contains(match.ResourceWarnings, w => w.Kind == ResourceWarningKind.FullWidthBrace);
        Assert.Contains(match.ResourceWarnings, w => w.Kind == ResourceWarningKind.ParticleReference &&
            w.Provider == "workshop/111.vpk" && w.Path == "models/test.mdl");
        Assert.DoesNotContain("models/no.mdl", match.MatchedPaths);
        Assert.NotEmpty(match.StatFingerprint!);
        Assert.Equal(GameInstallation.NormalizeInstallRoot(_installation.InstallRoot), report.InstallationRoot);
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Assert.DoesNotContain("my_effect", new CrashAnalyzer(_root).FormatPlainTextSummary(report));
    }

    [Theory]
    [InlineData("Root { \"str\" \"｝\" }")]
    [InlineData("Root { // ｛\n \"path\" \"x\\y\" }")]
    [InlineData("Root { \"a\" \"\\\"{\\\"\" }")]
    [InlineData("Root { \"a\" \"x//y\" }")]
    public void Runtime352_quoted_braces_and_comments_are_not_a_missing_brace(string text) =>
        Assert.Null(LoggedResourceChecks.InspectBraces(text));

    [Fact]
    public void Runtime352_game_collision_lists_both_active_providers_without_accusing_shared_hooks()
    {
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\"workshop\\999999.vpk\" \"1\"\n\"workshop\\111.vpk\" \"1\"\n\"workshop\\333.vpk\" \"0\"\n}\n");
        const string item = "materials/effects/flashlight001.vtf";
        foreach (var id in new[] { "999999", "111", "333" })
        {
            VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, id + ".vpk"), new Dictionary<string, byte[]>
            {
                [item] = Encoding.ASCII.GetBytes(id),
                ["scripts/vscripts/director_base_addon.nut"] = Encoding.ASCII.GetBytes(id),
            });
        }
        File.WriteAllText(log, $"File {item} collides in VPKs:\nLamp A\nLamp B\nFile scripts/vscripts/director_base_addon.nut collides in VPKs:\n");
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 400, 800,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(20));
        Assert.False(report.IsAbnormalExit);
        Assert.Single(report.KeyErrorLines);
        Assert.Equal(2, report.SuspectMods.Count);
        Assert.DoesNotContain(report.SuspectMods, m => m.StableKey == "workshop:333");
        Assert.All(report.SuspectMods, s =>
        {
            Assert.Equal(item, Assert.Single(s.MatchedPaths));
            Assert.Equal(ResourceWarningKind.FileCollision, Assert.Single(s.ResourceWarnings).Kind);
        });
    }

    [Fact]
    public void Runtime352_matches_only_declared_missing_particles_and_keeps_map_rendering_warnings_nonfatal()
    {
        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]>
        {
            ["particles/particles_manifest.txt"] = "list {\nfile !particles/one+two.pcf\n\"file\" \"particles/also.pcf\"\n//file !particles/not.pcf\n}"u8.ToArray(),
            ["maps/example.bsp"] = [1, 2],
        });
        var path = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(path, """
            Particles: Missing 'particles/one+two.pcf'
            Particles: Missing 'particles/one+two.pcf'
            Particles: Missing 'particles/also.pcf'
            Particles: Missing 'particles/not.pcf'
            Host_NewGame on map example

            """ + string.Concat(Enumerable.Repeat("Too many vertex format changes in frame, whole world not rendered\n", 1421)));
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.False(report.IsAbnormalExit);
        var mod = Assert.Single(report.SuspectMods);
        Assert.Contains(report.KeyErrorLines, s => s.Contains("(×1421)", StringComparison.Ordinal));
        Assert.Contains(mod.ResourceWarnings, w => w.Kind == ResourceWarningKind.MapRendering && w.Path == "maps/example.bsp");
        Assert.Contains(mod.ResourceWarnings, w => w.Kind == ResourceWarningKind.MissingParticleFiles && w.Symbol == "2");
        File.WriteAllText(path, "Particles: Missing 'particles/not.pcf'\n");
        Assert.Empty(new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30)).SuspectMods);
    }

    [Fact]
    public void Runtime352_template_errors_during_a_level_change_belong_only_to_the_loaded_destination()
    {
        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]>
        {
            ["maps/city.bsp"] = [1],
            ["maps/roof.bsp"] = [2],
            ["materials/station.vmt"] = "Shader {\n\"$basetexture\" \"path\""u8.ToArray(),
        });
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(log, """
            ---- Host_NewGame ----
            KeyValues Error: got EOF instead of keyname in file materials/station.vmt
            Host_NewGame on map city
            Map: city
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/city/grey_200_20)
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/city/grey_200_20)
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/roof/other)
            ---- Host_Changelevel ----
            Couldn't find any entities named pos_a, which point_template escape is specifying.
            Couldn't find any entities named pos_a, which point_template escape is specifying.
            Couldn't find any entities named pos_b, which point_template escape is specifying.
            Precache called on a point_template that has no templates: escape
            Map: roof
            """);
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.False(report.IsAbnormalExit);
        var findings = Assert.Single(report.SuspectMods).ResourceWarnings;
        Assert.Equal(3, findings.Count);
        Assert.Contains(findings, w => w.Kind == ResourceWarningKind.MissingBrace);
        Assert.Contains(findings, w => w.Path == "maps/roof.bsp" && w.Symbol == "2" &&
            w.Explain(false).Contains("实体", StringComparison.Ordinal) && w.Explain(true).Contains("template", StringComparison.Ordinal));
        Assert.Contains(findings, w => w.Path == "maps/city.bsp" && w.Symbol == "1" &&
            w.Explain(false).Contains("材质", StringComparison.Ordinal) && w.Explain(true).Contains("material", StringComparison.Ordinal));
    }

    [Fact]
    public void Runtime352_loading_material_warnings_require_the_confirmed_destination()
    {
        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]>
        {
            ["maps/city.bsp"] = [1],
            ["maps/roof.bsp"] = [2],
        });
        File.WriteAllText(Path.Combine(_installation.GameDataRoot, "console.log"), """
            Map: city
            ---- Host_Changelevel ----
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/roof/abandoned)
            ---- Host_Changelevel ----
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/city/previous)
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/roof/grey_200_20)
            Requesting texture value from var "$basetexture" which is not a texture value (material: maps/ROOF/grey_200_20)
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/roof/metal_32_10)
            Map: roof
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/roof/metal_32_10)
            ---- Host_Changelevel ----
            Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/city/unconfirmed)
            """);
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.False(report.IsAbnormalExit);
        var finding = Assert.Single(Assert.Single(report.SuspectMods).ResourceWarnings);
        Assert.Equal(ResourceWarningKind.MapMaterials, finding.Kind);
        Assert.Equal("maps/roof.bsp", finding.Path);
        Assert.Equal("2", finding.Symbol);
    }

    [Theory]
    [InlineData("Map: stock")]
    [InlineData("Map: ../invalid")]
    [InlineData("---- Host_Disconnect ----")]
    [InlineData("---- Host_NewGame ----")]
    public void Runtime352_unconfirmed_materials_do_not_follow_a_later_load(string boundary)
    {
        var maps = new LoggedMapChecks();
        maps.Observe("---- Host_Changelevel ----");
        maps.Observe("""Requesting texture value from var "$bumpmap" which is not a texture value (material: maps/city/grey)""");
        maps.Observe(boundary);
        maps.Observe("Map: city");
        Assert.Empty(maps.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Runtime352_unconfirmed_template_names_stock_maps_and_markers_across_log_gaps_do_not_implicate_campaigns(bool midLoad)
    {
        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]> { ["maps/city.bsp"] = [1] });
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(log, "");
        var checkpoint = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
        const string warning = "Couldn't find any entities named lamp, which point_template exit is specifying.\n";
        const string texture = "Requesting texture value from var \"$bumpmap\" which is not a texture value (material: maps/city/grey)\n";
        File.AppendAllText(log, "Host_NewGame on map stock\n" + warning +
            "---- Host_Changelevel ----\n" + warning + "---- Host_NewGame ----\nMap: city\nPlayer : " + warning +
            (midLoad ? "---- Host_Changelevel ----\n" + texture + warning : "") +
            new string('x', 3 * 1024 * 1024) + "\n" + warning + "Too many vertex format changes in frame, whole world not rendered\nMap: city\n" +
            "---- Host_Changelevel ----\n" + warning);
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30), consoleCheckpoint: checkpoint);
        Assert.False(report.IsAbnormalExit);
        Assert.True(report.IsConsoleSampled);
        Assert.Empty(report.SuspectMods);
    }

    [Fact]
    public void Runtime352_generic_map_warnings_do_not_claim_a_specific_model_crash_or_prescribe_a_shader_patch()
    {
        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpk, new Dictionary<string, byte[]> { ["maps/arena.bsp"] = [1] });
        File.WriteAllText(Path.Combine(_installation.GameDataRoot, "console.log"),
            "Host_NewGame on map arena\nToo many vertex format changes in frame, whole world not rendered\n");
        var analyzer = new CrashAnalyzer(_root);
        var abnormal = analyzer.Analyze(_installation, -1, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.True(abnormal.IsAbnormalExit);
        Assert.DoesNotContain("studiorender", abnormal.PrimaryCauseTitle, StringComparison.OrdinalIgnoreCase);
        var stale = abnormal with { PrimaryCauseTitle = "3D 模型渲染异常 (studiorender.dll)" };
        Assert.Equal(abnormal.PrimaryCauseTitle, CrashAnalyzer.ConsistentDiagnosis(stale).PrimaryCauseTitle);
        var normal = analyzer.Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.False(normal.IsAbnormalExit);
        Assert.DoesNotContain("着色器修复", normal.SuggestedAction, StringComparison.Ordinal);
        var model = CrashAnalyzer.DiagnoseRootCause(-1, 200, 400, "studiorender.dll", null, [], [], null);
        Assert.Contains("studiorender", model.Title, StringComparison.OrdinalIgnoreCase);
        var asset = CrashAnalyzer.DiagnoseRootCause(-1, 200, 400, null, null, ["Vertex File 'models/a.mdl' checksum bad inline!"], [], null);
        Assert.Equal("模型文件数据异常", asset.Title);
    }

    [Fact]
    public void Runtime352_material_spam_preserves_the_middle_of_a_verified_game_log_and_all_matching_files()
    {
        var entries = new Dictionary<string, byte[]>
        {
            ["materials/test/display.vmt"] = "Shader { }"u8.ToArray(),
            ["materials/test/model.vmt"] = "Shader\n{\n\"$selfillum \"1\"\n}"u8.ToArray(),
            ["materials/test/eye.vmt"] = "Shader\n{\n$phongtint [1 .65 .55]\n}"u8.ToArray(),
            ["materials/test/values.vmt"] = "Shader\n{\n$detailtint 1 1 1\n}"u8.ToArray(),
        };
        var info = new StringBuilder();
        for (var i = 0; i < 11; i++)
        {
            entries[$"materials/test/f{i}.vmt"] = "Shader\n{\n$key 1\n$key 2\n$second \"1\"\n$second\"2\"\n"u8.ToArray();
            info.AppendLine($"KeyValues Error: got EOF instead of keyname in file materials/test/f{i}.vmt");
            foreach (var key in new[] { "$key", "$second" })
                info.AppendLine($"Error! Variable \"{key}\" is multiply defined in material \"test/f{i}\"!");
        }
        info.AppendLine("KeyValues Error: got NULL key in file materials/test/model.vmt");
        info.AppendLine("KeyValues Error: KV Conditional Evaluation Error in file materials/test/eye.vmt");
        info.AppendLine("Error! Variable \"1\" is multiply defined in material \"test/values\"!");
        VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk"), entries);
        const string line = "Material test/display does not support vertex format used by the mesh (maybe missing fields or mismatched vertex compression?), mesh will not be rendered.\n";
        var path = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(path, "Engine Error: previous session\n");
        var checkpoint = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
        File.AppendAllText(path, string.Concat(Enumerable.Repeat(line, 2200)) + info + string.Concat(Enumerable.Repeat(line, 2274)));
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1),
            TimeSpan.FromSeconds(30), consoleCheckpoint: checkpoint);
        Assert.False(report.IsAbnormalExit);
        Assert.Contains(report.KeyErrorLines, l => l.EndsWith("(×4474)", StringComparison.Ordinal));
        var item = Assert.Single(report.SuspectMods);
        Assert.Equal(15, item.MatchedPaths.Count);
        Assert.Equal(11, item.ResourceWarnings.Count(w => w.Kind == ResourceWarningKind.MissingBrace));
        Assert.Equal(22, item.ResourceWarnings.Count(w => w.Kind == ResourceWarningKind.DuplicateMaterialKey));
        Assert.Contains(item.ResourceWarnings, w => w.Path.EndsWith("display.vmt", StringComparison.Ordinal) && w.Explain(true).Contains("mesh", StringComparison.Ordinal));
        Assert.Contains(item.ResourceWarnings, w => w.Path.EndsWith("model.vmt", StringComparison.Ordinal) && w.Explain(false).Contains("引号", StringComparison.Ordinal));
        Assert.Contains(item.ResourceWarnings, w => w.Path.EndsWith("eye.vmt", StringComparison.Ordinal) && w.Explain(true).Contains("vector", StringComparison.Ordinal));
        Assert.Contains(item.ResourceWarnings, w => w.Path.EndsWith("values.vmt", StringComparison.Ordinal) && w.Symbol == "1");
        Assert.True(item.Reason.Length < 1400);
        Assert.DoesNotContain("test/", new CrashAnalyzer(_root).FormatPlainTextSummary(report));
    }

    [Fact]
    public void Runtime352_manual_log_recovery_finds_a_full_latest_header_and_never_imports_an_older_failure()
    {
        var path = Path.Combine(_installation.GameDataRoot, "console.log");
        var first = CrashAnalyzer.CaptureConsole(_installation.GameDataRoot);
        Assert.NotNull(first);
        Assert.Equal(0, first.Length);
        var output = string.Concat(Enumerable.Repeat("body without warnings\n", 26000));
        File.WriteAllText(path, "Engine Error: wrong run\nParent cvar in server.dll not allowed (test)\n" +
            "Game supporting (2) split screen players\nmaxplayers set to 18\nError: materials/new.vmt\n" + output);
        var analyzer = new CrashAnalyzer(_root);
        var report = analyzer.Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.Zero);
        Assert.False(report.IsAbnormalExit);
        Assert.False(report.IsConsoleSampled);
        Assert.Equal("Error: materials/new.vmt", Assert.Single(report.KeyErrorLines));
        File.WriteAllText(path, "Engine Error: old log without a startup header\n" + output);
        var fallback = analyzer.Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.Zero);
        Assert.False(fallback.IsAbnormalExit);
        Assert.True(fallback.IsConsoleSampled);
        Assert.Empty(fallback.KeyErrorLines);
        Assert.Contains("日志取样", analyzer.FormatPlainTextSummary(fallback));
        Assert.DoesNotContain("日志取样", analyzer.FormatPlainTextSummary(report));
        Assert.DoesNotContain("old log", analyzer.FormatPlainTextSummary(fallback));
    }

    [Fact]
    public void Runtime352_bare_material_names_do_not_accuse_a_separate_texture_only_provider()
    {
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\n{\n\"workshop\\999999.vpk\" \"1\"\n\"workshop\\111.vpk\" \"1\"\n}\n");
        foreach (var (id, ext) in new[] { ("999999", "vmt"), ("111", "vtf") })
            VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, id + ".vpk"),
                new Dictionary<string, byte[]> { ["materials/weapon/body." + ext] = "Shader { }"u8.ToArray() });
        var path = Path.Combine(_installation.GameDataRoot, "console.log");
        var analyzer = new CrashAnalyzer(_root);
        foreach (var (message, id) in new[]
        {
            ("Material weapon/body does not support vertex format used by the mesh (maybe missing fields)", "999999"),
            ("Error! Flag \"$test\" is multiply defined in material \"weapon/body\"!", "999999"),
            ("Error loading texture materials/weapon/body.vtf", "111"),
        })
        {
            File.WriteAllText(path, message);
            var report = analyzer.Analyze(_installation, 0, 200, 400, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.Zero);
            Assert.Equal("workshop:" + id, Assert.Single(report.SuspectMods).StableKey);
        }
    }

    [Fact]
    public void Runtime352_large_material_groups_are_bounded_with_a_visible_limit_and_keep_all_error_lines()
    {
        var files = Enumerable.Range(0, 72).ToDictionary(i => $"materials/items/{i}.vmt",
            _ => "VertexLitGeneric\n{\n"u8.ToArray());
        VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk"), files);
        File.WriteAllLines(Path.Combine(_installation.GameDataRoot, "console.log"),
            files.Keys.Select(k => $"KeyValues Error: got EOF instead of keyname in file {k}"));
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        var suspect = Assert.Single(report.SuspectMods);
        Assert.Equal(64, suspect.MatchedPaths.Count);
        Assert.Equal(72, report.KeyErrorLines.Count);
        Assert.Contains(suspect.ResourceWarnings, w => w.Kind == ResourceWarningKind.MatchesLimited);
        Assert.Contains("仅列出前 64 个", suspect.Reason);
        Assert.Contains("first 64 matching", ResourceWarning.FormatGroup(suspect.ResourceWarnings, true));
        Assert.True(suspect.Reason.Length < 300);
    }

    [Fact]
    public void Runtime352_recognizes_legacy_GBK_brace_and_does_not_mix_previous_sessions()
    {
        var bytes = "Shader {\r\n$flag 1\r\n"u8.ToArray().Concat(new byte[] { 0xa3, 0xfd }).ToArray();
        Assert.Equal(ResourceWarningKind.FullWidthBrace, LoggedResourceChecks.InspectBraces(LoggedResourceChecks.DecodeResource(bytes)));
        var path = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(path, """
            Engine Error: stale
            Parent cvar in server.dll not allowed (test)
            Game supporting (2) split screen players
            maxplayers set to 18
            >>> Loading addon script scripts/vscripts/error.nut
            Done
            """);
        var report = new CrashAnalyzer(_root).Analyze(_installation, null, 400, 800,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(20));
        Assert.Empty(report.KeyErrorLines);
        Assert.False(report.IsAbnormalExit);
        Assert.Contains("Done", report.ConsoleLogTail);
    }

    [Fact]
    public void Normal_script_loads_and_path_listings_do_not_accuse_a_mod()
    {
        var log = Path.Combine(_installation.GameDataRoot, "console.log");
        VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk"),
            new Dictionary<string, byte[]> { ["scripts/vscripts/ok.nut"] = [1] });
        File.WriteAllText(log, ">>> Loading addon script workshop/999999.vpk/scripts/vscripts/ok.nut\nVSCRIPT: Running init.nut\n");
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 200, 400,
            DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(20));
        Assert.Empty(report.KeyErrorLines);
        Assert.Empty(report.SuspectMods);
        Assert.False(report.IsAbnormalExit);
    }

    [Fact]
    public void Rejection_from_a_different_installation_is_not_bound_by_workshop_id_alone()
    {
        File.WriteAllText(Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk"), "text");
        File.WriteAllText(Path.Combine(_installation.GameDataRoot, "console.log"),
            "Can't load malformed vpk \"D:\\other\\addons\\workshop\\999999.vpk\"\n");
        var report = new CrashAnalyzer(_root).Analyze(_installation, 0, 100, 300, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(30));
        Assert.Empty(report.SuspectMods);
        Assert.Single(report.KeyErrorLines);
    }

    [Fact]
    public void Identifies_suspect_mod_from_console_log_and_exports_zip_report()
    {
        // 创建一个包含出错模型路径的启用 VPK
        var vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk");
        VpkPatchWriter.WriteVpk1(vpkPath, new Dictionary<string, byte[]>
        {
            ["models/survivors/survivor_gambler.mdl"] = Encoding.UTF8.GetBytes("FAKE-MDL"),
        });

        // 模拟 console.log 里的报错记录
        var consoleLog = Path.Combine(_installation.GameDataRoot, "console.log");
        File.WriteAllText(consoleLog,
            "Loading map c1m1_hotel\n" +
            "Error: Vertex File for 'models/survivors/survivor_gambler.mdl' checksum bad inline!\n",
            new UTF8Encoding(false));

        var analyzer = new CrashAnalyzer(Path.Combine(_root, "reports"));
        var report = analyzer.Analyze(
            _installation,
            exitCode: unchecked((int)0xC0000005),
            peakWorkingSetMb: 1850,
            peakVirtualMb: 2100,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            TimeSpan.FromMinutes(5),
            new Dictionary<string, string> { ["workshop:999999"] = "测试尼克模型包" });

        Assert.True(report.IsAbnormalExit);
        Assert.Single(report.SuspectMods);
        Assert.Equal("测试尼克模型包", report.SuspectMods[0].DisplayName);

        // 持久化与重新读取
        var loaded = analyzer.LoadLatest();
        Assert.NotNull(loaded);
        Assert.Equal(report.ReportId, loaded!.ReportId);

        // 导出 PCL2 风格诊断 ZIP 包
        var zipPath = Path.Combine(_root, "diag.zip");
        analyzer.ExportReportZip(report, zipPath, includePrivateDetails: true);
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("00-崩溃诊断摘要.txt"));
        Assert.NotNull(zip.GetEntry("01-report.json"));
        Assert.NotNull(zip.GetEntry("02-console-tail.log"));
        Assert.NotNull(zip.GetEntry("03-enabled-mods.txt"));
    }

    [Fact]
    public void Diagnoses_32bit_oom_when_virtual_memory_peaks_high()
    {
        var (title, _, _) = CrashAnalyzer.DiagnoseRootCause(
            exitCode: -1,
            peakWorkingSetMb: 2650,
            peakVirtualMb: 3100,
            faultModule: "tier0.dll",
            faultException: "0xC0000005",
            Array.Empty<string>(),
            Array.Empty<CrashSuspectMod>(),
            null);

        Assert.Contains("内存耗尽", title);
    }

    [Fact]
    public void Backslash_console_log_paths_still_find_the_suspect_mod()
    {
        VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, "999999.vpk"), new Dictionary<string, byte[]>
        {
            ["models/survivors/survivor_gambler.mdl"] = Encoding.UTF8.GetBytes("FAKE-MDL"),
        });
        File.WriteAllText(
            Path.Combine(_installation.GameDataRoot, "console.log"),
            "Error: Vertex File for 'models\\survivors\\survivor_gambler.mdl' checksum bad inline!\n",
            new UTF8Encoding(false));

        var report = new CrashAnalyzer(Path.Combine(_root, "reports"))
            .Analyze(_installation, -1, 100, 200, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromMinutes(1));

        Assert.Contains(report.SuspectMods, s => s.StableKey == "workshop:999999");
    }

    [Fact]
    public void Event_block_timestamp_is_not_used_as_exception_code()
    {
        const string block = "Faulting application name: left4dead2.exe, version: 1.0.0.0, time stamp: 0x5f2a1b3c\n" +
                             "Exception code: 0xc0000005\n" +
                             "Faulting module name: engine.dll, version: 1.0.0.0, time stamp: 0x12345678\n";

        var parsed = CrashAnalyzer.ParseFaultingEventBlock(block);

        Assert.Equal("engine.dll", parsed.Module);
        Assert.Equal("0xc0000005", parsed.ExceptionCode);
    }

    [Fact]
    public void Default_export_and_clipboard_omit_private_values_even_in_derived_fields()
    {
        var analyzer = new CrashAnalyzer(Path.Combine(_root, "reports"));
        const string sensitive = @"C:\Users\Example\steam\76561198000000123\notes";
        var report = new CrashDiagnosisReport
        {
            ReportId = sensitive, CapturedUtc = DateTimeOffset.UtcNow, IsAbnormalExit = true,
            PrimaryCauseTitle = sensitive, PrimaryCauseExplanation = sensitive, SuggestedAction = sensitive,
            EnabledModNames = [sensitive], KeyErrorLines = [sensitive], ConsoleLogTail = [sensitive],
            FaultingModule = sensitive, FaultingExceptionCode = sensitive, LatestMdmpPath = sensitive,
            ConsoleLogPath = sensitive, PeakWorkingSetMb = double.NaN,
            SuspectMods = [new CrashSuspectMod { StableKey = sensitive, DisplayName = sensitive,
                Reason = sensitive, MatchedPaths = [sensitive] }],
        };
        var path = Path.Combine(_root, "share.zip");
        analyzer.ExportReportZip(report, path);
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(2, zip.Entries.Count);
        Assert.Null(zip.GetEntry("02-console-tail.log"));
        Assert.Null(zip.GetEntry("03-enabled-mods.txt"));
        var all = analyzer.FormatPlainTextSummary(report);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            all += reader.ReadToEnd();
        }
        Assert.Contains("脱敏", all);
        foreach (var token in new[] { "Example", "76561198000000123", "notes", "Users", "ConsoleLog", "StableKey" })
            Assert.DoesNotContain(token, all);
        Assert.Throws<IOException>(() => analyzer.ExportReportZip(report, _installation.AddonListPath));
    }

    [Theory]
    [InlineData("Host_Error: CEngineSoundServer::PrecacheSound: bad string")]
    [InlineData("Engine Error: invalid model")]
    public void Audit5_engine_errors_are_not_labelled_as_a_clean_exit(string message)
    {
        File.WriteAllText(Path.Combine(_installation.GameDataRoot, "console.log"), message);
        var analyzer = new CrashAnalyzer(Path.Combine(_root, "reports"));
        var r = analyzer.Analyze(_installation, null, 100, 200, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(25));
        Assert.True(r.IsAbnormalExit);
        Assert.Contains("引擎", r.PrimaryCauseTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("正常退出", r.PrimaryCauseExplanation, StringComparison.Ordinal);
        var diagnosis = CrashAnalyzer.DiagnoseRootCause(null, 0, 0, null, null, [message], [], null);
        Assert.Contains("引擎", diagnosis.Title, StringComparison.Ordinal);
    }
}
