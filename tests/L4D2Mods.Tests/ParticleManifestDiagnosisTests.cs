using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ParticleManifestDiagnosisTests
{
    [Fact]
    public void Manifest_notes_comments_and_nested_examples_are_not_file_declarations()
    {
        var report = Diagnose("""
            particles_manifest
            {
                "note" "particles/note.pcf"
                "description" "example file particles/words.pcf"
                "example" { "file" "particles/nested.pcf" }
                // file !particles/disabled.pcf
                "file" "particles/active.pcf" // file particles/disabled.pcf
            }
            """, """
            Particles: Missing 'particles/note.pcf'
            Particles: Missing 'particles/words.pcf'
            Particles: Missing 'particles/nested.pcf'
            Particles: Missing 'particles/disabled.pcf'
            """);
        Assert.Equal(4, report.KeyErrorLines.Count);
        Assert.Empty(report.SuspectMods);
    }

    [Fact]
    public void Manifest_counts_only_distinct_declared_paths_including_quoted_spaces_and_preload_flags()
    {
        var report = Diagnose("""
            particles_manifest
            {
                "file" "!particles/Fire Burst.pcf" // load at startup
                "FILE" "particles/fire burst.pcf"
                file !particles/sparks+02.pcf
                "file" "particles\Dust Cloud.pcf"
                "file" "*particles/Star Burst.pcf"
                "file" "particles/unreported.pcf"
            }
            """, """
            Particles: Missing 'particles/fire burst.pcf'
            Particles: Missing 'particles/fire burst.pcf'
            Particles: Missing "particles/Dust Cloud.pcf"
            Particles: Missing 'particles/star burst.pcf'
            Particles: Missing 'particles/sparks+02.pcf'
            Particles: Missing 'particles/not present.pcf'
            """);
        var match = Assert.Single(report.SuspectMods);
        var warning = Assert.Single(match.ResourceWarnings);
        Assert.Equal(ResourceWarningKind.MissingParticleFiles, warning.Kind);
        Assert.Equal("4", warning.Symbol);
        Assert.Equal("particles/particles_manifest.txt", Assert.Single(match.MatchedPaths));
    }

    private static CrashDiagnosisReport Diagnose(string manifest, string log)
    {
        var root = Directory.CreateTempSubdirectory("safehouse-manifest-");
        try
        {
            var game = new GameInstallation
            {
                SteamLibraryRoot = root.FullName, InstallRoot = root.FullName, GameDataRoot = Path.Combine(root.FullName, "left4dead2"),
                InstallDirectoryName = "fixture", ManifestValid = true, IsUsable = true,
            };
            Directory.CreateDirectory(game.WorkshopAddonsRoot);
            File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\999999.vpk\" \"1\"\n}\n");
            VpkPatchWriter.WriteVpk1(Path.Combine(game.WorkshopAddonsRoot, "999999.vpk"), new Dictionary<string, byte[]>
            {
                ["particles/particles_manifest.txt"] = Encoding.UTF8.GetBytes(manifest),
            });
            File.WriteAllText(Path.Combine(game.GameDataRoot, "console.log"), log);
            return new CrashAnalyzer(root.FullName).Analyze(game, 0, 100, 200,
                DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(5));
        }
        finally { root.Delete(recursive: true); }
    }
}
