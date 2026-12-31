using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class LibraryAuditRegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-audit-");
    private readonly GameInstallation _game;
    private readonly string _work;
    private readonly string _source;
    private readonly SafehousePluginService _plugin;
    private readonly OperationRecoveryService _recovery;
    private string Config => _game.AddonListPath;
    private string Vmt => Path.Combine(_game.AddonsRoot, SafehousePluginService.VmtFixPatchFileName);
    private string Output => Path.Combine(_game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "01.vpk");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public LibraryAuditRegressionTests()
    {
        _game = new GameInstallation
        {
            InstallRoot = _root.FullName, SteamLibraryRoot = _root.FullName, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), IsUsable = true, ManifestValid = true,
        };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        _source = Path.Combine(_game.AddonsRoot, "source.vpk");
        VpkPatchWriter.WriteVpk1(_source, new Dictionary<string, byte[]>
        {
            ["materials/models/sample.vmt"] = "LightmappedGeneric\n{ $basetexture sample }\n"u8.ToArray(),
        });
        File.WriteAllText(Config, "\"AddonList\"\r\n{\r\n\t\"source.vpk\" \"1\" // preserve me\r\n}\r\n", Encoding.Unicode);
        var otherRoot = Environment.GetEnvironmentVariable("L4D2MODS_TEST_OTHER_VOLUME");
        if (!string.IsNullOrWhiteSpace(otherRoot))
        {
            Assert.True(Directory.Exists(otherRoot));
            Assert.NotEqual(Path.GetPathRoot(_root.FullName), Path.GetPathRoot(Path.GetFullPath(otherRoot)));
        }
        _work = string.IsNullOrWhiteSpace(otherRoot)
            ? Path.Combine(_root.FullName, "data")
            : Path.Combine(Path.GetFullPath(otherRoot), _root.Name + "-data");
        Assert.False(Directory.Exists(_work));
        Directory.CreateDirectory(_work);
        _plugin = new SafehousePluginService(_work);
        _recovery = new OperationRecoveryService(_work);
    }

    public void Dispose()
    {
        static void Clean(DirectoryInfo root)
        {
            Assert.Null(root.LinkTarget);
            Assert.DoesNotContain(root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories),
                f => f.Attributes.HasFlag(FileAttributes.ReparsePoint));
            root.Delete(recursive: true);
        }
        if (Path.GetFileName(_work) == _root.Name + "-data") Clean(new DirectoryInfo(_work));
        Clean(_root);
    }

    private AddonEditResult SetSource(bool enabled) => new AddonListEditor().Compute(
        new AddonListReader().Read(Config), new Dictionary<string, bool> { ["source.vpk"] = enabled });
    private RecoveryCandidate OnlyItem() => Assert.Single(_recovery.InspectReadOnly(_game).ActionableItems);
    private PluginOperationResult Install() => _plugin.InstallVmtFixMod(_game, [_source], false);
    private PluginOperationResult Remove() => _plugin.RemoveVmtFixMod(_game, false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Interrupted_legacy_workshop_cleanup_keeps_standalone_backups_but_cleans_real_volumes(bool standalone)
    {
        var dir = _game.WorkshopAddonsRoot;
        var member = Path.Combine(dir, "55000001_001.vpk");
        if (standalone)
        {
            File.Copy(_source, member);
            File.WriteAllText(Config, "\"AddonList\"\n{\n\t\"workshop\\55000001_001.vpk\" \"1\"\n}\n");
        }
        else SplitVpkFixture.Write(Path.Combine(dir, "55000001_dir.vpk"));

        var config = File.ReadAllBytes(Config);
        var bytes = File.ReadAllBytes(member);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config), new Dictionary<string, bool>());
        using (var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.WorkshopCleanup, false))
        {
            // 3.5.5 could include this sibling in the removal set based on its name alone.
            tx.Remove(member, LibraryStamp.Read(member)!);
            Assert.Throws<IOException>(() => tx.Commit(edit, Token, checkpoint: step =>
            {
                if (step == LibraryStep.Committed) throw new IOException("Interrupted before cleanup");
            }));
        }

        var backup = Assert.Single(Directory.GetFiles(dir, "*-old.tmp"));
        Assert.Equal(bytes, File.ReadAllBytes(backup));
        var item = OnlyItem();
        if (standalone)
        {
            Assert.False(item.CanAutoRecover);
            Assert.Contains("55000001_001.vpk", item.Detail);
            Assert.Contains(Path.GetFileName(backup), item.Detail);
            Assert.False(_recovery.Recover(_game, item with { Status = RecoveryItemStatus.CleanupOnly }, false).Success);
            Assert.Equal(bytes, File.ReadAllBytes(backup));
            Assert.False(File.Exists(member));
            File.Move(backup, member); // The user verified and restored the file manually.
            item = OnlyItem();
        }

        Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
        Assert.True(_recovery.Recover(_game, item, false).Success);
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.False(File.Exists(backup));
        if (standalone) Assert.Equal(bytes, File.ReadAllBytes(member));
        Assert.Equal(config, File.ReadAllBytes(Config));
    }

    private string LeaveCommittedRecord(bool lockJournal)
    {
        File.WriteAllText(Output, "before");
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "generated"), LibraryStamp.Read(Output));
        FileStream? held = null;
        try
        {
            var result = tx.Commit(SetSource(false), Token, checkpoint: step =>
            {
                if (step != LibraryStep.Committed) return;
                var file = lockJournal
                    ? Assert.Single(Directory.GetFiles(Path.Combine(_work, "library-journal"), "*.json", SearchOption.AllDirectories))
                    : Assert.Single(Directory.GetFiles(_game.AddonsRoot, "*-old.tmp"));
                held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
            Assert.True(result.Success);
            Assert.NotNull(tx.CleanupWarning);
        }
        finally { held?.Dispose(); }
        Assert.True(new AddonListApplier(_work).Apply(_game, SetSource(true), false, Token).Success);
        return tx.Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Committed_cleanup_can_follow_later_user_changes_and_a_new_operation(bool lockJournal)
    {
        var id = LeaveCommittedRecord(lockJournal);
        File.WriteAllText(Output, "now owned by player");
        var config = File.ReadAllBytes(Config);
        var item = OnlyItem();
        Assert.Equal(id, item.OperationId);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
        Assert.True(Install().Success);
        var afterInstall = File.ReadAllBytes(Config);
        Assert.True(_recovery.Recover(_game, item, false).Success);
        Assert.Equal(afterInstall, File.ReadAllBytes(Config));
        Assert.Equal("now owned by player", File.ReadAllText(Output));
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.True(Remove().Success);
        Assert.Equal(config, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Same_bytes_replacement_of_a_committed_backup_is_preserved_without_blocking_a_new_transaction()
    {
        LeaveCommittedRecord(false);
        var item = OnlyItem();
        var old = Assert.Single(Directory.GetFiles(_game.AddonsRoot, "*-old.tmp"));
        File.Move(old, old + ".saved");
        File.Copy(old + ".saved", old);
        Assert.False(_recovery.Recover(_game, item, false).Success);
        var changed = OnlyItem();
        Assert.False(changed.CanAutoRecover);
        Assert.Equal("before", File.ReadAllText(old));
        Assert.True(Install().Success);
        Assert.Equal("before", File.ReadAllText(old));
        File.Move(old, old + ".user");
        Assert.True(_recovery.Recover(_game, OnlyItem(), false).Success);
        Assert.Equal("generated", File.ReadAllText(Output));
    }

    [Fact]
    public void Occupied_plugin_cannot_be_changed_and_retries_restore_the_original_config()
    {
        var original = File.ReadAllBytes(Config);
        Assert.True(Install().Success);
        var active = File.ReadAllBytes(Config);
        var patch = File.ReadAllBytes(Vmt);
        using (File.Open(Vmt, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(Install().Success);
            Assert.Equal(active, File.ReadAllBytes(Config));
            Assert.False(Remove().Success);
            Assert.Equal(active, File.ReadAllBytes(Config));
            Assert.Equal(patch, File.ReadAllBytes(Vmt));
        }
        Assert.True(Install().Success);
        Assert.True(Remove().Success);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Vmt));
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void User_owned_vpk_is_not_replaced_or_removed_by_plugin_actions()
    {
        File.WriteAllText(Vmt, "personal");
        var original = File.ReadAllBytes(Config);
        Assert.False(Install().Success);
        Assert.False(Remove().Success);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Equal("personal", File.ReadAllText(Vmt));
    }

    [Fact]
    public void Replacing_the_installed_plugin_with_a_copy_invalidates_ownership()
    {
        Assert.True(Install().Success);
        var original = File.ReadAllBytes(Config);
        File.Move(Vmt, Vmt + ".saved");
        File.Copy(Vmt + ".saved", Vmt);
        Assert.False(Remove().Success);
        Assert.False(Install().Success);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Equal(File.ReadAllBytes(Vmt + ".saved"), File.ReadAllBytes(Vmt));
    }

    [Fact]
    public void Prior_committed_journal_does_not_block_a_real_bundle_rebuild()
    {
        LeaveCommittedRecord(true);
        File.Delete(Output);
        foreach (var key in new[] { "alpha", "beta" })
            VpkPatchWriter.WriteVpk1(Path.Combine(_game.AddonsRoot, key + ".vpk"),
                new Dictionary<string, byte[]> { [$"sound/{key}.wav"] = [1, 2, 3] });
        File.WriteAllText(Config, "\"AddonList\"\r\n{\r\n\"alpha.vpk\" \"1\"\r\n\"beta.vpk\" \"1\"\r\n}\r\n");
        var bundles = new VpkBundleService(_work);
        var rebuilt = bundles.BuildBundles(_game, false, cancellationToken: Token);
        Assert.True(rebuilt.Success, rebuilt.Error);
        var files = new[] { Config, Output, bundles.ResolveManifestPath(_game) }.ToDictionary(f => f, File.ReadAllBytes);
        Assert.True(_recovery.Recover(_game, OnlyItem(), false).Success);
        foreach (var pair in files) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        Assert.True(bundles.RemoveBundles(_game, false).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Vmt_failure_after_configuration_write_restores_patch_and_ownership(bool removing)
    {
        if (removing) Assert.True(Install().Success);
        var manifest = _plugin.ResolveVmtManifestPath(_game);
        var files = new[] { Config, Vmt, manifest }.ToDictionary(f => f, f => File.Exists(f) ? File.ReadAllBytes(f) : null);
        var interrupted = false;
        var service = new SafehousePluginService(_work)
        {
            VmtCheckpoint = step =>
            {
                if (step != LibraryStep.ManifestApplied) return;
                interrupted = true;
                throw new IOException("test interruption");
            },
        };
        var result = removing ? service.RemoveVmtFixMod(_game, false) : service.InstallVmtFixMod(_game, [_source], false);
        Assert.True(interrupted);
        Assert.False(result.Success);
        foreach (var (file, bytes) in files)
        {
            if (bytes is null) Assert.False(File.Exists(file));
            else Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void Vmt_external_edit_before_commit_blocks_recovery_until_corrected()
    {
        var baseline = File.ReadAllBytes(Config);
        byte[]? expected = null;
        var service = new SafehousePluginService(_work)
        {
            VmtCheckpoint = step =>
            {
                if (step != LibraryStep.ManifestApplied) return;
                expected = File.ReadAllBytes(Vmt);
                File.AppendAllText(Vmt, "external");
            },
        };
        Assert.False(service.InstallVmtFixMod(_game, [_source], false).Success);
        var manual = OnlyItem();
        Assert.Equal(RecoveryItemStatus.ExternalModified, manual.Status);
        Assert.False(_recovery.Recover(_game, manual, false).Success);
        Assert.False(Install().Success);
        Assert.True(File.ReadAllBytes(Vmt).AsSpan().EndsWith("external"u8));
        File.WriteAllBytes(Vmt, Assert.IsType<byte[]>(expected));
        var candidate = OnlyItem();
        Assert.True(_recovery.Recover(_game, candidate, false).Success);
        Assert.False(File.Exists(Vmt));
        Assert.False(File.Exists(_plugin.ResolveVmtManifestPath(_game)));
        Assert.Equal(baseline, File.ReadAllBytes(Config));
        Assert.True(Install().Success);
    }

    [Fact]
    public void A_legacy_vmt_without_record_requires_identical_regeneration()
    {
        Assert.True(Install().Success);
        var manifest = _plugin.ResolveVmtManifestPath(_game);
        File.Delete(manifest);
        var bytes = File.ReadAllBytes(Vmt);
        File.AppendAllText(Vmt, "manual");
        Assert.False(Remove().Success);
        Assert.True(File.ReadAllBytes(Vmt).AsSpan().EndsWith("manual"u8));
        File.WriteAllBytes(Vmt, bytes);
        Assert.True(Remove().Success);
        Assert.False(File.Exists(Vmt));
    }

    private ApplyJournal LeaveVerifiedBackup()
    {
        FileStream? locked = null;
        try
        {
            var applier = new AddonListApplier(_work)
            {
                BeforeJournalFlush = stage =>
                {
                    if (stage != ApplyStage.ConfigWritten) return;
                    var name = Assert.Single(Directory.GetFiles(_game.GameDataRoot, ".l4d2mods-*.bak"));
                    locked = File.Open(name, FileMode.Open, FileAccess.Read, FileShare.Read);
                },
            };
            var result = applier.Apply(_game, SetSource(false), false, Token);
            Assert.True(result.Success, result.Error);
            var journal = Assert.IsType<ApplyJournal>(AddonListApplier.ReadJournal(result.JournalPath!));
            Assert.NotNull(journal.BeforeFileIdentity);
            Assert.True(File.Exists(journal.ReplaceBackupPath));
            return journal;
        }
        finally { locked?.Dispose(); }
    }

    [Fact]
    public void Verified_backup_cleanup_retains_user_changes_unrelated_baks_and_undo_snapshot()
    {
        var before = File.ReadAllBytes(Config);
        var record = LeaveVerifiedBackup();
        var unrelated = Path.Combine(_game.GameDataRoot, ".l4d2mods-personal.bak");
        File.WriteAllBytes(unrelated, before);
        File.AppendAllText(Config, "// my new changes", Encoding.Unicode);
        var current = File.ReadAllBytes(Config);
        var item = OnlyItem();
        Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
        var clean = _recovery.Recover(_game, item, false);
        Assert.True(clean.Success, clean.Message);
        Assert.False(clean.ChangedTargetFiles);
        Assert.True(clean.CleanedUpArtifacts);
        Assert.False(File.Exists(record.ReplaceBackupPath));
        Assert.Equal(before, File.ReadAllBytes(unrelated));
        Assert.Equal(before, File.ReadAllBytes(record.SnapshotPath!));
        Assert.Equal(current, File.ReadAllBytes(Config));
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("copy")]
    [InlineData("snapshot")]
    public void Backup_cleanup_rechecks_both_files_after_approval(string damage)
    {
        var record = LeaveVerifiedBackup();
        var backup = record.ReplaceBackupPath!;
        var config = File.ReadAllBytes(Config);
        var item = OnlyItem();
        Assert.True(item.CanAutoRecover, item.Detail);
        if (damage == "copy")
        {
            File.Move(backup, backup + ".original");
            File.Copy(backup + ".original", backup);
        }
        else File.AppendAllText(damage == "snapshot" ? record.SnapshotPath! : backup, "changed");
        var data = File.ReadAllBytes(backup);
        Assert.False(_recovery.Recover(_game, item, false).Success);
        Assert.False(OnlyItem().CanAutoRecover);
        Assert.Equal(data, File.ReadAllBytes(backup));
        Assert.Equal(config, File.ReadAllBytes(Config));
    }

    [Fact]
    public void A_preexisting_backup_cannot_be_overwritten_or_scheduled_for_cleanup()
    {
        var applier = new AddonListApplier(_work);
        var backup = Path.Combine(_game.GameDataRoot, ".l4d2mods-fixed.bak");
        File.WriteAllText(backup, "mine");
        var config = File.ReadAllBytes(Config);
        using (var gate = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_work), "test"))
        {
            Assert.True(gate.IsHeld);
            var result = applier.ApplyWithLockHeld(_game, SetSource(false), false, Token, "fixed");
            Assert.False(result.Success);
        }
        _recovery.RecoverAllSafe(_game, false);
        Assert.Equal("mine", File.ReadAllText(backup));
        Assert.Empty(_recovery.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(config, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Committed_journal_replacement_invalidates_review_even_for_an_identical_copy()
    {
        LeaveCommittedRecord(true);
        var item = OnlyItem();
        File.Move(item.JournalPath, item.JournalPath + ".prior");
        File.Copy(item.JournalPath + ".prior", item.JournalPath);
        Assert.False(_recovery.Recover(_game, item, false).Success);
        Assert.True(File.Exists(item.JournalPath));
        Assert.True(_recovery.Recover(_game, OnlyItem(), false).Success);
        Assert.True(File.Exists(item.JournalPath + ".prior"));
    }

    [Fact]
    public void An_incomplete_or_damaged_plan_blocks_the_next_transaction_without_deleting_evidence()
    {
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false);
        tx.Stage(Path.Combine(_game.AddonsRoot, "test.vpk"), p => File.WriteAllText(p, "staged"));
        var config = File.ReadAllBytes(Config);
        Assert.Throws<IOException>(() => tx.Commit(SetSource(false), Token, checkpoint: stage =>
        {
            if (stage == LibraryStep.Prepared) throw new IOException("interrupted before placement");
        }));

        var pending = OnlyItem();
        Assert.False(Install().Success);
        var staged = Assert.Single(Directory.GetFiles(_game.AddonsRoot, "*-new.tmp"));
        File.WriteAllText(pending.JournalPath, "{");
        Assert.False(Install().Success);
        Assert.False(OnlyItem().CanAutoRecover);
        Assert.False(_recovery.Recover(_game, pending, false).Success);
        Assert.Equal("staged", File.ReadAllText(staged));
        Assert.Equal("{", File.ReadAllText(pending.JournalPath));
        Assert.False(File.Exists(Vmt));
        Assert.Equal(config, File.ReadAllBytes(Config));
    }
}
