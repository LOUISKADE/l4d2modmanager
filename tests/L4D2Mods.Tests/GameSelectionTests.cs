using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Environment;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class GameSelectionTests
{
    private static GameDetectionResult Detect(string target, string steamRoot) =>
        new GameProbe().Detect(target, false, TestContext.Current.CancellationToken, steamRoot,
            _ => AccountScope.Unknown("fixture"), () => GameRunState.NotRunning);

    [Fact]
    public void Explicit_invalid_target_never_redirects_to_another_steam_install()
    {
        var temp = Directory.CreateTempSubdirectory("l4d2-selection-");
        try
        {
            var steam = Path.Combine(temp.FullName, "Steam");
            Directory.CreateDirectory(Path.Combine(steam, "steamapps", "common", "Other", "left4dead2", "addons"));
            File.WriteAllText(Path.Combine(steam, "steamapps", "appmanifest_550.acf"),
                "\"AppState\" { \"appid\" \"550\" \"installdir\" \"Other\" }");
            var invalid = Detect(temp.FullName, steam);
            Assert.True(Assert.Single(invalid.Candidates).IsUsable);
            Assert.Null(invalid.Preferred);
            Directory.CreateDirectory(Path.Combine(temp.FullName, "addons"));
            Assert.Null(Detect(temp.FullName, steam).Preferred);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void Manual_data_folder_and_install_root_resolve_the_same_target_without_writing()
    {
        var root = Directory.CreateTempSubdirectory("l4d2-select-");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root.FullName, "left4dead2"));
            Directory.CreateDirectory(Path.Combine(data.FullName, "addons"));
            foreach (var folder in new[] { root.FullName, data.FullName })
            {
                var result = Detect(folder, root.FullName);
                Assert.Equal(data.FullName, result.Preferred?.GameDataRoot);
                Assert.Empty(data.GetFiles("*", SearchOption.AllDirectories));
            }
        }
        finally { root.Delete(true); }
    }
}
