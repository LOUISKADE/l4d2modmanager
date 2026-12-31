using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class AddonListRepairServiceTests
{
    private static GameInstallation MakeInstall(string root)
    {
        var gameData = Path.Combine(root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons"));
        return new GameInstallation
        {
            SteamLibraryRoot = root,
            InstallDirectoryName = "Left 4 Dead 2",
            InstallRoot = root,
            GameDataRoot = gameData,
        };
    }

    [Fact]
    public void Repairs_duplicate_keys_keeping_last_value_and_backs_up_raw_file()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-repair-dup-");
        var work = Directory.CreateTempSubdirectory("safehouse-repair-work-");
        try
        {
            var install = MakeInstall(root.FullName);
            const string raw = "\"AddonList\"\r\n{\r\n\t\"a.vpk\"\t\t\"1\"\r\n\t\"b.vpk\"\t\t\"0\"\r\n\t\"a.vpk\"\t\t\"0\"\r\n}\r\n";
            File.WriteAllText(install.AddonListPath, raw, new UTF8Encoding(false));

            var doc = new AddonListReader().Read(install.AddonListPath);
            Assert.NotNull(doc.Problem);

            var plan = AddonListRepairService.InspectRepair(doc);
            Assert.True(plan.CanAutoRepair);
            Assert.Equal(1, plan.RemovedDuplicates);
            Assert.Equal(0, plan.EnabledCount);
            Assert.Equal(2, plan.DisabledCount);

            var result = AddonListRepairService.ApplyRepair(install, doc, plan, work.FullName);
            Assert.True(result.Succeeded);
            Assert.NotNull(result.BackupPath);
            Assert.True(File.Exists(result.JournalPath));
            Assert.Equal(ApplyStage.Verified, AddonListApplier.ReadJournal(result.JournalPath!)!.Stage);
            Assert.Equal(raw, File.ReadAllText(result.BackupPath!, Encoding.UTF8));

            var after = new AddonListReader().Read(install.AddonListPath);
            Assert.Null(after.Problem);
            Assert.Equal(2, after.Entries.Count);
            Assert.False(after.Find("a.vpk")!.Enabled);
        }
        finally
        {
            root.Delete(recursive: true);
            work.Delete(recursive: true);
        }
    }

    [Fact]
    public void Repairs_utf8_bom_wrapped_gbk_chinese_filenames_losslessly()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-repair-gbk-");
        var work = Directory.CreateTempSubdirectory("safehouse-repair-work-");
        try
        {
            var install = MakeInstall(root.FullName);
            File.WriteAllBytes(Path.Combine(install.AddonsRoot, "武器.vpk"), []);
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            var gbkName = new byte[] { 0xCE, 0xE4, 0xC6, 0xF7 }; // “武器”
            var raw = bom
                .Concat(Encoding.ASCII.GetBytes("\"AddonList\"\r\n{\r\n\t\""))
                .Concat(gbkName)
                .Concat(Encoding.ASCII.GetBytes(".vpk\"\t\t\"1\"\r\n}\r\n"))
                .ToArray();
            File.WriteAllBytes(install.AddonListPath, raw);

            var doc = new AddonListReader().Read(install.AddonListPath);
            Assert.NotNull(doc.Problem);
            Assert.Equal("unknown", doc.EncodingName);

            var plan = AddonListRepairService.InspectRepair(doc);
            Assert.True(plan.CanAutoRepair);
            Assert.True(plan.ConvertedFromAnsi);
            Assert.Equal("ansi-936", plan.OutputEncodingName);
            Assert.Equal(1, plan.EnabledCount);

            var result = AddonListRepairService.ApplyRepair(install, doc, plan, work.FullName);
            Assert.True(result.Succeeded);

            var after = new AddonListReader().Read(install.AddonListPath);
            Assert.Null(after.Problem);
            Assert.Equal("ansi-936", after.EncodingName);
            Assert.Equal("武器.vpk", Assert.Single(after.Entries).Key);
            Assert.True(after.Find("武器.vpk")!.Enabled);
        }
        finally
        {
            root.Delete(recursive: true);
            work.Delete(recursive: true);
        }
    }

    [Fact]
    public void Repairs_empty_file_and_refuses_utf32_and_random_garbage()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-repair-edge-");
        try
        {
            var install = MakeInstall(root.FullName);

            File.WriteAllText(install.AddonListPath, "   \r\n");
            var emptyDoc = new AddonListReader().Read(install.AddonListPath);
            Assert.NotNull(emptyDoc.Problem);
            var emptyPlan = AddonListRepairService.InspectRepair(emptyDoc);
            Assert.True(emptyPlan.CanAutoRepair);
            Assert.Null(AddonListReader.Parse(install.AddonListPath, emptyPlan.RepairedBytes).Problem);

            File.WriteAllBytes(install.AddonListPath, [0xFF, 0xFE, 0x00, 0x00, 0x22, 0x00, 0x00, 0x00]);
            Assert.False(AddonListRepairService.InspectRepair(new AddonListReader().Read(install.AddonListPath)).CanAutoRepair);

            File.WriteAllText(install.AddonListPath, "not a valve config at all");
            Assert.False(AddonListRepairService.InspectRepair(new AddonListReader().Read(install.AddonListPath)).CanAutoRepair);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ApplyRepair_refuses_when_file_changed_externally_after_inspect()
    {
        var root = Directory.CreateTempSubdirectory("safehouse-repair-toctou-");
        var work = Directory.CreateTempSubdirectory("safehouse-repair-work-");
        try
        {
            var install = MakeInstall(root.FullName);
            File.WriteAllText(install.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"a.vpk\"\t\t\"1\"\r\n\t\"a.vpk\"\t\t\"0\"\r\n}\r\n");
            var doc = new AddonListReader().Read(install.AddonListPath);
            var plan = AddonListRepairService.InspectRepair(doc);
            Assert.True(plan.CanAutoRepair);

            const string changed = "\"AddonList\"\r\n{\r\n\t\"b.vpk\"\t\t\"1\"\r\n}\r\n";
            File.WriteAllText(install.AddonListPath, changed);

            var result = AddonListRepairService.ApplyRepair(install, doc, plan, work.FullName);
            Assert.False(result.Succeeded);
            Assert.Equal(changed, File.ReadAllText(install.AddonListPath));
        }
        finally
        {
            root.Delete(recursive: true);
            work.Delete(recursive: true);
        }
    }

    private const string Duplicate = "\"AddonList\"\n{\n // note\r\n\t\"workshop\\10.vpk\" \"1\" // old\n" +
        "  \"b.vpk\" \"1\"\n\t\"workshop\\10.vpk\" \"0\" // winner\r\n}\n";

    [Theory]
    [InlineData("utf8")]
    [InlineData("bom")]
    [InlineData("utf16")]
    [InlineData("utf16be")]
    public void Only_earlier_occurrences_are_commented_out_in_place(string format)
    {
        Encoding encoding = format switch
        {
            "bom" => new UTF8Encoding(true),
            "utf16" => Encoding.Unicode,
            "utf16be" => Encoding.BigEndianUnicode,
            _ => new UTF8Encoding(false),
        };
        byte[] Bytes(string text) => encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        var doc = AddonListReader.Parse("fixture", Bytes(Duplicate));
        var plan = AddonListRepairService.InspectRepair(doc);
        Assert.True(plan.CanAutoRepair);
        Assert.Equal(Bytes(Duplicate.Replace("\t\"workshop\\10.vpk\" \"1\"", "// \t\"workshop\\10.vpk\" \"1\"")), plan.RepairedBytes);
        Assert.Equal(0, plan.SkippedLines);
        Assert.Equal("b.vpk", AddonListReader.Parse("fixture", plan.RepairedBytes).Entries[0].Key);
    }

    [Fact]
    public void Invalid_bom_payload_cannot_be_treated_as_whitespace()
    {
        var doc = AddonListReader.Parse("fixture", [0xEF, 0xBB, 0xBF, 0xA0]);
        Assert.False(AddonListRepairService.InspectRepair(doc).CanAutoRepair);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("backup-failure")]
    [InlineData("target-locked")]
    [InlineData("session")]
    [InlineData("session-after-backup")]
    [InlineData("external-after-backup")]
    [InlineData("timestamp")]
    [InlineData("other-list")]
    public void Repair_rejects_changed_inputs_and_preserves_the_right_version(string mode)
    {
        var root = Directory.CreateTempSubdirectory("repair-guards-");
        try
        {
            var game = MakeInstall(root.FullName);
            var path = game.AddonListPath;
            const string external = "\"AddonList\"\n{\n\"external.vpk\" \"1\"\n}\n";
            var work = root.CreateSubdirectory("work").FullName;
            var snapshots = Path.Combine(work, "snapshots");
            File.WriteAllText(path, Duplicate);
            var baseline = new AddonListReader().Read(path);
            var plan = AddonListRepairService.InspectRepair(baseline);
            Assert.True(plan.CanAutoRepair);
            using var gate = mode == "lock" ? WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(work), "fixture") : null;
            if (gate is not null) Assert.True(gate.IsHeld);
            if (mode == "backup-failure") File.WriteAllText(snapshots, "occupied");
            if (mode == "timestamp") File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-5));
            using var locked = mode == "target-locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (mode == "other-list")
            {
                game = MakeInstall(root.CreateSubdirectory("other").FullName);
                File.WriteAllText(game.AddonListPath, Duplicate);
            }

            var committedCheck = false;
            var bound = game.WithSessionCheck(() =>
            {
                if (mode == "session") return false;
                if (!Directory.Exists(snapshots) || !Directory.EnumerateFiles(snapshots, "*.txt").Any()) return true;
                committedCheck = true;
                if (mode == "external-after-backup") File.WriteAllText(path, external);
                return mode != "session-after-backup";
            });

            var result = AddonListRepairService.ApplyRepair(bound, baseline, plan, work);
            Assert.False(result.Succeeded);
            if (mode.EndsWith("-after-backup", StringComparison.Ordinal))
            {
                Assert.True(committedCheck);
                Assert.Equal(baseline.RawBytes, File.ReadAllBytes(result.BackupPath!));
            }
            Assert.Equal(mode == "external-after-backup" ? external : Duplicate, File.ReadAllText(path));
            if (mode == "other-list") Assert.Equal(Duplicate, File.ReadAllText(game.AddonListPath));
            Assert.Empty(Directory.EnumerateFiles(game.GameDataRoot, "*.tmp"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Committed_repair_has_verified_journal_and_immutable_preview()
    {
        var root = Directory.CreateTempSubdirectory("repair-journal-");
        try
        {
            var game = MakeInstall(root.FullName);
            var work = root.CreateSubdirectory("work").FullName;
            File.WriteAllText(game.AddonListPath, Duplicate);
            var doc = new AddonListReader().Read(game.AddonListPath);
            var plan = AddonListRepairService.InspectRepair(doc);
            plan.RepairedBytes[0] = 0;
            var result = AddonListRepairService.ApplyRepair(game, doc, plan, work);
            Assert.True(result.Succeeded, result.ErrorMessage);
            var journal = AddonListApplier.ReadJournal(Assert.Single(Directory.GetFiles(Path.Combine(work, "journal"), "*.json")));
            Assert.Equal(ApplyStage.Verified, journal!.Stage);
            Assert.Equal(journal.AfterSha256, result.NewSha256);
            Assert.Equal(doc.RawBytes, File.ReadAllBytes(result.BackupPath!));
            Assert.Equal(plan.RepairedBytes, File.ReadAllBytes(game.AddonListPath));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void A_repair_without_file_ids_still_requires_the_same_path_bytes_and_time()
    {
        const string name = "addonlist.txt";
        var preview = AddonListReader.Parse(name, "\"AddonList\" { }"u8.ToArray());
        preview.LastWriteUtcTicks = 123;
        var before = new AddonListApplier.ConfigStamp(preview.Sha256, null, 123);
        Assert.True(before.MatchesRepair(name, preview));
        Assert.False(before.MatchesRepair("other.txt", preview));
        Assert.False((before with { LastWriteUtcTicks = 124 }).MatchesRepair(name, preview));
        Assert.False((before with { Sha256 = "changed" }).MatchesRepair(name, preview));
        preview.FileIdentity = "known";
        Assert.False(before.MatchesRepair(name, preview));
    }
}
