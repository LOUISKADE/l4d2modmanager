using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

// Without an alternate root, run identical fault scenarios on the default scratch volume.
// For actual cross-volume tests, set L4D2MODS_TEST_OTHER_VOLUME to an existing directory on a different drive.
public sealed class CrossVolumeRecoveryTests : IDisposable
{
    private readonly string _id = "safehouse-volume-" + Guid.NewGuid().ToString("N");
    private readonly string _first;
    private readonly string _second;
    private readonly bool _crossVolume;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public CrossVolumeRecoveryTests()
    {
        var alternate = Environment.GetEnvironmentVariable("L4D2MODS_TEST_OTHER_VOLUME");
        _crossVolume = !string.IsNullOrWhiteSpace(alternate);
        var root = Path.GetFullPath(Path.GetTempPath());
        var other = _crossVolume ? Path.GetFullPath(alternate!) : root;
        if (_crossVolume)
        {
            Assert.True(Directory.Exists(other), "The alternate test root must already exist.");
            Assert.NotEqual(DiskSpaceEstimator.GetCanonicalVolumeRoot(root), DiskSpaceEstimator.GetCanonicalVolumeRoot(other));
        }
        _first = Path.Combine(root, _id + "-a");
        _second = Path.Combine(other, _id + "-b");
        Assert.False(Directory.Exists(_first));
        Assert.False(Directory.Exists(_second));
        Directory.CreateDirectory(_first);
        Directory.CreateDirectory(_second);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _first, _second })
        {
            var dir = new DirectoryInfo(path);
            Assert.True(dir.Name == _id + "-a" || dir.Name == _id + "-b");
            Assert.Null(dir.LinkTarget);
            Assert.DoesNotContain(dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories),
                item => item.Attributes.HasFlag(FileAttributes.ReparsePoint));
            dir.Delete(recursive: true);
        }
    }

    private static GameInstallation Game(string root)
    {
        var game = new GameInstallation
        {
            SteamLibraryRoot = root, InstallRoot = root, InstallDirectoryName = "fixture",
            GameDataRoot = Path.Combine(root, "left4dead2"), ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(game.WorkshopAddonsRoot);
        File.WriteAllText(game.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"old.vpk\" \"1\" // user's setting\r\n}\r\n");
        return game;
    }

    private static AddonEditResult Edit(GameInstallation game) => new AddonListEditor().Compute(
        new AddonListReader().Read(game.AddonListPath), new Dictionary<string, bool> { ["old.vpk"] = false });

    private string ExportFixture()
    {
        var source = Game(Path.Combine(_first, "source"));
        var file = Path.Combine(source.AddonsRoot, "old.vpk");
        VpkPatchWriter.WriteVpk1(file, new Dictionary<string, byte[]> { ["sound/test.wav"] = new byte[196608] });
        var pack = Path.Combine(_first, "sample.l4d2pack");
        var result = new ModPackExporter().Export(source, pack, "Fixture", withFiles: true);
        Assert.True(result.Success, result.Error);
        return pack;
    }

    private static IOException DiskFull() => new("模拟磁盘空间不足", unchecked((int)0x80070070));

    private sealed class FullVolume(string path) : IDiskSpaceProbe
    {
        public DiskSpaceQueryResult QueryAvailableSpace(string target)
        {
            var volume = DiskSpaceEstimator.GetCanonicalVolumeRoot(target);
            return new DiskSpaceQueryResult
            {
                VolumeRoot = volume, Available = true,
                AvailableFreeBytes = volume == DiskSpaceEstimator.GetCanonicalVolumeRoot(path) ? 0 : 1024L * 1024 * 1024,
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Blocking_either_volume_preserves_both_and_retry_succeeds(bool blockWork)
    {
        var game = Game(Path.Combine(_first, "target"));
        File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n}\n");
        var before = File.ReadAllBytes(game.AddonListPath);
        var pack = ExportFixture();
        var blocked = blockWork ? _second : _first;
        var installer = new ModPackInstaller(_second, new FullVolume(blocked));
        foreach (var commit in new[] { false, true })
        {
            var attempt = installer.Install(pack, game, commit: commit, requireGameStopped: false, cancellationToken: Token);
            Assert.Equal(!commit, attempt.Success);
            var estimate = Assert.IsType<DiskSpaceEstimate>(attempt.DiskSpaceEstimate);
            Assert.Equal(_crossVolume ? 2 : 1, estimate.Volumes.Count);
            var full = Assert.Single(estimate.Volumes, x => !x.HasSufficientSpace);
            Assert.Equal(DiskSpaceEstimator.GetCanonicalVolumeRoot(blocked), full.VolumeRoot);
            Assert.True(blockWork ? full.BackupBytes > 0 : full.TargetBytes > 0);
            Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
            Assert.Empty(Directory.GetFiles(game.AddonsRoot, "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(_second, "*", SearchOption.AllDirectories));
        }

        var retry = new ModPackInstaller(_second).Install(pack, game, true, requireGameStopped: false, cancellationToken: Token);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(1, retry.FilesCopied);
        Assert.True(File.Exists(retry.JournalPath));
        var undo = new AddonListApplier(_second).Revert(retry.JournalPath!, Token, game.AddonListPath);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        Assert.True(File.Exists(Path.Combine(game.AddonsRoot, "old.vpk")));
    }

    [Fact]
    public void Unwritable_initial_journal_must_not_replace_configuration()
    {
        var game = Game(_first);
        var before = File.ReadAllBytes(game.AddonListPath);
        var applier = new AddonListApplier(_second);
        using var gate = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_second), "test");
        Assert.True(gate.IsHeld);
        var blocker = Directory.CreateDirectory(Path.Combine(_second, "journal", "fixed.json"));
        var result = applier.ApplyWithLockHeld(game, Edit(game), false, Token, "fixed");
        Assert.False(result.Success);
        Assert.True(blocker.Exists);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(_second, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Changed_plan_after_review_requires_fresh_confirmation_and_cannot_be_reused()
    {
        var game = Game(_first);
        var file = Path.Combine(game.AddonsRoot, "new.vpk");
        using var tx = new LibraryFileTransaction(game, _second, LibraryOperation.Import, false);
        tx.Stage(file, p => File.WriteAllText(p, "incoming"));
        Assert.Throws<IOException>(() => tx.Commit(Edit(game), Token, checkpoint: step =>
        {
            if (step == LibraryStep.Prepared) throw DiskFull();
        }));
        var service = new OperationRecoveryService(_second);
        var first = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, first.Status);
        File.AppendAllText(first.JournalPath, "\n");
        Assert.False(service.Recover(game, first, false).Success);
        Assert.Single(Directory.GetFiles(game.AddonsRoot, "*.tmp"));
        var fresh = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.False(first.MatchesReview(fresh));
        Assert.True(service.Recover(game, fresh, false).Success);
        Assert.False(service.Recover(game, fresh, false).Success);
        Assert.Empty(Directory.GetFiles(game.AddonsRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_commit_keeps_external_edits_then_recovers_both_volumes_once(bool reverse)
    {
        var game = Game(reverse ? _second : _first);
        var work = reverse ? _first : _second;
        var output = Path.Combine(game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "01.vpk");
        var manifest = new VpkBundleService(work).ResolveManifestPath(game);
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(output, "old");
        File.WriteAllText(manifest, "old manifest");
        var originals = new[] { game.AddonListPath, output, manifest }.ToDictionary(p => p, File.ReadAllBytes);
        using var tx = new LibraryFileTransaction(game, work, LibraryOperation.Bundle, false);
        tx.Stage(output, path => File.WriteAllText(path, "generated"), LibraryStamp.Read(output));
        tx.ReplaceManifest(new { SchemaVersion = 2 }, LibraryStamp.Read(manifest), new JsonSerializerOptions());
        var service = new OperationRecoveryService(work);
        Assert.Throws<IOException>(() => tx.Commit(Edit(game), Token, checkpoint: step =>
        {
            if (step != LibraryStep.ManifestApplied) return;
            Assert.Equal(RecoveryItemStatus.ActiveInOtherProcess, Assert.Single(service.InspectReadOnly(game).ActionableItems).Status);
            File.AppendAllText(output, "-user");
            throw DiskFull();
        }));

        var blocked = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, blocked.Status);
        Assert.False(service.Recover(game, blocked, false).Success);
        Assert.Equal("generated-user", File.ReadAllText(output));
        File.WriteAllText(output, "generated");
        var approved = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, approved.Status);
        Assert.True(service.Recover(game, approved, false).Success);
        foreach (var (path, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(service.InspectReadOnly(game).ActionableItems);
        Assert.False(service.Recover(game, approved, false).Success);
        foreach (var path in new[] { work, game.InstallRoot })
            Assert.Empty(Directory.EnumerateFiles(path, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Disk_full_during_payload_copy_leaves_no_half_installed_mod()
    {
        var game = Game(Path.Combine(_first, "target"));
        File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n}\n");
        var before = File.ReadAllBytes(game.AddonListPath);
        var pack = ExportFixture();
        long written = 0;
        var installer = new ModPackInstaller(_second)
        {
            AfterPayloadWrite = bytes => { written = bytes; throw DiskFull(); },
        };
        var result = installer.Install(pack, game, true, requireGameStopped: false, cancellationToken: Token);
        Assert.InRange(written, 1L, 196607L);
        Assert.False(result.Success);
        Assert.Contains("空间不足", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        Assert.Empty(Directory.EnumerateFiles(game.AddonsRoot, "*", SearchOption.AllDirectories));
        Assert.Empty(new OperationRecoveryService(_second).InspectReadOnly(game).ActionableItems);
        var retry = new ModPackInstaller(_second).Install(pack, game, true, requireGameStopped: false, cancellationToken: Token);
        Assert.True(retry.Success, retry.Error);
    }

    [Theory]
    [InlineData(ApplyStage.Prepared)]
    [InlineData(ApplyStage.SnapshotTaken)]
    [InlineData(ApplyStage.Staged)]
    [InlineData(ApplyStage.StagedVerified)]
    [InlineData(ApplyStage.ConfigWritten)]
    [InlineData(ApplyStage.Verified)]
    public void Full_journal_volume_at_each_stage_never_reports_success_or_leaves_a_changed_config(string stage)
    {
        var game = Game(_first);
        var before = File.ReadAllBytes(game.AddonListPath);
        var applier = new AddonListApplier(_second)
        {
            BeforeJournalFlush = current => { if (current == stage) throw DiskFull(); },
        };
        var result = applier.Apply(game, Edit(game), false, Token);
        Assert.False(result.Success);
        Assert.Contains("恢复记录", result.Error, StringComparison.Ordinal);
        Assert.Contains("空间不足", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        if (stage is ApplyStage.ConfigWritten or ApplyStage.Verified) Assert.True(result.RolledBack);
        var service = new OperationRecoveryService(_second);
        foreach (var candidate in service.InspectReadOnly(game).ActionableItems)
        {
            Assert.Equal(RecoveryItemStatus.CleanupOnly, candidate.Status);
            Assert.True(service.Recover(game, candidate, false).Success);
        }
        Assert.Empty(service.InspectReadOnly(game).ActionableItems);
        foreach (var dir in new[] { _first, _second })
            Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories));
        Assert.True(new AddonListApplier(_second).Apply(game, Edit(game), false, Token).Success);
    }

    [Fact]
    public void A_user_edit_during_failed_journal_flush_is_preserved_and_requires_review()
    {
        var game = Game(_first);
        var edit = Edit(game);
        var applier = new AddonListApplier(_second)
        {
            BeforeJournalFlush = stage =>
            {
                if (stage != ApplyStage.ConfigWritten) return;
                File.AppendAllText(game.AddonListPath, "// user edit");
                throw DiskFull();
            },
        };
        var result = applier.Apply(game, edit, false, Token);
        Assert.False(result.Success);
        Assert.False(result.RolledBack);
        Assert.EndsWith("// user edit", File.ReadAllText(game.AddonListPath), StringComparison.Ordinal);
        var service = new OperationRecoveryService(_second);
        var entry = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, entry.Status);
        Assert.False(service.Recover(game, entry, false).Success);
        Assert.EndsWith("// user edit", File.ReadAllText(game.AddonListPath), StringComparison.Ordinal);
    }

    [Fact]
    public void M01_Recovery_still_identifies_the_externally_edited_target_after_review()
    {
        var (game, service, reviewed) = PendingConfigRecovery(legacy: false);
        File.AppendAllText(game.AddonListPath, "// keep");
        var result = service.Recover(game, reviewed, false);
        Assert.False(result.Success);
        Assert.Equal(RecoveryItemStatus.ExternalModified, result.FinalStatus);
        Assert.Contains("addonlist.txt", result.ExternalModifiedFiles);
        Assert.EndsWith("// keep", File.ReadAllText(game.AddonListPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void M01_Recovery_rechecks_same_byte_changes_since_review_and_allows_fresh_confirmation(bool replace, bool legacy)
    {
        var (game, service, reviewed) = PendingConfigRecovery(legacy);
        var path = game.AddonListPath;
        var written = File.ReadAllBytes(path);
        var changedTime = ChangeConfigMetadata(path, replace);

        var stale = service.Recover(game, reviewed, false);
        Assert.False(stale.Success);
        Assert.Equal(RecoveryItemStatus.ExternalModified, stale.FinalStatus);
        Assert.True(stale.RequiresRefresh);
        Assert.False(stale.ChangedTargetFiles);
        Assert.Equal(written, File.ReadAllBytes(path));
        Assert.Equal(changedTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(0, service.RecoverAllSafe(game, false, [reviewed]).Attempted);
        var fresh = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.False(fresh.MatchesReview(reviewed));
        Assert.True(service.Recover(game, fresh, false).Success);
        Assert.True(new AddonListReader().Read(path).Find("old.vpk")!.Enabled);
    }

    private static DateTime ChangeConfigMetadata(string path, bool replace)
    {
        var time = File.GetLastWriteTimeUtc(path);
        if (replace)
        {
            File.Move(path, path + ".previous");
            File.Copy(path + ".previous", path);
            File.SetLastWriteTimeUtc(path, time);
            Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        }
        else File.SetLastWriteTimeUtc(path, time.AddDays(-1));
        return File.GetLastWriteTimeUtc(path);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void M01_Parent_recovery_checks_the_reviewed_config_before_changing_any_file(bool patch, bool replace)
    {
        var game = Game(_first);
        var path = game.AddonListPath;
        var original = File.ReadAllBytes(path);
        var output = Path.Combine(game.AddonsRoot, patch ? ConflictOverrideService.PatchFileName : "incoming.vpk");
        if (patch)
        {
            var mod = Path.Combine(game.WorkshopAddonsRoot, "8001.vpk");
            VpkPatchWriter.WriteVpk1(mod, new Dictionary<string, byte[]> { ["materials/ui/a.vmt"] = "UnlitGeneric {}"u8.ToArray() });
            var writer = new ConflictOverrideService(Path.Combine(_second, "override_patch_manifest.json"), _second);
            var preview = writer.BuildPreview("materials/ui/a.vmt", "workshop:8001", mod, "Mod A", ["Other"]);
            Assert.Throws<SimulatedCrashException>(() => writer.ApplyOverrideInternal(game, preview, false, step =>
            {
                if (step == CommitCheckpoint.AfterPatchReplaced) throw new SimulatedCrashException("patch placed");
            }));
        }
        else
        {
            using var tx = new LibraryFileTransaction(game, _second, LibraryOperation.Import, false);
            tx.Stage(output, p => File.WriteAllText(p, "incoming"));
            Assert.Throws<IOException>(() => tx.Commit(Edit(game), Token, checkpoint: step =>
            {
                if (step != LibraryStep.ConfigApplied) return;
                File.AppendAllText(output, "-external");
                throw DiskFull();
            }));
            File.WriteAllText(output, "incoming");
        }

        var service = new OperationRecoveryService(_second);
        var reviewed = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, reviewed.Status);
        Assert.NotNull(reviewed.ChildConfigJournalPath);
        var pending = new[] { path, output, reviewed.JournalPath, reviewed.ChildConfigJournalPath }.ToDictionary(p => p, File.ReadAllBytes);
        var changedTime = ChangeConfigMetadata(path, replace);

        var stale = service.Recover(game, reviewed, false);
        Assert.False(stale.Success);
        Assert.Equal(RecoveryItemStatus.ExternalModified, stale.FinalStatus);
        Assert.True(stale.RequiresRefresh);
        Assert.False(stale.ChangedTargetFiles);
        Assert.False(stale.CleanedUpArtifacts);
        foreach (var (file, bytes) in pending) Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(changedTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(0, service.RecoverAllSafe(game, false, [reviewed]).Attempted);
        var fresh = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.False(fresh.MatchesReview(reviewed));
        var rollback = service.Recover(game, fresh, false);
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(File.Exists(output));
        Assert.Empty(service.InspectReadOnly(game).ActionableItems);
    }

    private (GameInstallation, OperationRecoveryService, RecoveryCandidate) PendingConfigRecovery(bool legacy)
    {
        var game = Game(_first);
        var applied = new AddonListApplier(_second).Apply(game, Edit(game), false, Token);
        Assert.True(applied.Success, applied.Error);
        var path = applied.JournalPath!;
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["Stage"] = ApplyStage.ConfigWritten;
        if (legacy)
        {
            json.Remove("BeforeLastWriteUtcTicks");
            json.Remove("AfterLastWriteUtcTicks");
        }
        File.WriteAllText(path, json.ToJsonString());
        var service = new OperationRecoveryService(_second);
        var reviewed = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, reviewed.Status);
        return (game, service, reviewed);
    }

    [Fact]
    public void Persistent_full_volume_leaves_only_a_cleanup_record_after_rollback()
    {
        var game = Game(_first);
        var before = File.ReadAllBytes(game.AddonListPath);
        var full = false;
        var applier = new AddonListApplier(_second)
        {
            BeforeJournalFlush = stage =>
            {
                full |= stage == ApplyStage.Verified;
                if (full) throw DiskFull();
            },
        };
        var result = applier.Apply(game, Edit(game), false, Token);
        Assert.False(result.Success);
        Assert.True(result.RolledBack);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
        var service = new OperationRecoveryService(_second);
        var cleanup = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, cleanup.Status);
        Assert.Equal(ApplyStage.ConfigWritten, cleanup.Stage);
        var retry = service.Recover(game, cleanup, false);
        Assert.True(retry.Success, retry.Message);
        Assert.False(retry.ChangedTargetFiles);
        Assert.Empty(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
    }

    [Fact]
    public void Cleanup_confirmation_cannot_be_reused_for_a_rollback_or_a_changed_temp_file()
    {
        var game = Game(_first);
        var edit = Edit(game);
        var applier = new AddonListApplier(_second)
        {
            BeforeJournalFlush = stage =>
            {
                if (stage is ApplyStage.ConfigWritten or ApplyStage.RolledBack) throw DiskFull();
            },
        };
        var result = applier.Apply(game, edit, false, Token);
        Assert.True(result.RolledBack);
        var service = new OperationRecoveryService(_second);
        var cleanup = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, cleanup.Status);
        var stagedPath = AddonListApplier.ReadJournal(result.JournalPath!)!.StagedPath!;
        File.WriteAllText(stagedPath, "external data");
        Assert.False(service.Recover(game, cleanup, false).Success);
        Assert.Equal("external data", File.ReadAllText(stagedPath));
        File.Delete(stagedPath);
        File.WriteAllBytes(game.AddonListPath, edit.Bytes);
        Assert.False(service.Recover(game, cleanup, false).Success);
        Assert.Equal(edit.Bytes, File.ReadAllBytes(game.AddonListPath));
        var restore = Assert.Single(service.InspectReadOnly(game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, restore.Status);
        Assert.True(service.Recover(game, restore, false).Success);
        Assert.Empty(service.InspectReadOnly(game).ActionableItems);
    }

    [Fact]
    public void A_consumed_transaction_cannot_stage_or_commit_again()
    {
        var game = Game(_first);
        var path = Path.Combine(game.AddonsRoot, "new.vpk");
        using var tx = new LibraryFileTransaction(game, _second, LibraryOperation.Import, false);
        tx.Stage(path, p => File.WriteAllText(p, "incoming"));
        Assert.True(tx.Commit(Edit(game), Token).Success);
        Assert.Throws<InvalidOperationException>(() => tx.Stage(Path.Combine(game.AddonsRoot, "again.vpk"), p => File.WriteAllText(p, "other")));
        Assert.Throws<InvalidOperationException>(() => tx.Commit(Edit(game), Token));
        Assert.Empty(new OperationRecoveryService(_second).InspectReadOnly(game).ActionableItems);
        Assert.Empty(Directory.EnumerateFiles(game.AddonsRoot, "*.tmp"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Audit5_preflight_checks_both_the_game_and_data_volume(bool staging, bool blockWork)
    {
        var game = Game(Path.Combine(_first, "sample"));
        File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\901.vpk\" \"1\"\n\"workshop\\902.vpk\" \"1\"\n}\n");
        foreach (var id in new[] { "901", "902" })
            VpkPatchWriter.WriteVpk1(Path.Combine(game.WorkshopAddonsRoot, id + ".vpk"),
                new Dictionary<string, byte[]> { [$"materials/hud/b{id}.vtf"] = [4, 5, 6] });
        var bytes = File.ReadAllBytes(game.AddonListPath);
        var probe = new FullVolume(blockWork ? _second : _first);
        var error = staging
            ? new LocalStagingService(_second, probe).EnableAndSync(game, false).Error
            : new VpkBundleService(_second, probe).BuildBundles(game, false, cancellationToken: Token).Error;
        Assert.Contains("空间不足", error, StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(game.AddonListPath));
        Assert.Empty(Directory.GetFiles(game.AddonsRoot));
        Assert.Empty(Directory.GetFiles(_second, "*.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_second, "*.prepare", SearchOption.AllDirectories));
    }
}
