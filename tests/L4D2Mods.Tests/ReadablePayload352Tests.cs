using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class ReadablePayload352Tests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-text-");
    private readonly GameInstallation _game;
    private string FilePath => Path.Combine(_game.WorkshopAddonsRoot, "111.vpk");

    public ReadablePayload352Tests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName, IsUsable = true,
            InstallDirectoryName = "test", GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), ManifestValid = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        File.WriteAllText(_game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\111.vpk\" \"1\"\n}\n");
    }

    [Theory]
    [InlineData("请先看说明再安装这个包")]
    [InlineData("\uFEFFManual install only.\r\nRead the workshop page first.")]
    [InlineData("A plain note, not a download.")]
    public void Plain_text_has_no_loadable_resources_and_no_archive_exemption(string text)
    {
        File.WriteAllText(FilePath, text, new UTF8Encoding(false));
        var result = ArchiveHeaderSniffer.Sniff(FilePath);
        Assert.Equal(NonVpkContainerKind.PlainText, result.Kind);
        Assert.True(ArchiveHeaderSniffer.IsPlainText(result.ProblemText));
        Assert.False(result.IsNonVpkDistributionCandidate);
        Assert.False(ArchiveHeaderSniffer.TryParseNonVpkProblem(result.ProblemText, out _, out _));
        Assert.DoesNotContain("损坏", result.ProblemText, StringComparison.Ordinal);
        Assert.DoesNotContain(text, result.ProblemText, StringComparison.Ordinal);
        Assert.Equal(text, Encoding.UTF8.GetString(File.ReadAllBytes(FilePath)));
    }

    [Theory]
    [InlineData("<html>blocked</html>")]
    [InlineData(" HTTP/1.1 403 Forbidden")]
    [InlineData("{\"error\":\"denied\"}")]
    [InlineData("404 Not Found")]
    [InlineData("not a complete document\0")]
    public void Web_responses_and_binary_fragments_are_not_notices(string contents)
    {
        File.WriteAllText(FilePath, contents);
        Assert.NotEqual(NonVpkContainerKind.PlainText, ArchiveHeaderSniffer.Sniff(FilePath).Kind);
    }

    [Fact]
    public void Title352_only_the_stale_multiline_title_is_reindexed_and_read_only_queries_are_clean()
    {
        var token = TestContext.Current.CancellationToken;
        var metadata = "AddonInfo\r\n{\r\nAddonTitle \"Wide lamp\r\n    AddonVersion \"1.0\"\r\n}";
        VpkPatchWriter.WriteVpk1(FilePath, new Dictionary<string, byte[]> { ["addoninfo.txt"] = Encoding.UTF8.GetBytes(metadata) });
        VpkPatchWriter.WriteVpk1(Path.Combine(_game.WorkshopAddonsRoot, "222.vpk"),
            new Dictionary<string, byte[]> { ["addoninfo.txt"] = "AddonInfo { AddonTitle \"Normal\" }"u8.ToArray() });
        var original = File.ReadAllBytes(FilePath);
        var index = Path.Combine(_root.FullName, "titles.db");
        using var db = new IndexStore(index);
        db.Initialize();
        var id = db.EnsureInstallation(_game);
        var scanner = new IncrementalIndexer(db);
        scanner.Index(_game, cancellationToken: token);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={index};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE mods SET display_name=$old WHERE workshop_id='111'";
            command.Parameters.AddWithValue("$old", "Wide lamp\r\n    AddonVersion");
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Equal("Wide lamp", db.Query(id).Single(m => m.WorkshopId == "111").DisplayName);
        var migration = scanner.Index(_game, cancellationToken: token);
        Assert.Equal(1, migration.Updated);
        Assert.Equal(1, migration.Reused);
        Assert.Equal("Wide lamp", db.Query(id).Single(m => m.WorkshopId == "111").DisplayName);
        Assert.Equal(2, scanner.Index(_game, cancellationToken: token).Reused);
        Assert.Equal(original, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void Same_stat_unreadable_to_text_is_updated_on_verify_and_tiny_real_packages_are_valid()
    {
        var note = Encoding.UTF8.GetBytes("请先看说明再安装这个包");
        var body = Encoding.UTF8.GetBytes("<html>".PadRight(note.Length, 'x'));
        File.WriteAllBytes(FilePath, body);
        var time = File.GetLastWriteTimeUtc(FilePath);
        var token = TestContext.Current.CancellationToken;
        using var db = new IndexStore(Path.Combine(_root.FullName, "probe.db"));
        db.Initialize();
        var id = db.EnsureInstallation(_game);
        var scanner = new IncrementalIndexer(db);
        scanner.Index(_game, cancellationToken: token);
        Assert.False(ArchiveHeaderSniffer.IsPlainText(Assert.Single(db.Query(id)).Problem));
        File.WriteAllBytes(FilePath, note);
        File.SetLastWriteTimeUtc(FilePath, time);
        var changed = scanner.Index(_game, verifyDigests: true, cancellationToken: token);
        Assert.Equal(1, changed.Updated);
        var broken = Assert.Single(db.Query(id));
        Assert.True(ArchiveHeaderSniffer.IsPlainText(broken.Problem));
        Assert.Equal(1, scanner.Index(_game, cancellationToken: token).Reused);
        Assert.Equal(1, MemoryBudgetAnalyzer.Analyze([broken], null).BrokenOrPlaceholderCount);
        foreach (var enabled in new[] { false, true })
        {
            var check = MemoryBudgetAnalyzer.Analyze([broken with { Enabled = enabled }], null);
            Assert.Equal(MemoryRiskLevel.Healthy, check.RiskLevel);
            Assert.Equal(0, check.EnabledVpkCount);
            Assert.Equal(0, check.EnabledTotalBytes);
            Assert.Single(check.BrokenModKeys);
        }
        VpkPatchWriter.WriteVpk1(FilePath, new Dictionary<string, byte[]> { ["scripts/small.txt"] = "Hello"u8.ToArray() });
        scanner.Index(_game, cancellationToken: token);
        var valid = Assert.Single(db.Query(id));
        Assert.True(valid.TotalBytes < 1024);
        Assert.Equal(1, valid.EntryCount);
        Assert.Null(valid.Problem);
        var report = MemoryBudgetAnalyzer.Analyze([valid], null);
        Assert.Empty(report.BrokenModKeys);
        Assert.Equal(MemoryRiskLevel.Healthy, report.RiskLevel);
    }

    public void Dispose() => _root.Delete(true);
}
