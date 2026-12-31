using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Scanning;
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
            // 修复前的只读展示与修复预览保留末条，仍需显式确认才能写入。
            Assert.False(doc.Find("same.vpk")?.Enabled);
            var plan = AddonListRepairService.InspectRepair(doc);
            Assert.True(plan.CanAutoRepair);
            var fixedList = AddonListReader.Parse(path, plan.RepairedBytes);
            Assert.True(plan.MatchesRepaired(fixedList));
            Assert.Equal(doc.Find("same.vpk")!.Enabled, Assert.Single(fixedList.Entries).Enabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Oversized_list_is_refused_before_allocating_or_repairing_then_can_be_read_again()
    {
        var path = WriteTemp("");
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(AddonListReader.MaxFileBytes + 1);
            var reader = new AddonListReader();
            var doc = reader.Read(path);
            Assert.Contains("8 MiB", doc.Problem);
            Assert.Empty(doc.RawBytes);
            Assert.False(AddonListRepairService.InspectRepair(doc).CanAutoRepair);

            File.WriteAllText(path, "\"AddonList\" {}");
            Assert.Null(reader.Read(path).Problem);
        }
        finally { File.Delete(path); }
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
    public void Gbk_file_without_bom_decodes_losslessly_and_corrupt_bytes_stay_unknown()
    {
        var root = Directory.CreateTempSubdirectory("addonlist-gbk-");
        Directory.CreateDirectory(Path.Combine(root.FullName, "addons"));
        File.WriteAllBytes(Path.Combine(root.FullName, "addons", "武器.vpk"), []);
        var path = Path.Combine(root.FullName, "addonlist.txt");
        var prefix = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// ");
        var gbkComment = new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }; // “中文”的 GBK 字节
        var mid = Encoding.ASCII.GetBytes("\n\t\"");
        var gbkName = new byte[] { 0xCE, 0xE4, 0xC6, 0xF7 }; // “武器”的 GBK 字节
        var suffix = Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\n}\n");
        File.WriteAllBytes(path, prefix.Concat(gbkComment).Concat(mid).Concat(gbkName).Concat(suffix).ToArray());
        try
        {
            var doc = new AddonListReader().Read(path);

            Assert.Null(doc.Problem);
            Assert.Equal("ansi-936", doc.EncodingName);
            var entry = Assert.Single(doc.Entries);
            Assert.Equal("武器.vpk", entry.Key);
            Assert.True(entry.Enabled);
        }
        finally
        {
            root.Delete(recursive: true);
        }

        // Corrupt / truncated GBK lead byte must still be rejected as unknown.
        var badPath = Path.Combine(Path.GetTempPath(), $"l4d2mods-addonlist-bad-{Guid.NewGuid():N}.txt");
        var badBytes = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t\"a_")
            .Concat(new byte[] { 0x81, 0xFF, 0xFE })
            .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\n}\n"))
            .ToArray();
        File.WriteAllBytes(badPath, badBytes);
        try
        {
            var doc = new AddonListReader().Read(badPath);
            Assert.NotNull(doc.Problem);
            Assert.Equal("unknown", doc.EncodingName);
        }
        finally
        {
            File.Delete(badPath);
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

    [Theory]
    [InlineData(936)]
    [InlineData(932)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void Missing_history_does_not_veto_the_only_matching_utf8_filename(int codePage)
    {
        const string text = "\"AddonList\"\n{\n\"本地地图.vpk\" \"1\"\n\"旧图已删.vpk\" \"0\"\n}\n";
        var doc = AddonListReader.Parse("fixture", Encoding.UTF8.GetBytes(text), ["本地地图.vpk"], (uint)codePage);
        Assert.Null(doc.Problem);
        Assert.Equal("utf-8", doc.EncodingName);
        Assert.False(doc.Find("旧图已删.vpk")!.Enabled);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["本地地图.vpk"] = false });
        Assert.True(edit.Changed);
        Assert.Equal(Encoding.UTF8.GetBytes(text.Replace("\"1\"", "\"0\"")), edit.Bytes);
    }

    [Fact]
    public void Missing_legacy_entry_is_neutral_but_conflicting_matches_are_not_a_majority_vote()
    {
        var raw = "\"AddonList\"\n{\n\""u8.ToArray()
            .Concat(Convert.FromHexString("CEE4C6F7")).Concat(".vpk\" \"1\"\n\""u8.ToArray())
            .Concat(Convert.FromHexString("CEE4C6F7")).Concat("2.vpk\" \"1\"\n\""u8.ToArray())
            .Concat(Convert.FromHexString("CEE4C6F7")).Concat("3.vpk\" \"0\"\n}\n"u8.ToArray()).ToArray();
        var valid = AddonListReader.Parse("fixture", raw, ["武器.vpk", "武器2.vpk"], 1252);
        Assert.Equal("ansi-936", valid.EncodingName);
        Assert.Null(valid.Problem);
        Assert.False(valid.Find("武器3.vpk")!.Enabled);
        var conflicting = AddonListReader.Parse("fixture", raw, ["武器.vpk", "武器2.vpk", "ÎäÆ÷3.vpk"], 1252);
        Assert.NotNull(conflicting.Problem);
        Assert.Equal("unknown", conflicting.EncodingName);
    }

    [Fact]
    public void Installed_western_key_does_not_hide_a_mixed_gbk_key_but_allows_missing_western_history()
    {
        var raw = "\"AddonList\"\n{\n\"caf"u8.ToArray().Append((byte)0xE9)
            .Concat(".vpk\" \"1\"\n\""u8.ToArray()).Concat(Convert.FromHexString("CEE4C6F7"))
            .Concat(".vpk\" \"0\"\n}\n"u8.ToArray()).ToArray();
        var mixed = AddonListReader.Parse("fixture", raw, ["café.vpk", "武器.vpk"], 1252);
        Assert.NotNull(mixed.Problem);
        Assert.Empty(mixed.Entries);

        var historical = AddonListReader.Parse("fixture", raw, ["café.vpk"], 1252);
        Assert.Null(historical.Problem);
        Assert.Equal("ansi-1252", historical.EncodingName);
        Assert.True(historical.Find("café.vpk")!.Enabled);
    }

    [Fact]
    public void A_mixed_encoding_comment_cannot_silently_authorize_mojibake_even_with_an_ascii_match()
    {
        var raw = "\"AddonList\"\n{\n\"a.vpk\" \"1\"\n\""u8.ToArray()
            .Concat(Convert.FromHexString("CEE4C6F7")).Concat(".vpk\" \"1\"\n// "u8.ToArray())
            .Append((byte)0xE9).Concat("\n}\n"u8.ToArray()).ToArray();
        var doc = AddonListReader.Parse("fixture", raw, ["武器.vpk", "a.vpk"], 1252);
        Assert.NotNull(doc.Problem);
        Assert.Empty(doc.Entries);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = false });
        Assert.False(edit.Changed);
        Assert.Equal(raw, edit.Bytes);
        Assert.False(AddonListRepairService.InspectRepair(doc).CanAutoRepair);
    }

    [Theory]
    [InlineData(936)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void Utf8_comments_do_not_prevent_adding_a_new_utf8_key(int codePage)
    {
        const string text = "\"AddonList\"\n{\n// 中文注释\n\"a.vpk\" \"0\"\n}\n";
        var doc = AddonListReader.Parse("fixture", Encoding.UTF8.GetBytes(text), ["a.vpk"], (uint)codePage);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["新地图.vpk"] = true });
        Assert.True(edit.Changed);
        Assert.Empty(edit.Warnings);
        Assert.Contains("// 中文注释", edit.Text);
        Assert.Equal(Encoding.UTF8.GetBytes(edit.Text), edit.Bytes);
        var reloaded = AddonListReader.Parse("fixture", edit.Bytes, ["a.vpk", "新地图.vpk"], (uint)codePage);
        Assert.Null(reloaded.Problem);
        Assert.True(reloaded.Find("新地图.vpk")!.Enabled);
    }

    [Fact]
    public void Gbk_and_gb18030_round_trip_including_supplementary_characters()
    {
        foreach (string name in new[] { "武器", "武器𠀀" })
        {
            Assert.True(NativeAnsiCodec.TryEncodeStrict(name, 54936, out var encoded));
            Assert.True(NativeAnsiCodec.TryDecodeStrict(encoded, 54936, out var decoded));
            Assert.Equal(name, decoded);
            Assert.Contains(NativeAnsiCodec.DecodeCandidates(encoded, 54936), c => c.Name == "ansi-54936" && c.Text == name);
        }
        Assert.False(NativeAnsiCodec.TryEncodeStrict("\uD800", 54936, out _));
    }

    [Theory]
    [InlineData(936)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void A_deleted_utf8_name_cannot_disable_unrelated_workshop_edits(int codePage)
    {
        string[] names = ["武器", "地图", "人物", "音效", "皮肤", "模型", "语音", "贴图", "汉化", "特效",
            "我的模组", "汉化补丁", "人物模型", "地图合集", "武器皮肤", "近战武器", "高清材质", "café",
            "über", "résumé", "мод", "中文1", "特感音效", "医疗包", "手电筒", "生还者", "日本語",
            "한국어", "幸存者", "自定义"];
        foreach (var name in names)
        {
            var text = $"\"AddonList\"\r\n{{\n\"workshop\\100.vpk\" \"1\"\r\n\"{name}.vpk\" \"0\"\n}}\n";
            var raw = Encoding.UTF8.GetBytes(text);
            AddonListDocument Read(byte[] bytes) =>
                AddonListReader.Parse("fixture", bytes, ["workshop/100.vpk"], (uint)codePage);
            var doc = Read(raw);
            Assert.Null(doc.Problem);
            Assert.Equal("utf-8", doc.EncodingName);
            Assert.False(doc.Find($"{name}.vpk")!.Enabled);
            Assert.True(doc.Find("workshop/100.vpk")!.Enabled);
            var editor = new AddonListEditor();
            var edit = editor.Compute(doc, new Dictionary<string, bool> { ["workshop/100.vpk"] = false });
            Assert.True(edit.Changed);
            Assert.Equal(Encoding.UTF8.GetBytes(text.Replace("\"1\"", "\"0\"")), edit.Bytes);
            var restore = editor.Compute(Read(edit.Bytes), new Dictionary<string, bool> { ["workshop/100.vpk"] = true });
            Assert.Equal(raw, restore.Bytes);
        }
    }

    [Theory]
    [InlineData(936)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void Ambiguous_history_is_not_authority_to_change_a_name_or_reorder(int codePage)
    {
        var raw = "\"AddonList\"\n{\n\"С.vpk\" \"0\"\n\"keep.vpk\" \"1\"\n}\n"u8.ToArray();
        AddonListDocument Read(params string[] names) => AddonListReader.Parse("fixture", raw, names, (uint)codePage);
        var history = Read();
        Assert.Null(history.Problem);
        Assert.True(history.UnconfirmedNames);
        Assert.False(history.HasSameSemantics(Read("С.vpk")));
        var editor = new AddonListEditor();
        foreach (var key in new[] { "小.vpk", "С.vpk", "新增.vpk" })
        {
            var edit = editor.Compute(history, new Dictionary<string, bool> { ["keep.vpk"] = false, [key] = true });
            Assert.False(edit.Changed);
            Assert.Equal(raw, edit.Bytes);
            Assert.Contains("BOM", Assert.Single(edit.Warnings));
        }
        Assert.False(editor.ComputeReorder(history, ["keep.vpk"]).Changed);
        Assert.NotNull(Read("小.vpk", "С.vpk").Problem);
        Assert.True(editor.Compute(Read("小.vpk"), new Dictionary<string, bool> { ["小.vpk"] = true }).Changed);
    }

    [Fact]
    public void Workshop_and_split_member_names_share_the_same_evidence_for_scan_and_standalone_reads()
    {
        var root = Directory.CreateTempSubdirectory("addonlist-inventory-");
        try
        {
            var game = new GameInstallation
            {
                InstallRoot = root.FullName, SteamLibraryRoot = root.FullName,
                GameDataRoot = root.CreateSubdirectory("left4dead2").FullName, InstallDirectoryName = "fixture",
            };
            Directory.CreateDirectory(game.WorkshopAddonsRoot);
            File.WriteAllBytes(Path.Combine(game.WorkshopAddonsRoot, "中文.vpk"), []);
            File.WriteAllBytes(Path.Combine(game.AddonsRoot, "地图_dir.vpk"), []);
            File.WriteAllBytes(Path.Combine(game.AddonsRoot, "地图_000.vpk"), []);
            Directory.CreateDirectory(Path.Combine(game.AddonsRoot, "武器"));
            Directory.CreateDirectory(Path.Combine(game.WorkshopAddonsRoot, "小"));
            var discovery = new ModScanner().DiscoverDetailed(game);
            var inventory = LibraryScanCoordinator.PhysicalKeys(discovery).ToArray();
            Assert.Contains("地图_000.vpk", inventory);
            Assert.Contains("地图_dir.vpk", inventory);
            Assert.Contains("workshop/中文.vpk", inventory);
            var reader = new AddonListReader();
            foreach (var key in new[] { @"workshop\中文.vpk", "地图_000.vpk", "武器", @"workshop\小" })
            {
                File.WriteAllText(game.AddonListPath, $"\"AddonList\"\n{{\n\"{key}\" \"1\"\n}}\n");
                var scan = reader.Read(game.AddonListPath, inventory);
                var live = reader.Read(game.AddonListPath);
                Assert.Null(scan.Problem);
                Assert.True(scan.HasSameSemantics(live));
                Assert.Equal("utf-8", scan.EncodingName);
                Assert.True(live.Find(key)!.Enabled);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Revalidation_detects_changed_meaning_even_for_the_same_bytes_and_unchanged_other_rows()
    {
        var raw = "\"AddonList\"\n{\n\""u8.ToArray().Concat(Convert.FromHexString("D0A1"))
            .Concat(".vpk\" \"1\"\n\"other.vpk\" \"0\"\n}\n"u8.ToArray()).ToArray();
        var first = AddonListReader.Parse("fixture", raw, ["小.vpk"], 936);
        var next = AddonListReader.Parse("fixture", raw, ["С.vpk"], 936);
        Assert.Equal(first.Sha256, next.Sha256);
        Assert.False(first.HasSameSemantics(next));
        Assert.True(first.HasSameSemantics(AddonListReader.Parse("fixture", raw, ["小.vpk"], 936)));
        var reordered = new AddonListEditor().ComputeReorder(first, ["other.vpk"]);
        Assert.False(first.HasSameSemantics(AddonListReader.Parse("fixture", reordered.Bytes, ["小.vpk"], 936)));
    }

    [Theory]
    [InlineData(936)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void Ambiguous_utf8_and_gbk_require_unique_filename_evidence(int codePage)
    {
        var raw = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\"")
            .Concat(new byte[] { 0xD0, 0xA1 }).Concat(".vpk\" \"0\"\n}\n"u8.ToArray()).ToArray();
        AddonListDocument Parse(params string[] keys) =>
            AddonListReader.Parse("fixture", raw, keys, (uint)codePage);

        var uncertain = Parse();
        Assert.NotNull(uncertain.Problem);
        Assert.False(AddonListRepairService.InspectRepair(uncertain).CanAutoRepair);
        var refused = new AddonListEditor().Compute(uncertain, new Dictionary<string, bool> { ["小.vpk"] = true });
        Assert.False(refused.Changed);
        Assert.Equal(raw, refused.Bytes);
        Assert.NotNull(Parse("小.vpk", "С.vpk").Problem);
        Assert.Equal("utf-8", Parse("С.vpk").EncodingName);
        var chinese = Parse("小.vpk");
        Assert.Equal("ansi-936", chinese.EncodingName);
        Assert.Equal("小.vpk", Assert.Single(chinese.Entries).Key);
        var edit = new AddonListEditor().Compute(chinese, new Dictionary<string, bool> { ["小.vpk"] = true });
        Assert.True(edit.Changed);
        Assert.Equal(raw.Length, edit.Bytes.Length);
        Assert.Equal(1, raw.Zip(edit.Bytes).Count(pair => pair.First != pair.Second));
    }

    [Fact]
    public void Cross_locale_matching_does_not_force_a_western_name_to_gbk()
    {
        var raw = "\"AddonList\"\n{\n\""u8.ToArray().Concat(new byte[] { 0xCE, 0xE4, 0xC6, 0xF7 })
            .Concat(".vpk\" \"1\"\n}\n"u8.ToArray()).ToArray();
        Assert.Equal("ansi-1252", AddonListReader.Parse("fixture", raw, ["ÎäÆ÷.vpk"], 1252).EncodingName);
        Assert.Equal("ansi-936", AddonListReader.Parse("fixture", raw, ["武器.vpk"], 1252).EncodingName);
        Assert.NotNull(AddonListReader.Parse("fixture", raw, [], 1252).Problem);
        Assert.NotNull(AddonListReader.Parse("fixture", raw, ["武器.vpk", "ÎäÆ÷.vpk"], 1252).Problem);
    }

    [Theory]
    [InlineData("\"AddonList\"\n{\n}\n\"outside.vpk\" \"0\"")]
    [InlineData("\"AddonList\"\n\"outside.vpk\" \"1\"\n{\n}")]
    [InlineData("\"AddonList\"\n{\n\0\n}")]
    [InlineData("\"AddonList\"\n{\n\"x//a.vpk\" \"1\"\n}")]
    [InlineData("\"Other\"\n{\n\"a.vpk\" \"1\"\n}")]
    [InlineData("// \"AddonList\"\nNot a list")]
    [InlineData("\"AddonList\"\n{\n\"a.vpk\" \"1\" \"b.vpk\" \"0\"\n}")]
    [InlineData("\"AddonList\"\n{\n\"a.vpk\" \"1\"\n}\n\"Other\"\n{\n\"b.vpk\" \"0\"\n}")]
    public void Structural_ambiguity_is_never_a_repairable_empty_list(string text)
    {
        var doc = AddonListReader.Parse("fixture", Encoding.UTF8.GetBytes(text));
        Assert.NotNull(doc.Problem);
        Assert.False(AddonListRepairService.InspectRepair(doc).CanAutoRepair);
        Assert.False(new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = false }).Changed);
    }
}
