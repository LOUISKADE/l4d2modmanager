using L4D2Mods.Infrastructure.Environment;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class GameSelectionTests
{
    [Fact]
    public void Explicit_invalid_target_never_redirects_to_another_steam_install()
    {
        var temp = Directory.CreateTempSubdirectory("l4d2-selection-");
        try
        {
            var invalid = new GameProbe().Detect(temp.FullName, false, TestContext.Current.CancellationToken);
            Assert.Null(invalid.Preferred);
            Directory.CreateDirectory(Path.Combine(temp.FullName, "addons"));
            Assert.Null(new GameProbe().Detect(temp.FullName, false, TestContext.Current.CancellationToken).Preferred);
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
                var result = new GameProbe().Detect(folder, false, TestContext.Current.CancellationToken);
                Assert.Equal(data.FullName, result.Preferred?.GameDataRoot);
                Assert.Empty(data.GetFiles("*", SearchOption.AllDirectories));
            }
        }
        finally { root.Delete(true); }
    }
}
