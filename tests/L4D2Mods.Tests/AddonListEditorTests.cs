using System.Text;
using L4D2Mods.Infrastructure.Configuration;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// addonlist.txt 的最小改动写回 + 三方合并（A05 的核心）。
/// 强调两件事：只动目标那一段字符；拿不准就跳过并警告，绝不猜。
/// </summary>
public sealed class AddonListEditorTests
{
    private static AddonListDocument Read(string content, Encoding? encoding = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"addonlist-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        try
        {
            return new AddonListReader().Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private const string Sample = "\"AddonList\"\n{\n\t\"workshop\\111.vpk\"\t\t\"1\"\n\t\"workshop\\222.vpk\"\t\t\"0\"\n\t\"local.vpk\"\t\t\"1\"\n}\n";

    [Theory]
    [InlineData("\"a.vpk\" \"2\"")]
    [InlineData("\"a.vpk\" \"1\" \"b.vpk\" \"0\"")]
    [InlineData("\"a.vpk\"")]
    [InlineData("\"a.vpk\" \"1\"\n}\n{")]
    public void Ambiguous_input_cannot_be_partially_rewritten(string entry)
    {
        var doc = Read("\"AddonList\"\n{\n" + entry + "\n}\n");
        Assert.NotNull(doc.Problem);
        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });
        Assert.False(result.Changed);
        Assert.Equal(doc.RawBytes, result.Bytes);
    }

