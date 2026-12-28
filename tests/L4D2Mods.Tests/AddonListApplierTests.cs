using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// T05 真写路径与 A06 故障恢复。
/// 所有测试都在临时库里做，绝不碰真实安装。
/// </summary>
public sealed class AddonListApplierTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _workDir;

    public AddonListApplierTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-apply-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons"));
        _workDir = Path.Combine(_root, "work");

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"0\"\n\t\"b.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private AddonEditResult MakeEdit(params (string Key, bool Enabled)[] items)
    {
        var current = new AddonListReader().Read(_installation.AddonListPath);
        var desired = items.ToDictionary(i => i.Key, i => i.Enabled, StringComparer.Ordinal);
        var merge = new AddonListMerger().Compute(null, current, desired);
        return new AddonListEditor().Compute(current, merge.Effective);
    }

    private string TargetSha() =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_installation.AddonListPath)));

    [Fact]
    public void Apply_writes_and_verifies()
    {
        var originalSha = TargetSha();
        var edit = MakeEdit(("a.vpk", true));
        Assert.True(edit.Changed);

        var applier = new AddonListApplier(_workDir);
        var result = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(ApplyStage.Verified, result.Stage);
        Assert.Equal(originalSha, result.BeforeSha256);
        Assert.Equal(edit.NewSha256, result.AfterSha256);
        Assert.Equal(edit.NewSha256, TargetSha());

        var parsed = new AddonListReader().Read(_installation.AddonListPath);
        Assert.True(parsed.Find("a.vpk")!.Enabled);
        Assert.True(parsed.Find("b.vpk")!.Enabled);
    }

    [Fact]
    public void Apply_creates_journal_and_snapshot()
    {
        var edit = MakeEdit(("a.vpk", true));
        var result = new AddonListApplier(_workDir).Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(result.JournalPath));
        Assert.NotNull(result.SnapshotPath);
        Assert.True(File.Exists(result.SnapshotPath));

        var journal = AddonListApplier.ReadJournal(result.JournalPath!);
        Assert.NotNull(journal);
        Assert.Equal(ApplyStage.Verified, journal!.Stage);
        Assert.True(journal.BeforeExists);
        Assert.NotEmpty(journal.Log);
    }

    [Fact]
    public void Revert_restores_original_bytes()
    {
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var edit = MakeEdit(("a.vpk", true));

        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(applied.Success);

        var reverted = applier.Revert(applied.JournalPath!, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(reverted.Success, reverted.Error);
        Assert.Equal(ApplyStage.RolledBack, reverted.Stage);
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
    }

    // Read the value back from the game volume so that the assertion uses its actual precision.
    private DateTime SetOriginalTime()
    {
        File.SetLastWriteTimeUtc(_installation.AddonListPath,
            new DateTime(2011, 4, 9, 10, 11, 12, DateTimeKind.Utc).AddTicks(1234567));
        return File.GetLastWriteTimeUtc(_installation.AddonListPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void M01_Revert_restores_exact_original_write_time_even_after_noop(bool repeat)
    {
        var path = _installation.AddonListPath;
        var original = File.ReadAllBytes(path);
        var before = SetOriginalTime();
        var token = TestContext.Current.CancellationToken;
        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
        Assert.True(applied.Success, applied.Error);
        var written = File.GetLastWriteTimeUtc(path);
        Assert.NotEqual(before, written);
        if (repeat)
        {
            var again = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
            Assert.True(again.Success, again.Error);
            Assert.Null(again.JournalPath);
            Assert.Equal(applied.AfterSha256, TargetSha());
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        }

        // The backup can be copied to a volume with different timestamp precision.
        File.SetLastWriteTimeUtc(applied.SnapshotPath!, before.AddYears(3));
        var undo = new AddonListApplier(_workDir).Revert(applied.JournalPath!, token);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(before.Ticks, File.GetLastWriteTimeUtc(path).Ticks);
    }

    [Theory]
    [InlineData(ApplyStage.ConfigWritten)]
    [InlineData(ApplyStage.Verified)]
    public void M01_Automatic_rollback_restores_exact_original_write_time(string failAt)
    {
        var path = _installation.AddonListPath;
        var original = File.ReadAllBytes(path);
        var before = SetOriginalTime();
        var applier = new AddonListApplier(_workDir)
        {
            BeforeJournalFlush = stage => { if (stage == failAt) throw new IOException("journal full"); },
        };
        var result = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.True(result.RolledBack, result.Error);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(before.Ticks, File.GetLastWriteTimeUtc(path).Ticks);
        Assert.Empty(Directory.EnumerateFiles(_installation.GameDataRoot, "*.tmp"));
    }

    [Fact]
    public void M01_Old_journal_without_timestamp_still_restores_bytes()
    {
        var token = TestContext.Current.CancellationToken;
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
        Assert.True(applied.Success, applied.Error);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(applied.JournalPath!))!.AsObject();
        json.Remove("BeforeLastWriteUtcTicks");
        json.Remove("AfterLastWriteUtcTicks");
        File.WriteAllText(applied.JournalPath!, json.ToJsonString());
        var undo = applier.Revert(applied.JournalPath!, token);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Theory]
    [InlineData(ApplyStage.ConfigWritten)]
    [InlineData(ApplyStage.Verified)]
    public void M01_Failed_second_write_preserves_direct_undo_of_the_first(string failAt)
    {
        var path = _installation.AddonListPath;
        var original = File.ReadAllBytes(path);
        var before = SetOriginalTime();
        var token = TestContext.Current.CancellationToken;
        var first = new AddonListApplier(_workDir).Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
        Assert.True(first.Success, first.Error);
        var next = new AddonListApplier(_workDir)
        {
            BeforeJournalFlush = stage => { if (stage == failAt) throw new IOException("journal unavailable"); }
        };
        var second = next.Apply(_installation, MakeEdit(("b.vpk", false)), false, token);
        Assert.False(second.Success);
        Assert.True(second.RolledBack, second.Error);
        Assert.Equal(first.AfterSha256, TargetSha());
        var undo = new AddonListApplier(_workDir).Revert(first.JournalPath!, token);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Directory.EnumerateFiles(_installation.GameDataRoot, ".l4d2mods-*.bak"));
    }

    [Fact]
    public void M01_Incomplete_journal_does_not_retimestamp_already_restored_content()
    {
        var path = _installation.AddonListPath;
        var token = TestContext.Current.CancellationToken;
        var original = File.ReadAllBytes(path);
        var before = SetOriginalTime();
        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
        Assert.True(applied.Success, applied.Error);
        var journal = AddonListApplier.ReadJournal(applied.JournalPath!)!;
        File.WriteAllText(applied.JournalPath!, System.Text.Json.JsonSerializer.Serialize(journal with { Stage = ApplyStage.ConfigWritten }));
        File.WriteAllBytes(path, original);
        File.SetLastWriteTimeUtc(path, before.AddYears(2));
        var external = File.GetLastWriteTimeUtc(path);
        var cleanup = applier.Revert(applied.JournalPath!, token);
        Assert.True(cleanup.Success, cleanup.Error);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(external, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void M01_Preflight_preserves_external_timestamp_change_after_snapshot()
    {
        var path = _installation.AddonListPath;
        var before = SetOriginalTime();
        var original = File.ReadAllBytes(path);
        var external = before.AddYears(1);
        var applier = new AddonListApplier(_workDir)
        {
            BeforeJournalFlush = stage =>
            {
                if (stage == ApplyStage.StagedVerified) File.SetLastWriteTimeUtc(path, external);
            },
        };
        var result = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(external, File.GetLastWriteTimeUtc(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void M01_External_touch_or_identical_replacement_blocks_undo_and_automatic_rollback(
        bool automatic, bool replace)
    {
        var path = _installation.AddonListPath;
        var token = TestContext.Current.CancellationToken;
        var edit = MakeEdit(("a.vpk", true));
        var external = DateTime.MinValue;
        void ChangeTarget()
        {
            if (replace)
            {
                // A new file can have exactly the same content and timestamp.
                var time = File.GetLastWriteTimeUtc(path);
                File.Move(path, path + ".previous");
                File.Copy(path + ".previous", path);
                File.SetLastWriteTimeUtc(path, time);
            }
            else
            {
                SetOriginalTime();
            }
            external = File.GetLastWriteTimeUtc(path);
        }

        var applier = new AddonListApplier(_workDir)
        {
            BeforeJournalFlush = stage =>
            {
                if (!automatic || stage != ApplyStage.Verified) return;
                ChangeTarget();
                throw new IOException("journal full");
            },
        };
        var result = applier.Apply(_installation, edit, false, token);
        if (!automatic)
        {
            Assert.True(result.Success, result.Error);
            ChangeTarget();
            result = applier.Revert(result.JournalPath!, token);
        }
        Assert.False(result.Success);
        Assert.False(result.RolledBack);
        Assert.NotEqual(DateTime.MinValue, external);
        Assert.Equal(external, File.GetLastWriteTimeUtc(path));
        Assert.Equal(edit.Bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void M01_Invalid_timestamp_does_not_replace_live_file_or_leave_a_temporary_copy()
    {
        var path = _installation.AddonListPath;
        var token = TestContext.Current.CancellationToken;
        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, token);
        Assert.True(applied.Success, applied.Error);
        var written = File.GetLastWriteTimeUtc(path);
        var journal = AddonListApplier.ReadJournal(applied.JournalPath!)!;
        File.WriteAllText(applied.JournalPath!, System.Text.Json.JsonSerializer.Serialize(
            journal with { BeforeLastWriteUtcTicks = long.MaxValue }));
        var undo = applier.Revert(applied.JournalPath!, token);
        Assert.False(undo.Success);
        Assert.Equal(applied.AfterSha256, TargetSha());
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Directory.EnumerateFiles(_installation.GameDataRoot, "*.tmp"));
    }

    [Fact]
    public void No_change_is_a_noop_success()
    {
        var edit = MakeEdit(("a.vpk", false));   // 已经是 0
        Assert.False(edit.Changed);

        var result = new AddonListApplier(_workDir).Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains(result.Log, l => l.Contains("没有变化"));
    }

    [Fact]
    public void Locked_target_causes_failure_and_rollback()
    {
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var edit = MakeEdit(("a.vpk", true));

        // FileShare.Read：允许读快照，但禁止替换/删除 —— 让失败落在「原子替换」阶段
        using (var hold = new FileStream(
                   _installation.AddonListPath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.Read))
        {
            var result = new AddonListApplier(_workDir).Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.NotNull(result.Error);
            Assert.True(result.RolledBack, "替换失败后必须尝试回滚");
            Assert.Equal(ApplyStage.StagedVerified, result.Stage);
        }

        // 释放后，文件仍是原始内容
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Fact]
    public void Fully_locked_target_fails_before_snapshot()
    {
        var edit = MakeEdit(("a.vpk", true));

        // FileShare.None：连快照都读不了，应在 prepared 阶段就拒绝
        using (var hold = new FileStream(
                   _installation.AddonListPath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.None))
        {
            var result = new AddonListApplier(_workDir).Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Equal(ApplyStage.Prepared, result.Stage);
            Assert.Contains("读取原文件失败", result.Error);
        }
    }

    [Fact]
    public void Missing_target_is_created_and_revert_deletes_it()
    {
        File.Delete(_installation.AddonListPath);

        // 文件不存在时编辑器不会凭空创建；这里直接构造一份内容来测写入路径
        var adminContent = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n}\n";
        var bytes = new UTF8Encoding(false).GetBytes(adminContent);
        var edit = new AddonEditResult
        {
            Changed = true,
            Text = adminContent,
            Bytes = bytes,
            Changes = Array.Empty<AddonChange>(),
            NewSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
        };

        var applier = new AddonListApplier(_workDir);
        var result = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(_installation.AddonListPath));

        var journal = AddonListApplier.ReadJournal(result.JournalPath!);
        Assert.False(journal!.BeforeExists);

        var reverted = applier.Revert(result.JournalPath!, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(reverted.Success);
        Assert.False(File.Exists(_installation.AddonListPath));
    }

    [Fact]
    public void Game_running_blocks_apply_by_default()
    {
        // 本机 L4D2 不一定在跑，所以只验证「参数为 true 时会做检查」这条路径存在
        // 并且当进程不存在时不会误拦。
        var edit = MakeEdit(("a.vpk", true));
        var applier = new AddonListApplier(_workDir);

        var gameRunning = L4D2Mods.Infrastructure.Steam.SteamLocator.IsProcessRunning("left4dead2");
        var result = applier.Apply(_installation, edit, requireGameStopped: true, cancellationToken: TestContext.Current.CancellationToken);

        if (gameRunning)
        {
            Assert.False(result.Success);
            Assert.Contains("游戏正在运行", result.Error);
        }
        else
        {
            Assert.True(result.Success, result.Error);
        }
    }

    [Fact]
    public void Journal_of_missing_file_fails_cleanly()
    {
        var result = new AddonListApplier(_workDir).Revert(Path.Combine(_workDir, "nope.json"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("journal 不存在", result.Error);
    }

    [Fact]
    public void Apply_refuses_to_write_when_shared_config_lock_is_held()
    {
        var edit = MakeEdit(("a.vpk", true));
        var applier = new AddonListApplier(_workDir);
        using (var other = WriteLock.TryAcquire(Path.Combine(_workDir, "addonlist"), "another-manager"))
        {
            Assert.True(other.IsHeld);
            var blocked = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(blocked.Success);
            Assert.Equal(ApplyStage.Prepared, blocked.Stage);
            Assert.Contains("另一个进程", blocked.Error);
        }

        var afterLock = applier.Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(afterLock.Success, afterLock.Error);
    }

    [Fact]
    public void Apply_refuses_edits_that_carry_safety_warnings()
    {
        var beforBytes = File.ReadAllBytes(_installation.AddonListPath);
        var text = "\"AddonList\"\n{\n\t\"a.vpk\"\t\t\"1\"\n}\n";
        var bytes = new UTF8Encoding(false).GetBytes(text);
        var edit = new AddonEditResult
        {
            Changed = true,
            Text = text,
            Bytes = bytes,
            Changes = Array.Empty<AddonChange>(),
            NewSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            Warnings = new[] { "配置文件存在未解决的解析问题，拒绝自动改写" },
        };

        var result = new AddonListApplier(_workDir).Apply(_installation, edit, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("无法安全编辑", result.Error);
        Assert.Equal(beforBytes, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Fact]
    public void Revert_accepts_journal_left_in_config_written_stage()
    {
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var applier = new AddonListApplier(_workDir);
        var applied = applier.Apply(_installation, MakeEdit(("a.vpk", true)), requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);

        var journalPath = applied.JournalPath!;
        var journalText = File.ReadAllText(journalPath);
        var changed = journalText.Replace($"\"Stage\": \"{ApplyStage.Verified}\"", $"\"Stage\": \"{ApplyStage.ConfigWritten}\"");
        Assert.NotEqual(journalText, changed);
        File.WriteAllText(journalPath, changed);

        var reverted = applier.Revert(journalPath, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(reverted.Success, reverted.Error);
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Fact]
    public void No_op_does_not_offer_a_nonexistent_undo_journal()
    {
        var result = new AddonListApplier(_workDir).Apply(_installation, MakeEdit(("a.vpk", false)), false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Null(result.JournalPath);
    }

    [Fact]
    public void Cancelled_apply_preserves_original_and_creates_no_journal()
    {
        var original = File.ReadAllBytes(_installation.AddonListPath);
        var result = new AddonListApplier(_workDir).Apply(_installation, MakeEdit(("a.vpk", true)), false, new CancellationToken(true));
        Assert.False(result.Success);
        Assert.Equal(original, File.ReadAllBytes(_installation.AddonListPath));
        Assert.False(File.Exists(result.JournalPath));
    }

    [Fact]
    public void Cancelled_revert_leaves_written_bytes_and_undo_available()
    {
        var applier = new AddonListApplier(_workDir);
        var result = applier.Apply(_installation, MakeEdit(("a.vpk", true)), false, cancellationToken: TestContext.Current.CancellationToken);
        var written = File.ReadAllBytes(_installation.AddonListPath);
        Assert.False(applier.Revert(result.JournalPath!, new CancellationToken(true)).Success);
        Assert.Equal(written, File.ReadAllBytes(_installation.AddonListPath));
        Assert.True(applier.Revert(result.JournalPath!, cancellationToken: TestContext.Current.CancellationToken).Success);
    }

    [Theory]
    [InlineData("\"AddonList\"\n{\n\"a.vpk\" \"0\"\n}\n")]
    [InlineData("\"AddonList\"\n{\n\"a.vpk\" \"1\"\n")]
    public void Matching_hash_does_not_make_incomplete_or_wrong_config_valid(string staged)
    {
        var before = File.ReadAllBytes(_installation.AddonListPath);
        var bytes = Encoding.UTF8.GetBytes(staged);
        var edit = MakeEdit(("a.vpk", true)) with
        {
            Bytes = bytes, Text = staged,
            NewSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
        };
        var result = new AddonListApplier(_workDir).Apply(_installation, edit, false, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_installation.GameDataRoot, "*.tmp"));
    }
}
