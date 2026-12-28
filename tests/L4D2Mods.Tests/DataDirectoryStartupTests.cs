using L4D2Mods.Infrastructure.Persistence;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class DataDirectoryStartupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-data-");
    private string Portable => Path.Combine(_root.FullName, "portable_data");
    private string Local => Path.Combine(_root.FullName, "本地 数据");
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void First_run_honors_quoted_local_app_data_and_removes_the_probe()
    {
        var settings = new AppDataPaths.RootInputs(null, _root.FullName, $"\"{Local}\"");
        Assert.True(AppDataPaths.TryPrepareRoot(settings, out var root, out var issue), issue);
        Assert.Equal("localappdata", root.Mode);
        Assert.Equal(Path.Combine(Local, AppDataPaths.AppFolderName), root.RootDirectory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.RootDirectory));
    }

    [Fact]
    public void Override_takes_precedence_and_portable_stays_in_place_without_user_profile()
    {
        Directory.CreateDirectory(Portable);
        var original = Path.Combine(Portable, "profiles.json");
        File.WriteAllText(original, "keep");
        var settings = new AppDataPaths.RootInputs($"\"{Local}\"", _root.FullName, null);
        Assert.True(AppDataPaths.TryPrepareRoot(settings, out var root, out var issue), issue);
        Assert.Equal(Local, root.RootDirectory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Local));
        Assert.True(AppDataPaths.TryPrepareRoot(settings with { Override = null }, out root, out issue), issue);
        Assert.Equal(Portable, root.RootDirectory);
        Assert.Equal(original, Assert.Single(Directory.EnumerateFileSystemEntries(Portable)));
        Assert.Equal("keep", File.ReadAllText(original));
    }

    [Theory]
    [InlineData("portable")]
    [InlineData("env-override")]
    [InlineData("localappdata")]
    public void A_file_blocking_the_selected_data_root_is_retained_and_does_not_trigger_fallback(string mode)
    {
        var custom = mode == "env-override" ? Path.Combine(_root.FullName, "custom") : null;
        var occupied = custom ?? (mode == "portable" ? Portable : Path.Combine(Local, AppDataPaths.AppFolderName));
        Directory.CreateDirectory(Path.GetDirectoryName(occupied)!);
        File.WriteAllText(occupied, "keep");
        var settings = new AppDataPaths.RootInputs(custom, _root.FullName, Local);
        Assert.False(AppDataPaths.TryPrepareRoot(settings, out var selected, out var issue));
        Assert.Null(selected);
        Assert.Contains(occupied, issue);
        Assert.Contains("数据目录", issue);
        Assert.Contains("data folder", issue);
        Assert.Equal("keep", File.ReadAllText(occupied));
        if (mode != "localappdata") Assert.False(Directory.Exists(Local));
        if (mode != "portable") Assert.False(Directory.Exists(Portable));
    }

    [Theory]
    [InlineData(null, null, "LOCALAPPDATA")]
    [InlineData(null, "relative", "LOCALAPPDATA")]
    [InlineData("\"\"", null, "L4D2MODS_DATA_DIR")]
    [InlineData("\"missing-quote", null, "L4D2MODS_DATA_DIR")]
    public void Invalid_inputs_do_not_open_the_current_working_directory(string? custom, string? local, string variable)
    {
        var settings = new AppDataPaths.RootInputs(custom, _root.FullName, local);
        Assert.False(AppDataPaths.TryPrepareRoot(settings, out var root, out var message));
        Assert.Null(root);
        Assert.Contains(variable, message);
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }
}