    [Fact]
    public void Colliding_aliases_do_not_create_a_duplicate_or_apply_half_a_batch()
    {
        var doc = Read(Sample);
        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"Workshop\333.vpk"] = true, ["workshop/333.vpk"] = false, ["local.vpk"] = false
        });
        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
        Assert.Equal(doc.RawBytes, result.Bytes);
    }

    [Theory]
    [InlineData("line\nbreak.vpk")]
    [InlineData("bad\"key.vpk")]
    [InlineData(" ")]
    public void Invalid_key_prevents_partial_write(string key)
    {
        var doc = Read(Sample);
        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { [key] = true });
        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void Comments_after_braces_do_not_move_priority_patch_to_bottom()
    {
        var doc = Read(Sample.Replace("{", "{ // mods").Replace("}", "} // end"));
        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["patch.vpk"] = true }, insertAtTop: true);
        Assert.True(result.Changed);
        Assert.Equal("patch.vpk", Read(result.Text).Entries[0].Key);
        Assert.Contains("} // end", result.Text);
    }

    [Fact]
    public void Reorder_preserves_each_line_end_in_mixed_files()
    {
        var doc = Read("\"AddonList\"\r\n{\r\n\"a.vpk\" \"1\"\r\n\"b.vpk\" \"0\"\n}\n");
        var result = new AddonListEditor().ComputeReorder(doc, ["b.vpk"]);
        Assert.Contains("\"b.vpk\" \"0\"\r\n\"a.vpk\" \"1\"\n", result.Text);
    }
    [Fact]
    public void Changing_one_value_touches_only_that_value()
    {
        var doc = Read(Sample);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\222.vpk"] = true,
        });

        Assert.True(result.Changed);
        var before = Sample.Split('\n');
        var after = result.Text.Split('\n');

        // 只有第 4 行（索引 3）变，其余逐字节相同
        for (var i = 0; i < before.Length; i++)
        {
            if (i == 3)
            {
                Assert.Equal("\t\"workshop\\222.vpk\"\t\t\"1\"", after[i]);
            }
            else
            {
                Assert.Equal(before[i], after[i]);
            }
        }
    }

    [Fact]
    public void No_change_reports_unchanged_and_returns_original_bytes()
    {
        var doc = Read(Sample);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\111.vpk"] = true,
        });

        Assert.False(result.Changed);
        Assert.Equal(doc.RawBytes, result.Bytes);
        Assert.Equal(doc.Sha256, result.NewSha256);
    }

    [Fact]
    public void New_entry_is_appended_before_closing_brace_with_matching_style()
    {
        var doc = Read(Sample);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\333.vpk"] = false,
        });

        Assert.True(result.Changed);
        var lines = result.Text.Split('\n');
        var insertedIndex = Array.FindIndex(lines, l => l.Contains("333.vpk"));

        Assert.True(insertedIndex > 0);
        Assert.Equal("\t\"workshop\\333.vpk\"\t\t\"0\"", lines[insertedIndex]);
        // 仍在 } 之前
        Assert.Equal("}", lines[insertedIndex + 1].Trim());
    }

    [Fact]
    public void Comments_and_unknown_lines_survive()
    {
        const string withComments =
            "\"AddonList\"\n{\n\t// 玩家自己的备注\n\t\"a.vpk\"\t\t\"0\"\n\tweird_unknown_line\n\t\"b.vpk\"\t\t\"1\"\n}\n";
        var doc = Read(withComments);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Contains("// 玩家自己的备注", result.Text);
        Assert.Contains("weird_unknown_line", result.Text);
        Assert.Contains("\"a.vpk\"\t\t\"1\"", result.Text);
    }

    [Fact]
    public void Crlf_style_is_preserved()
    {
        const string crlf = "\"AddonList\"\r\n{\r\n\t\"a.vpk\"\t\t\"0\"\r\n}\r\n";
        var doc = Read(crlf);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Contains("\r\n", result.Text);
        Assert.DoesNotContain("\n\n", result.Text.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Utf8_bom_is_preserved_on_write_back()
    {
        const string content = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"0\"\n}\n";
        var doc = Read(content, new UTF8Encoding(true));

        Assert.Equal("utf-8-bom", doc.EncodingName);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Equal(0xEF, result.Bytes[0]);
        Assert.Equal(0xBB, result.Bytes[1]);
        Assert.Equal(0xBF, result.Bytes[2]);
    }

    [Fact]
    public void Missing_file_is_not_created_implicitly()
    {
        var path = Path.Combine(Path.GetTempPath(), $"addonlist-missing-{Guid.NewGuid():N}.txt");
        var doc = new AddonListReader().Read(path);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.False(result.Changed);
        Assert.Contains(result.Warnings, w => w.Contains("不存在"));
    }

    [Fact]
    public void Changes_are_reported_with_from_and_to()
    {
        var doc = Read(Sample);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\222.vpk"] = true,
            ["local.vpk"] = true,
            [@"workshop\999.vpk"] = false,
        });

        var set = result.Changes.Single(c => c.Key.Contains("222"));
        Assert.Equal(AddonChangeKind.Set, set.Kind);
        Assert.False(set.From);
        Assert.True(set.To);

        var noop = result.Changes.Single(c => c.Key == "local.vpk");
        Assert.Equal(AddonChangeKind.NoOp, noop.Kind);

        var added = result.Changes.Single(c => c.Key.Contains("999"));
        Assert.Equal(AddonChangeKind.Add, added.Kind);
        Assert.Null(added.From);
    }

    [Fact]
    public void Added_key_follows_existing_backslash_style()
    {
        var doc = Read(Sample);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\444.vpk"] = true,
        });

        // 现有条目是单反斜杠（游戏自己写的），新增条目也应是单反斜杠
        Assert.Contains(@"workshop\444.vpk", result.Text);
        Assert.DoesNotContain(@"workshop\\444.vpk", result.Text);
    }

    [Fact]
    public void Added_key_escapes_when_existing_file_escapes()
    {
        // 若现有文件用了转义风格，新增条目也要转义，不能混着来
        const string escaped =
            "\"AddonList\"\n{\n\t\"workshop\\\\aaa.vpk\"\t\t\"1\"\n}\n";
        var doc = Read(escaped);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool>
        {
            [@"workshop\bbb.vpk"] = true,
        });

        Assert.Contains(@"workshop\\bbb.vpk", result.Text);
    }
}

