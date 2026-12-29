using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6TransactionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rc6-library-");
    private readonly GameInstallation _game;
    private readonly string _work;
    private readonly AddonListApplier _applier;
    private readonly OperationRecoveryService _recovery;
    private string Target => _game.AddonListPath;
    private string Source => Path.Combine(_game.AddonsRoot, "a.vpk");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public Rc6TransactionTests()
    {
        _work = _root.CreateSubdirectory("data").FullName;
        _game = CreateGame(_root.CreateSubdirectory("game").FullName);
        _applier = new AddonListApplier(_work);
        _recovery = new OperationRecoveryService(_work);
        VpkPatchWriter.WriteVpk1(Source, new Dictionary<string, byte[]>
        {
            ["materials/models/rc6.vmt"] = "LightmappedGeneric\n{ $basetexture sample }\n"u8.ToArray(),
        });
    }

    private static GameInstallation CreateGame(string root)
    {
        var game = new GameInstallation
        {
            SteamLibraryRoot = root, InstallRoot = root, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(root, "left4dead2"), IsUsable = true, ManifestValid = true,
        };
        Directory.CreateDirectory(game.WorkshopAddonsRoot);
        File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"a.vpk\" \"1\"\n\"b.vpk\" \"1\"\n}\n");
        return game;
    }

    public void Dispose()
    {
        Assert.Null(_root.LinkTarget);
        Assert.DoesNotContain(_root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories),
            f => f.Attributes.HasFlag(FileAttributes.ReparsePoint));
        _root.Delete(recursive: true);
    }

    private static AddonEditResult DisableB(GameInstallation game) => new AddonListEditor().Compute(
        new AddonListReader().Read(game.AddonListPath), new Dictionary<string, bool> { ["b.vpk"] = false });

    private RecoveryCandidate InterruptVmt(bool removing, LibraryStep at)
    {
        if (removing) Assert.True(new SafehousePluginService(_work).InstallVmtFixMod(_game, [Source], false).Success);
        FileStream? held = null;
        var service = new SafehousePluginService(_work)
        {
            VmtCheckpoint = step =>
            {
                if (step != at) return;
                // 阻止进程内回滚，释放占用后使用正常启动恢复入口。
                var path = Assert.Single(Directory.GetFiles(Path.Combine(_work, "library-journal"), "*.json", SearchOption.AllDirectories));
                held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                throw new IOException("interrupted");
            },
        };
        try
        {
            var result = removing ? service.RemoveVmtFixMod(_game, false) : service.InstallVmtFixMod(_game, [Source], false);
            Assert.False(result.Success);
            Assert.NotNull(held);
        }
        finally { held?.Dispose(); }
        var pending = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(at.ToString(), pending.Stage);
        return pending;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void R02_Pending_install_or_removal_protects_config_and_allows_its_own_recovery(bool removing, bool manifest)
    {
        var item = InterruptVmt(removing, manifest ? LibraryStep.ManifestApplied : LibraryStep.ConfigApplied);
        Assert.Equal(RecoveryItemStatus.Recoverable, item.Status);
        var bytes = File.ReadAllBytes(Target);
        var plan = File.ReadAllBytes(item.JournalPath);
        var edit = DisableB(_game);
        var order = new AddonListEditor().ComputeReorder(new AddonListReader().Read(Target), ["b.vpk", "a.vpk"]);
        Assert.True(order.Changed);
        Assert.False(_applier.Apply(_game, edit, false, Token).Success);
        Assert.False(_applier.Apply(_game, order, false, Token).Success);
        Assert.False(_applier.Revert(item.ChildConfigJournalPath!, Token, Target).Success);
        using (var import = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false))
        {
            import.Stage(Path.Combine(_game.AddonsRoot, "new.vpk"), path => File.WriteAllText(path, "fixture"));
            Assert.Throws<IOException>(() => import.Commit(edit, Token));
        }
        Assert.False(File.Exists(Path.Combine(_game.AddonsRoot, "new.vpk")));
        Assert.Equal(bytes, File.ReadAllBytes(Target));
        Assert.Equal(plan, File.ReadAllBytes(item.JournalPath));
        var other = CreateGame(_root.CreateSubdirectory("other").FullName);
        Assert.True(_applier.Apply(other, DisableB(other), false, Token).Success);
        Assert.True(_recovery.Recover(_game, item, false).Success);
        Assert.Equal(removing, new SafehousePluginService(_work).IsVmtFixInstalled(_game));
        Assert.True(_applier.Apply(_game, DisableB(_game), false, Token).Success);
    }

    [Fact]
    public void R02_Committed_residue_does_not_block_a_new_apply_or_undo()
    {
        var item = InterruptVmt(false, LibraryStep.Committed);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
        var before = File.ReadAllBytes(Target);
        var result = _applier.Apply(_game, DisableB(_game), false, Token);
        Assert.True(result.Success, result.Error);
        Assert.True(_applier.Revert(result.JournalPath!, Token, Target).Success);
        Assert.True(_recovery.Recover(_game, item, false).Success);
        Assert.Equal(before, File.ReadAllBytes(Target));
    }

    [Fact]
    public void R02_Only_the_live_parent_can_write_its_child_config()
    {
        var before = File.ReadAllBytes(Target);
        var plugin = new SafehousePluginService(_work)
        {
            VmtCheckpoint = step =>
            {
                if (step != LibraryStep.FilesPlaced) return;
                var plan = Assert.Single(Directory.GetFiles(Path.Combine(_work, "library-journal"), "*.json", SearchOption.AllDirectories));
                File.Move(plan, plan + ".saved");
                File.Copy(plan + ".saved", plan);
            },
        };
        Assert.False(plugin.InstallVmtFixMod(_game, [Source], false).Success);
        Assert.Equal(before, File.ReadAllBytes(Target));
        Assert.Empty(Directory.GetFiles(_work, "library-*.json", SearchOption.AllDirectories));
        var item = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, item.Status);
        Assert.True(_recovery.Recover(_game, item, false).Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R11_Recreated_path_after_success_is_never_cleanup_authority(bool sameBytes)
    {
        var edit = DisableB(_game);
        var result = _applier.Apply(_game, edit, false, Token);
        Assert.True(result.Success, result.Error);
        var journal = AddonListApplier.ReadJournal(result.JournalPath!)!;
        var staged = journal.StagedPath!;
        var foreign = sameBytes ? edit.Bytes : "personal"u8.ToArray();
        File.WriteAllBytes(staged, foreign);
        var item = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, item.Status);
        Assert.False(_recovery.Recover(_game, item, false).Success);
        Assert.Equal(0, _recovery.RecoverAllSafe(_game, false).Attempted);
        Assert.Equal(foreign, File.ReadAllBytes(staged));
        Assert.Equal(edit.Bytes, File.ReadAllBytes(Target));
        var undo = _applier.Revert(result.JournalPath!, Token, Target);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(foreign, File.ReadAllBytes(staged));
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("copied")]
    [InlineData("legacy")]
    [InlineData("after-review")]
    [InlineData("original")]
    public void R11_Only_the_original_unchanged_file_may_be_removed(string mode)
    {
        var before = File.ReadAllBytes(Target);
        FileStream? holder = null;
        ApplyResult failed;
        try
        {
            var applier = new AddonListApplier(_work)
            {
                BeforeJournalFlush = stage =>
                {
                    if (stage != ApplyStage.StagedVerified) return;
                    holder = File.Open(Assert.Single(Directory.GetFiles(_game.GameDataRoot, "*.tmp")),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new IOException("journal failure");
                },
            };
            failed = applier.Apply(_game, DisableB(_game), false, Token);
        }
        finally { holder?.Dispose(); }
        Assert.False(failed.Success);
        var journal = AddonListApplier.ReadJournal(failed.JournalPath!)!;
        var staged = journal.StagedPath!;
        Assert.NotNull(journal.StagedFileIdentity);
        Assert.True(File.Exists(staged));
        if (mode == "legacy")
            File.WriteAllText(failed.JournalPath!, System.Text.Json.JsonSerializer.Serialize(journal with { StagedFileIdentity = null }));
        if (mode == "edited") File.AppendAllText(staged, "external");
        static void Replace(string path)
        {
            File.Move(path, path + ".saved");
            File.Copy(path + ".saved", path);
        }
        if (mode == "copied") Replace(staged);
        var item = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(mode is "original" or "after-review", item.CanAutoRecover);
        if (mode == "after-review") Replace(staged);
        var content = File.ReadAllBytes(staged);
        var result = _recovery.Recover(_game, item, false);
        Assert.Equal(mode == "original", result.Success);
        Assert.Equal(mode == "original", result.CleanedUpArtifacts);
        if (mode == "original") Assert.False(File.Exists(staged));
        else Assert.Equal(content, File.ReadAllBytes(staged));
        Assert.Equal(before, File.ReadAllBytes(Target));
    }

    [Fact]
    public void R11_Replacing_staged_bytes_before_promotion_blocks_write_and_preserves_both_files()
    {
        var before = File.ReadAllBytes(Target);
        var edit = DisableB(_game);
        var applier = new AddonListApplier(_work)
        {
            BeforeJournalFlush = stage =>
            {
                if (stage != ApplyStage.StagedVerified) return;
                var path = Assert.Single(Directory.GetFiles(_game.GameDataRoot, "*.tmp"));
                File.Move(path, path + ".saved");
                File.Copy(path + ".saved", path);
            },
        };
        var result = applier.Apply(_game, edit, false, Token);
        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(Target));
        var temp = Assert.Single(Directory.GetFiles(_game.GameDataRoot, "*.tmp"));
        Assert.Equal(edit.Bytes, File.ReadAllBytes(temp));
        Assert.Equal(edit.Bytes, File.ReadAllBytes(temp + ".saved"));
    }

    [Theory]
    [InlineData("wrong-kind")]
    [InlineData("wrong-folder")]
    [InlineData("invalid-digest")]
    [InlineData("duplicate-target")]
    [InlineData("duplicate-kind")]
    public void R12_Committed_but_invalid_plan_blocks_writes_until_corrected(string damage)
    {
        var item = InterruptVmt(false, LibraryStep.Committed);
        var original = File.ReadAllBytes(item.JournalPath);
        var plan = System.Text.Json.JsonSerializer.Deserialize<LibraryJournal>(original)!;
        var patch = Assert.Single(plan.Changes, entry => entry.Key == SafehousePluginService.VmtFixPatchFileName);
        var invalid = damage switch
        {
            "wrong-kind" => patch with { Key = "a.vpk" },
            "wrong-folder" => patch with { Key = "workshop/" + patch.Key },
            "invalid-digest" => patch with { After = patch.After! with { Digest = new string('X', 64) } },
            _ => patch with { Key = "@manifest" },
        };
        plan.Changes[plan.Changes.IndexOf(patch)] = invalid;
        var corrupted = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(plan);
        if (damage == "duplicate-kind")
            corrupted = System.Text.Encoding.UTF8.GetBytes("{\"Kind\":0," + System.Text.Encoding.UTF8.GetString(original)[1..]);
        File.WriteAllBytes(item.JournalPath, corrupted);
        var files = new[] { Target, Source, Path.Combine(_game.AddonsRoot, patch.Key),
            new SafehousePluginService(_work).ResolveVmtManifestPath(_game) }.ToDictionary(p => p, File.ReadAllBytes);
        var manual = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, manual.Status);
        Assert.False(_recovery.Recover(_game, item, false).Success);
        Assert.False(_applier.Apply(_game, DisableB(_game), false, Token).Success);
        Assert.False(new SafehousePluginService(_work).RemoveVmtFixMod(_game, false).Success);
        Assert.Equal(corrupted, File.ReadAllBytes(item.JournalPath));
        foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));

        File.WriteAllBytes(item.JournalPath, original);
        Assert.True(new SafehousePluginService(_work).RemoveVmtFixMod(_game, false).Success);
        var after = File.ReadAllBytes(Target);
        var clean = Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, clean.Status);
        Assert.True(_recovery.Recover(_game, clean, false).Success);
        Assert.Equal(after, File.ReadAllBytes(Target));
    }
}
