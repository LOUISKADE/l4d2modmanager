using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class SteamLocatorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("steam-locator-");
    private readonly SteamLocator _locator = new();

    public void Dispose() => _root.Delete(recursive: true);

    private string WriteSteamFile(string name, string content)
    {
        var steam = _root.CreateSubdirectory("主库 Steam").FullName;
        var apps = Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        File.WriteAllText(Path.Combine(apps.FullName, name), content);
        return steam;
    }

    [Fact]
    public void Legacy_vdf_includes_the_implicit_main_library_and_only_numeric_library_entries()
    {
        var second = _root.CreateSubdirectory("另一块盘").FullName;
        var ignored = _root.CreateSubdirectory("非库").FullName;
        var steam = WriteSteamFile("libraryfolders.vdf", $$"""
            "LibraryFolders"
            {
                "TimeNextStatsReport" "1234"
                "metadata" "{{ignored.Replace('\\', '/')}}"
                "1" "{{second.Replace(@"\", @"\\")}}"
                "2" "."
            }
            """);

        var libraries = _locator.FindLibraries(steam);
        Assert.Equal(2, libraries.Count);
        Assert.Contains(second, libraries);
        Assert.Contains(steam, libraries);
    }

    [Fact]
    public void Relative_steam_roots_cannot_be_resolved_against_the_current_working_directory()
    {
        Assert.Empty(_locator.FindLibraries("."));
        Assert.Null(_locator.ReadManifest("."));
    }

    [Fact]
    public void Modern_vdf_preserves_order_and_deduplicates_aliases_after_normalization()
    {
        var second = _root.CreateSubdirectory("Steam Games").FullName;
        var steam = WriteSteamFile("libraryfolders.vdf", $$"""
            "libraryfolders"
            {
                "0" { "path" "{{second.Replace('\\', '/')}}/" }
                "1" { "path" "{{second.Replace('\\', '/')}}/." }
                "2" { "path" "{{_root.FullName.Replace('\\', '/')}}/主库 Steam" }
            }
            """);

        Assert.Equal([second, steam], _locator.FindLibraries(steam));
    }

    [Theory]
    [InlineData("550", "")]
    [InlineData("550", ".")]
    [InlineData("550", "..")]
    [InlineData("550", "../OtherGame")]
    [InlineData("550", "Other/Game")]
    [InlineData("550", "C:/OtherGame")]
    [InlineData("550", "C:OtherGame")]
    [InlineData("550", "OtherGame.")]
    [InlineData("550", "OtherGame ")]
    [InlineData("777", "Left 4 Dead 2")]
    [InlineData(null, "Left 4 Dead 2")]
    public void Invalid_manifest_cannot_nominate_an_automatic_target(string? id, string directory)
    {
        var appId = id is null ? "" : $"\"appid\" \"{id}\"";
        var steam = WriteSteamFile("appmanifest_550.acf",
            $"\"AppState\" {{ {appId} \"installdir\" \"{directory}\" }}");
        Assert.Null(_locator.ReadManifest(steam));
        Assert.NotEmpty(_locator.Diagnostics);
    }

    [Fact]
    public void Valid_manifest_keeps_unicode_spaces_and_build_info()
    {
        var steam = WriteSteamFile("appmanifest_550.acf", """
            "AppState" { "appid" "550" "installdir" "求生之路 2" "buildid" "123" }
            """);
        Assert.True(_locator.ReadManifest(steam) is { InstallDir: "求生之路 2", BuildId: "123" });
    }
}