public sealed class AddonListMergerTests
{
    private static AddonListDocument Read(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"addonlist-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        try
        {
            return new AddonListReader().Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Doc(params (string Key, int Value)[] entries)
    {
        var sb = new StringBuilder("\"AddonList\"\n{\n");
        foreach (var (key, value) in entries)
        {
            sb.Append($"\t\"{key}\"\t\t\"{value}\"\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    [Fact]
    public void Without_baseline_it_is_a_plain_diff()
    {
        var current = Read(Doc(("a.vpk", 0), ("b.vpk", 1)));

        var plan = new AddonListMerger().Compute(null, current, new Dictionary<string, bool>
        {
            ["a.vpk"] = true,
            ["b.vpk"] = true,
        });

        Assert.True(plan.BaselineMissing);
        Assert.Equal(1, plan.ChangeCount);
        Assert.True(plan.Effective["a.vpk"]);
        var decision = plan.Decisions.Single(d => d.Key == "a.vpk");
        Assert.Equal(MergeOutcome.ApplyTarget, decision.Outcome);
        Assert.Contains("没有历史基线", decision.Note);
    }

    [Fact]
    public void External_untouched_applies_target()
    {
        var baseline = Read(Doc(("a.vpk", 0)));
        var current = Read(Doc(("a.vpk", 0)));

        var plan = new AddonListMerger().Compute(baseline, current, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Equal(MergeOutcome.ApplyTarget, plan.Decisions[0].Outcome);
        Assert.True(plan.Effective["a.vpk"]);
    }

    [Fact]
    public void Both_changed_to_same_value_is_accepted()
    {
        var baseline = Read(Doc(("a.vpk", 0)));
        var current = Read(Doc(("a.vpk", 1)));   // 外部也开了

        var plan = new AddonListMerger().Compute(baseline, current, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Equal(MergeOutcome.AlreadyMatches, plan.Decisions[0].Outcome);
        Assert.Equal(0, plan.ConflictCount);
    }

    [Fact]
    public void Conflicting_changes_keep_external_and_are_reported()
    {
        var baseline = Read(Doc(("a.vpk", 0)));
        var current = Read(Doc(("a.vpk", 1)));   // 外部打开

        var plan = new AddonListMerger().Compute(baseline, current, new Dictionary<string, bool> { ["a.vpk"] = false });

        Assert.Equal(MergeOutcome.Conflict, plan.Decisions[0].Outcome);
        Assert.True(plan.HasConflicts);
        // 保留磁盘现状（开着）
        Assert.True(plan.Effective["a.vpk"]);
        Assert.Contains("保留磁盘", plan.Decisions[0].Note);
    }

    [Fact]
    public void Externally_deleted_entry_is_not_readded()
    {
        var baseline = Read(Doc(("a.vpk", 1)));
        var current = Read(Doc());   // 磁盘上删了

        var plan = new AddonListMerger().Compute(baseline, current, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Equal(MergeOutcome.KeepExternal, plan.Decisions[0].Outcome);
        Assert.False(plan.Effective.ContainsKey("a.vpk"));
        Assert.Contains("被删除", plan.Decisions[0].Note);
    }

    [Fact]
    public void Decisions_explain_themselves()
    {
        var baseline = Read(Doc(("a.vpk", 0)));
        var current = Read(Doc(("a.vpk", 0)));

        var plan = new AddonListMerger().Compute(baseline, current, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.Contains("采用方案", plan.Decisions[0].Describe());
    }
}

public sealed class AddonListEditorSafetyTests
{
    private static AddonListDocument ReadBytes(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"addonlist-safety-{Guid.NewGuid():N}.txt");
        File.WriteAllBytes(path, bytes);
        try
        {
            return new AddonListReader().Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static AddonListDocument Read(string text) => ReadBytes(new UTF8Encoding(false).GetBytes(text));

    [Fact]
    public void Duplicate_key_document_refuses_edit_with_warning()
    {
        const string content = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"0\"\n\t\"a.vpk\"\t\t\"1\"\n}\n";
        var doc = Read(content);
        Assert.NotNull(doc.Problem);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
        Assert.Equal(Encoding.UTF8.GetBytes(content), result.Bytes);
    }

    [Theory]
    [InlineData("\"AddonList\" {}", false)]
    [InlineData("\"AddonList\"  {  } // end\r\n", true)]
    [InlineData("\"AddonList\" // note\n{} // end\n", true)]
    public void Compact_empty_root_can_expand_without_losing_comments(string body, bool atTop)
    {
        var doc = Read(body);
        Assert.Null(doc.Problem);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true }, insertAtTop: atTop);
        Assert.True(edit.Changed);
        Assert.Empty(edit.Warnings);
        Assert.True(Read(edit.Text).Find("a.vpk")!.Enabled);
        Assert.EndsWith(body[body.IndexOf('}')..], edit.Text);
        Assert.StartsWith(body[..body.IndexOf('}')], edit.Text);
    }

    [Theory]
    [InlineData(@"a\\")]
    [InlineData(@"中\\")]
    [InlineData(@"a\\\\b.vpk")]
    [InlineData("workshop/")]
    public void Invalid_separator_sequences_cannot_be_read_or_submitted(string rawKey)
    {
        var malformed = Read($"\"AddonList\"\n{{\n\"{rawKey}\" \"1\"\n}}\n");
        Assert.NotNull(malformed.Problem);
        Assert.False(AddonListRepairService.InspectRepair(malformed).CanAutoRepair);
        var valid = Read("\"AddonList\"\n{\n\"a.vpk\" \"1\"\n}\n");
        var edit = new AddonListEditor().Compute(valid, new Dictionary<string, bool>
        {
            ["a.vpk"] = false, [rawKey.Replace(@"\\", @"\")] = true,
        });
        Assert.False(edit.Changed);
        Assert.NotEmpty(edit.Warnings);
        Assert.Equal(valid.RawBytes, edit.Bytes);
    }

    [Fact]
    public void Compact_inline_document_refuses_append_instead_of_claiming_changed()
    {
        var doc = Read("\"AddonList\" { \"a.vpk\" \"1\" }\n");
        Assert.NotNull(doc.Problem);
        Assert.False(AddonListRepairService.InspectRepair(doc).CanAutoRepair);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["b.vpk"] = true });

        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
        Assert.DoesNotContain("b.vpk", result.Text);
    }

    [Fact]
    public void Gbk_document_edits_losslessly_and_preserves_ansi_bytes()
    {
        var prefix = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// ");
        var gbkComment = new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 }; // “中文”的 GBK 字节
        var mid = Encoding.ASCII.GetBytes("\n\t\"");
        var gbkName = new byte[] { 0xCE, 0xE4, 0xC6, 0xF7 }; // “武器”的 GBK 字节
        var suffix = Encoding.ASCII.GetBytes(".vpk\"\t\t\"0\"\n}\n");
        var bytes = prefix.Concat(gbkComment).Concat(mid).Concat(gbkName).Concat(suffix).ToArray();
        var doc = AddonListReader.Parse("fixture", bytes, ["武器.vpk"]);

        Assert.Null(doc.Problem);
        Assert.Equal("ansi-936", doc.EncodingName);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["武器.vpk"] = true });

        Assert.True(result.Changed);
        Assert.Empty(result.Warnings);
        var expected = prefix.Concat(gbkComment).Concat(mid).Concat(gbkName)
            .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\n}\n")).ToArray();
        Assert.Equal(expected, result.Bytes);

        // Truly corrupt non-UTF-8/non-ANSI bytes must still refuse edit.
        var bad = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t\"a_")
            .Concat(new byte[] { 0x81, 0xFF, 0xFE })
            .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"0\"\n}\n"))
            .ToArray();
        var badDoc = ReadBytes(bad);
        var badResult = new AddonListEditor().Compute(badDoc, new Dictionary<string, bool> { ["a.vpk"] = true });
        Assert.False(badResult.Changed);
        Assert.NotEmpty(badResult.Warnings);
        Assert.Equal(bad, badResult.Bytes);
    }

    [Fact]
    public void Utf8_and_utf8_bom_with_chinese_filenames_edit_losslessly_and_preserve_bom()
    {
        const string content = "\"AddonList\"\n{\n\t\"本地中文地图.vpk\"\t\t\"0\"\n\t\"workshop\\111.vpk\"\t\t\"1\"\n}\n";

        foreach (var (enc, expectBom) in new (Encoding, bool)[]
        {
            (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), false),
            (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), true),
        })
        {
            var raw = enc.GetPreamble().Concat(enc.GetBytes(content)).ToArray();
            var doc = AddonListReader.Parse("fixture", raw, ["本地中文地图.vpk"]);
            Assert.Null(doc.Problem);

            var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["本地中文地图.vpk"] = true });

            Assert.True(result.Changed);
            Assert.Empty(result.Warnings);
            Assert.Contains("\"本地中文地图.vpk\"\t\t\"1\"", result.Text);
            if (expectBom)
            {
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, result.Bytes[..3]);
            }
            else
            {
                Assert.NotEqual((byte)0xEF, result.Bytes[0]);
            }
        }
    }

    [Fact]
    public void Utf8_bom_with_gbk_comment_or_invalid_body_bytes_refuses_edit_and_leaves_disk_untouched()
    {
        var utf8Bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var gbkComment = utf8Bom
            .Concat(Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// "))
            .Concat(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 })
            .Concat(Encoding.ASCII.GetBytes("\n\t\"a.vpk\"\t\t\"0\"\n}\n"))
            .ToArray();
        var invalidBody = utf8Bom
            .Concat(Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t\"x"))
            .Concat(new byte[] { 0x80, 0xFF })
            .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\n\t\"a.vpk\"\t\t\"0\"\n}\n"))
            .ToArray();

        foreach (var raw in new[] { gbkComment, invalidBody })
        {
            var root = Path.Combine(Path.GetTempPath(), $"l4d2mods-bom-apply-{Guid.NewGuid():N}");
            var gameData = Path.Combine(root, "left4dead2");
            var workDir = Path.Combine(root, "work");
            Directory.CreateDirectory(Path.Combine(gameData, "addons"));
            var install = new L4D2Mods.Core.Environment.GameInstallation
            {
                SteamLibraryRoot = root,
                InstallRoot = root,
                GameDataRoot = gameData,
                InstallDirectoryName = "Left 4 Dead 2",
                ManifestValid = true,
                IsUsable = true,
            };
            File.WriteAllBytes(install.AddonListPath, raw);
            try
            {
                var doc = new AddonListReader().Read(install.AddonListPath);
                Assert.NotNull(doc.Problem);
                Assert.Equal("unknown", doc.EncodingName);

                var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });
                Assert.False(edit.Changed);
                Assert.NotEmpty(edit.Warnings);
                Assert.Equal(raw, edit.Bytes);

                var applier = new L4D2Mods.Infrastructure.Operations.AddonListApplier(workDir);
                var applyResult = applier.Apply(install, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
                Assert.False(applyResult.Success);
                Assert.Equal(raw, File.ReadAllBytes(install.AddonListPath));
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }

    [Fact]
    public void Editor_refuses_unknown_encoding_even_when_problem_is_null()
    {
        const string content = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"0\"\n\t\"b.vpk\"\t\t\"1\"\n}\n";
        var raw = Encoding.ASCII.GetBytes(content);
        var validDoc = Read(content);
        var syntheticUnknown = new AddonListDocument
        {
            Path = validDoc.Path,
            Exists = true,
            RawBytes = raw,
            Sha256 = validDoc.Sha256,
            EncodingName = "unknown",
            NewlineStyle = validDoc.NewlineStyle,
            Entries = validDoc.Entries,
            Text = validDoc.Text,
            Problem = null,
        };

        var editor = new AddonListEditor();
        var edit = editor.Compute(syntheticUnknown, new Dictionary<string, bool> { ["a.vpk"] = true });
        Assert.False(edit.Changed);
        Assert.NotEmpty(edit.Warnings);
        Assert.Equal(raw, edit.Bytes);

        var reorder = editor.ComputeReorder(syntheticUnknown, new[] { "b.vpk", "a.vpk" });
        Assert.False(reorder.Changed);
        Assert.NotEmpty(reorder.Warnings);
        Assert.Equal(raw, reorder.Bytes);
    }

    [Theory]
    [InlineData("nameª.vpk")]
    [InlineData("nameµ.vpk")]
    [InlineData("한.vpk")]
    [InlineData("😄.vpk")]
    public void Gbk_edits_reject_default_or_best_fit_characters_as_a_whole(string name)
    {
        var raw = "\"AddonList\"\n{\n\""u8.ToArray().Concat(new byte[] { 0xCE, 0xE4, 0xC6, 0xF7 })
            .Concat(".vpk\" \"0\"\n}\n"u8.ToArray()).ToArray();
        var doc = AddonListReader.Parse("fixture", raw, ["武器.vpk"], 936);
        Assert.Null(doc.Problem);
        var edit = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["武器.vpk"] = true, [name] = true });
        Assert.False(edit.Changed);
        Assert.NotEmpty(edit.Warnings);
        Assert.Equal(raw, edit.Bytes);
    }

    [Fact]
    public void Reorder_rejects_an_unavailable_code_page_without_throwing()
    {
        var source = Read("\"AddonList\"\n{\n\"a.vpk\" \"0\"\n\"b.vpk\" \"1\"\n}");
        var doc = new AddonListDocument
        {
            Path = source.Path, Exists = true, RawBytes = source.RawBytes, Sha256 = source.Sha256,
            Text = source.Text, Entries = source.Entries, EncodingName = "ansi-99999", NewlineStyle = source.NewlineStyle,
        };
        var edit = new AddonListEditor().ComputeReorder(doc, ["b.vpk"]);
        Assert.False(edit.Changed);
        Assert.NotEmpty(edit.Warnings);
        Assert.Equal(doc.RawBytes, edit.Bytes);
    }
}
