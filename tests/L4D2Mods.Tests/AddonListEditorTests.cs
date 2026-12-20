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

    [Fact]
    public void Compact_inline_document_refuses_append_instead_of_claiming_changed()
    {
        var doc = Read("\"AddonList\" { \"a.vpk\" \"1\" }\n");
        Assert.Null(doc.Problem);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["b.vpk"] = true });

        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
        Assert.DoesNotContain("b.vpk", result.Text);
    }

    [Fact]
    public void Non_utf8_document_refuses_edit_without_reencoding()
    {
        var bytes = Encoding.ASCII.GetBytes("\"AddonList\"\n{\n\t// ")
            .Concat(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 })
            .Concat(Encoding.ASCII.GetBytes("\n\t\"a.vpk\"\t\t\"0\"\n}\n"))
            .ToArray();
        var doc = ReadBytes(bytes);

        var result = new AddonListEditor().Compute(doc, new Dictionary<string, bool> { ["a.vpk"] = true });

        Assert.False(result.Changed);
        Assert.NotEmpty(result.Warnings);
        Assert.Equal(bytes, result.Bytes);
    }
}
