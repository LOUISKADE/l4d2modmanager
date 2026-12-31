using System.Text;
using L4D2Mods.Core.Mods;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 用 ValvePak 现场生成微型 VPK 作为可再分发的测试样本（tests/Fixtures 不提交二进制）。
/// </summary>
public sealed class VpkReaderTests
{
    private static string CreateVpk(string fileName, params (string Path, string Content)[] entries)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"l4d2mods-vpk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var fullPath = Path.Combine(dir, fileName);

        using var package = new Package();
        foreach (var (path, content) in entries)
        {
            package.AddFile(path, Encoding.UTF8.GetBytes(content), multiChunk: false);
        }

        package.Write(fullPath, repack: false);
        return fullPath;
    }

    [Fact]
    public void Reads_entries_and_extracts_addon_title()
    {
        var path = CreateVpk(
            "sample.vpk",
            ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"示例标题\"\n}\n"),
            ("materials/vgui/icon.vmt", "\"UnlitGeneric\"{ }"),
            ("sound/bell.wav", "x"));

        try
        {
            var summary = new ValvePakVpkReader().Read(path, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(summary.Succeeded, summary.Error);
            Assert.Equal(3, summary.EntryCount);
            Assert.Equal("示例标题", summary.AddonTitle);
            Assert.False(summary.HasMissions);
            Assert.True(summary.TopLevelCounts.ContainsKey("materials"));
            Assert.True(summary.TopLevelCounts.ContainsKey("sound"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("materials/foo/")]
    [InlineData(@"materials\foo\")]
    [InlineData("  ")]
    [InlineData(@"\Materials\OK.vmt")]
    public void Both_writers_reject_empty_or_duplicate_names_before_reading_payloads(string invalid)
    {
        var path = CreateVpk("existing.vpk", ("hello.txt", "old"));
        try
        {
            var old = File.ReadAllBytes(path);
            var files = new Dictionary<string, byte[]> { ["materials/ok.vmt"] = [1], [invalid] = [2] };
            Assert.Throws<InvalidDataException>(() => VpkPatchWriter.WriteVpk1(path, files));
            var sources = files.Keys.Select(name => new VpkStreamingSource
            {
                EntryPath = name, Length = 1, OpenRead = () => throw new InvalidOperationException(),
            }).ToList();
            Assert.Throws<InvalidDataException>(() => VpkPatchWriter.WriteVpk1Streaming(path, sources, TestContext.Current.CancellationToken));
            Assert.Equal(old, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Streaming_crc_failure_preserves_prior_output_then_retry_reads_each_entry_once()
    {
        var path = CreateVpk("test.vpk", ("hello.txt", "old"));
        try
        {
            var old = File.ReadAllBytes(path);
            var opens = 0;
            Stream Open() { opens++; return new MemoryStream("123456789"u8.ToArray()); }
            var bad = new VpkStreamingSource { EntryPath = "materials/a.vmt", Length = 9, KnownCrc32 = 0, OpenRead = Open };
            var token = TestContext.Current.CancellationToken;
            Assert.Throws<InvalidDataException>(() => VpkPatchWriter.WriteVpk1Streaming(path, [bad], token));
            Assert.Equal(old, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

            var good = bad with { KnownCrc32 = 0xCBF43926 };
            VpkPatchWriter.WriteVpk1Streaming(path, [good, bad with { EntryPath = "second.txt", KnownCrc32 = null }], token);
            Assert.Equal(3, opens);
            var summary = new ValvePakVpkReader().Read(path, cancellationToken: token);
            Assert.True(summary.Succeeded, summary.Error);
            Assert.Equal(2, summary.EntryCount);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Oversized_optional_metadata_is_skipped_without_rejecting_the_vpk()
    {
        var path = CreateVpk("oversized.vpk", ("addoninfo.txt", new string('x', 1024 * 1024 + 1)),
            ("materials/sample.vmt", "fixture"));
        try
        {
            var summary = new ValvePakVpkReader().Read(path, TestContext.Current.CancellationToken);
            Assert.True(summary.Succeeded, summary.Error);
            Assert.Null(summary.AddonInfoRaw);
            Assert.Equal(2, summary.EntryCount);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    [Fact]
    public void Detects_missions_directory_as_map_hint()
    {
        var path = CreateVpk(
            "campaign.vpk",
            ("missions/deadcenter.txt", "\"map\"\t\"c1m1\"\n"),
            ("addoninfo.txt", "\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"Map\"\n}\n"));

        try
        {
            var summary = new ValvePakVpkReader().Read(path, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(summary.Succeeded, summary.Error);
            Assert.True(summary.HasMissions);
            Assert.Equal("Map", summary.AddonTitle);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Non_vpk_file_reports_error_without_throwing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"l4d2mods-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "2751142098.vpk");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("为什么要有大小才能上传"));

        try
        {
            var summary = new ValvePakVpkReader().Read(path, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(summary.Succeeded);
            Assert.NotNull(summary.Error);
            Assert.Equal(0, summary.EntryCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_reports_error()
    {
        var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-nothere-{Guid.NewGuid():N}.vpk");

        var summary = new ValvePakVpkReader().Read(path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(summary.Succeeded);
        Assert.Contains("不存在", summary.Error);
    }

    [Theory]
    [InlineData("\"AddonInfo\"\n{\n\t\"addonTitle\"\t\"KV 正常\"\n}\n", "KV 正常")]
    [InlineData("garbage\n\"addonTitle\" \"正则兜底\"\n", "正则兜底")]
    [InlineData("AddonInfo\r\n{\r\n AddonTitle \"Light (local)\r\n    AddonVersion \"1.0\"\r\n}", "Light (local)")]
    [InlineData("garbage\nAddonTitle \"Light\n AddonAuthor \"Author\"", "Light")]
    [InlineData("garbage\n// AddonTitle \"ignore\"\nAddonTitle \"灯光\"", "灯光")]
    [InlineData("AddonInfo { AddonTitle \"Lamp AddonVersion\" }", "Lamp AddonVersion")]
    [InlineData("AddonInfo { AddonTitle \"broken last line", "broken last line")]
    [InlineData("no title here", null)]
    public void Addon_title_parsing_falls_back_to_regex(string raw, string? expected)
    {
        Assert.Equal(expected, ValvePakVpkReader.ParseAddonTitle(raw));
    }

    [Fact]
    public void Chunked_digest_matches_existing_index_format_across_unicode_and_long_paths()
    {
        var entries = Enumerable.Range(0, 500)
            .Select(i => (Path: $"Materials/音效🎵{i}.VMT", Crc: (uint)i, Length: uint.MaxValue, PreloadHash: i % 2 == 0 ? null : "ABC"))
            .ToList();
        entries.Add(("Z" + new string('音', 9000), 0u, 0u, null));
        var expected = new StringBuilder();
        foreach (var item in entries.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            var path = item.Path.ToLowerInvariant();
            expected.Append(path.Length).Append(':').Append(path).Append('|')
                .Append(item.Crc.ToString("X8")).Append('|').Append(item.Length.ToString("D12"))
                .Append('|').Append(item.PreloadHash ?? "-").Append('\n');
        }

        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(expected.ToString()));
        Assert.Equal(Convert.ToHexString(digest), ValvePakVpkReader.ComputeDirectoryDigest(entries, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Preload_and_archive_span_are_checked_before_any_allocation_or_metadata_limit()
    {
        var entry = new PackageEntry { FileName = "item", DirectoryName = "test", TypeName = "vmt", Length = 0xFFFFFF00u, SmallData = new byte[0x200] };
        Assert.Throws<InvalidDataException>(() => ValvePakVpkReader.CheckedEntryLength(entry));
        Assert.Equal(65537u, ValvePakVpkReader.CheckedEntryLength(new PackageEntry { FileName = "item", DirectoryName = "test", TypeName = "vmt", Length = 65536, SmallData = [0] }));
    }
}
