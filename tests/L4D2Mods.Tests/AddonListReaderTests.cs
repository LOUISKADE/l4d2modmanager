using System.Text;
using L4D2Mods.Infrastructure.Configuration;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class AddonListReaderTests
{
    private static string WriteTemp(string content, Encoding? encoding = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void Parses_real_l4d2_shape_with_backslash_keys()
    {
        const string content = """
            "AddonList"
            {
            	"workshop\3254847741.vpk"		"0"
            	"workshop\3442050033.vpk"		"1"
            	"mymap.vpk"		"1"
            }
            """;

        var path = WriteTemp(content);
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.True(doc.Exists);
            Assert.Equal(3, doc.Entries.Count);
            Assert.Null(doc.Problem);

            var first = doc.Entries[0];
            Assert.Equal(@"workshop\3254847741.vpk", first.Key);
            Assert.Equal("workshop/3254847741.vpk", first.NormalizedKey);
            Assert.False(first.Enabled);
            Assert.Equal(3, first.LineNumber);

            Assert.True(doc.Find(@"workshop\3442050033.vpk")?.Enabled);
            Assert.True(doc.Find("MYMAP.VPK")?.Enabled);
            Assert.Null(doc.Find(@"workshop\999.vpk"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Detects_duplicate_keys_without_dropping_entries()
    {
        const string content = """
            "AddonList"
            {
            	"same.vpk" "1"
            	"same.vpk" "0"
            }
            """;

        var path = WriteTemp(content);
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.Equal(2, doc.Entries.Count);
            Assert.NotNull(doc.Problem);
            Assert.Contains("重复键", doc.Problem);
            // 索引保留首条（先到先得），歧义由 Problem 提示，不静默覆盖
            Assert.True(doc.Find("same.vpk")?.Enabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_file_reports_not_exists_and_empty_state()
    {
        var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-missing-{Guid.NewGuid():N}.txt");

        var doc = new AddonListReader().Read(path);

        Assert.False(doc.Exists);
        Assert.Empty(doc.Entries);
        Assert.Equal("none", doc.EncodingName);
        Assert.Empty(doc.RawBytes);
    }

    [Fact]
    public void Preserves_raw_bytes_and_sha256_for_write_back_baseline()
    {
        const string content = "\"AddonList\"\r\n{\r\n\t\"a.vpk\"\t\t\"1\"\r\n}\r\n";
        var path = WriteTemp(content);
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.Equal(Encoding.UTF8.GetBytes(content), doc.RawBytes);
            Assert.Equal(64, doc.Sha256.Length);
            Assert.Equal("CRLF", doc.NewlineStyle);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Handles_bom_and_reports_encoding()
    {
        const string content = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n}\n";
        var path = WriteTemp(content, new UTF8Encoding(true));
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.Equal("utf-8-bom", doc.EncodingName);
            Assert.Single(doc.Entries);
            Assert.Equal("a.vpk", doc.Entries[0].Key);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Ignores_comments_and_foreign_lines()
    {
        const string content = """
            "AddonList"
            {
            	// 这行是注释
            	"a.vpk"		"1"
            	some_junk_line
            	"b.vpk"		"0"  // 行尾注释
            }
            """;

        var path = WriteTemp(content);
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.Equal(2, doc.Entries.Count);
            Assert.Equal(new[] { "a.vpk", "b.vpk" }, doc.Entries.Select(x => x.Key).ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Truncated_line_is_marked_as_problem_not_silently_ignored()
    {
        const string content = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n\t\"b.vpk\"\t\t\"1\n}\n";
        var path = WriteTemp(content);
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.NotNull(doc.Problem);
            Assert.Contains("未闭合", doc.Problem);
            Assert.Single(doc.Entries);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Non_utf8_file_is_flagged_instead_of_silently_replacing_bytes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-gbk-{Guid.NewGuid():N}.txt");
        var prefix = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// ");
        var gbkComment = new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }; // “中文”的 GBK 字节
        var suffix = Encoding.ASCII.GetBytes("\n\t\"a.vpk\"\t\t\"1\"\n}\n");
        File.WriteAllBytes(path, prefix.Concat(gbkComment).Concat(suffix).ToArray());
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.NotNull(doc.Problem);
            Assert.Contains("UTF-8", doc.Problem);
            Assert.Equal("unknown", doc.EncodingName);
            Assert.Single(doc.Entries);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Utf8_bom_with_invalid_utf8_or_gbk_bytes_is_flagged_instead_of_silently_replacing_with_fffd()
    {
        var utf8Bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var gbkBytes = new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }; // “中文”的 GBK 字节

        // 1) UTF-8 BOM + 注释使用 GBK
        var gbkCommentBytes = utf8Bom
            .Concat(Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// "))
            .Concat(gbkBytes)
            .Concat(Encoding.ASCII.GetBytes("\n\t\"a.vpk\"\t\t\"1\"\n}\n"))
            .ToArray();

        // 2) UTF-8 BOM + 正文包含非法字节（0xFF / 0xFE 孤立字节）
        var invalidBodyBytes = utf8Bom
            .Concat(Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t\"bad_"))
            .Concat(new byte[] { 0xFF, 0xFE })
            .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\n}\n"))
            .ToArray();

        foreach (var raw in new[] { gbkCommentBytes, invalidBodyBytes })
        {
            var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-bom-bad-{Guid.NewGuid():N}.txt");
            File.WriteAllBytes(path, raw);
            try
            {
                var doc = new AddonListReader().Read(path);

                Assert.NotNull(doc.Problem);
                Assert.Contains("UTF-8 BOM", doc.Problem);
                Assert.Equal("unknown", doc.EncodingName);
                Assert.DoesNotContain('\uFFFD', doc.Text);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Utf16_bom_rejects_truncated_odd_length_and_lone_surrogates_but_accepts_valid_chinese()
    {
        // 合法 UTF-16LE / UTF-16BE 中文文件名均正常解码
        const string validChinese = "\"AddonList\"\n{\n\t\"中文地图.vpk\"\t\t\"1\"\n}\n";
        foreach (var (enc, expectedName) in new (Encoding, string)[]
        {
            (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true), "utf-16le"),
            (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true), "utf-16be"),
        })
        {
            var path = WriteTemp(validChinese, enc);
            try
            {
                var doc = new AddonListReader().Read(path);
                Assert.Null(doc.Problem);
                Assert.Equal(expectedName, doc.EncodingName);
                Assert.Equal("中文地图.vpk", Assert.Single(doc.Entries).Key);
            }
            finally
            {
                File.Delete(path);
            }
        }

        // UTF-16LE 奇数字节截断 & 孤立高代理项（0xD800）均判为 unknown 并拒写
        var truncatedLe = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes(validChinese))
            .Concat(new byte[] { 0x41 })
            .ToArray();
        var loneSurrogateLe = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("\"AddonList\"\n{\n\t\""))
            .Concat(new byte[] { 0x00, 0xD8 }) // U+D800 high surrogate without low surrogate (LE)
            .Concat(Encoding.Unicode.GetBytes(".vpk\"\t\t\"1\"\n}\n"))
            .ToArray();
        var loneSurrogateBe = Encoding.BigEndianUnicode.GetPreamble()
            .Concat(Encoding.BigEndianUnicode.GetBytes("\"AddonList\"\n{\n\t\""))
            .Concat(new byte[] { 0xD8, 0x00 }) // U+D800 high surrogate without low surrogate (BE)
            .Concat(Encoding.BigEndianUnicode.GetBytes(".vpk\"\t\t\"1\"\n}\n"))
            .ToArray();

        foreach (var raw in new[] { truncatedLe, loneSurrogateLe, loneSurrogateBe })
        {
            var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-u16-bad-{Guid.NewGuid():N}.txt");
            File.WriteAllBytes(path, raw);
            try
            {
                var doc = new AddonListReader().Read(path);
                Assert.NotNull(doc.Problem);
                Assert.Contains("UTF-16", doc.Problem);
                Assert.Equal("unknown", doc.EncodingName);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Utf32_bom_is_flagged_as_unsupported_instead_of_misread_as_utf16le()
    {
        var utf32Le = new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x22, 0x00, 0x00, 0x00 };
        var utf32Be = new byte[] { 0x00, 0x00, 0xFE, 0xFF, 0x00, 0x00, 0x00, 0x22 };

        foreach (var raw in new[] { utf32Le, utf32Be })
        {
            var path = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-u32-{Guid.NewGuid():N}.txt");
            File.WriteAllBytes(path, raw);
            try
            {
                var doc = new AddonListReader().Read(path);
                Assert.NotNull(doc.Problem);
                Assert.Contains("UTF-32", doc.Problem);
                Assert.Equal("unknown", doc.EncodingName);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
