using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Optimization;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class LibraryTransactionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-tx-");
    private readonly GameInstallation _game;
    private readonly string _work;
    private readonly string _first;
    private readonly string _second;
    private readonly VpkBundleService _service;
    private string Output => Path.Combine(_game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "01.vpk");
    private string Manifest => _service.ResolveManifestPath(_game);
    private string Config => _game.AddonListPath;

    public LibraryTransactionTests()
    {
        _work = Directory.CreateDirectory(Path.Combine(_root.FullName, "state")).FullName;
        _game = new GameInstallation { InstallRoot = _root.FullName, SteamLibraryRoot = _root.FullName,
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"), InstallDirectoryName = "test", IsUsable = true };
        Directory.CreateDirectory(_game.WorkshopAddonsRoot);
        _first = Path.Combine(_game.AddonsRoot, "a.vpk");
        _second = Path.Combine(_game.AddonsRoot, "b.vpk");
        WriteVpk(_first, "a", "sample a");
        WriteVpk(_second, "b", "sample b");
        File.WriteAllText(Config, "\"AddonList\"\r\n{\r\n\"a.vpk\" \"1\"\r\n\"b.vpk\" \"1\"\r\n}\r\n");
        _service = new VpkBundleService(_work);
    }

    private static void WriteVpk(string path, string name, string value) =>
        VpkPatchWriter.WriteVpk1(path, new Dictionary<string, byte[]> { [$"sound/{name}.wav"] = Encoding.ASCII.GetBytes(value) });

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void Rebuild_failure_does_not_uninstall_previous_bundle()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = _service.BuildBundles(_game, false, cancellationToken: ct);
        Assert.True(first.Success, first.Error);
        var before = new[] { Config, Manifest, Output }.ToDictionary(p => p, File.ReadAllBytes);
        WriteVpk(_first, "a", "updated workshop file");
        var attempted = false;
        var result = _service.BuildBundlesInternal(_game, false, VpkBundleService.DefaultMaxSingleSourceBytes,
            VpkBundleService.DefaultMaxChunkBytes, () => { attempted = true; throw new IOException("interrupted"); }, ct);
        Assert.True(attempted, result.Error);
        Assert.False(result.Success);
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
        var retry = _service.BuildBundles(_game, false, cancellationToken: ct);
        Assert.True(retry.Success, retry.Error);
        Assert.NotEqual(before[Output], File.ReadAllBytes(Output));
        Assert.True(_service.RemoveBundles(_game, false).Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Edited_or_identical_replacement_of_generated_file_is_preserved(bool identical)
    {
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        var original = File.ReadAllBytes(Output);
        var config = File.ReadAllBytes(Config);
        if (identical)
        {
            File.Move(Output, Output + ".user-copy");
            File.WriteAllBytes(Output, original);
        }
        else File.AppendAllText(Output, "player additions");
        var edited = File.ReadAllBytes(Output);
        Assert.False(_service.RemoveBundles(_game, false).Success);
        Assert.False(_service.BuildBundles(_game, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        Assert.Equal(edited, File.ReadAllBytes(Output));
        Assert.Equal(config, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Legacy_manifest_requires_matching_regeneration_before_removing_a_live_file()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: ct).Success);
        var old = JsonSerializer.Deserialize<VpkBundleManifest>(File.ReadAllText(Manifest))!;
        File.WriteAllText(Manifest, JsonSerializer.Serialize(old with
        {
            SchemaVersion = 1, BundleDigests = [], BundleIdentities = [], SourceDigests = [],
        }));
        Assert.False(_service.RemoveBundles(_game, false).Success);
        Assert.True(File.Exists(Output));
        var rebuilt = _service.BuildBundles(_game, false, cancellationToken: ct);
        Assert.True(rebuilt.Success, rebuilt.Error);
        Assert.Equal(2, JsonSerializer.Deserialize<VpkBundleManifest>(File.ReadAllText(Manifest))!.SchemaVersion);
        Assert.True(_service.RemoveBundles(_game, false).Success);
    }

    [Fact]
    public void Source_change_prevents_removal_and_preserves_original_config()
    {
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: TestContext.Current.CancellationToken).Success);
        var before = File.ReadAllBytes(Config);
        File.AppendAllText(_first, "local edit");
        Assert.False(_service.RemoveBundles(_game, false).Success);
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.True(File.Exists(Output));
    }

    private void InterruptedAfterManifest()
    {
        var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "managed bytes"));
        tx.ReplaceManifest(new { SchemaVersion = 2 }, null, new JsonSerializerOptions());
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = false });
        // Simulate a crash by leaving a verifiable on-disk record and silencing the inline
        // rollback with an intervening external edit. The caller chooses how to handle it.
        try
        {
            tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
            {
                if (step != LibraryStep.ManifestApplied) return;
                File.AppendAllText(Config, "// external\n");
                throw new IOException("interrupted");
            });
            Assert.Fail("The interrupted commit should not succeed.");
        }
        catch (IOException) { }
        finally { tx.Dispose(); }
    }

    [Fact]
    public void Startup_rechecks_all_targets_before_mutating_and_consolidates_child_journal()
    {
        var before = File.ReadAllBytes(Config);
        InterruptedAfterManifest();
        var service = new OperationRecoveryService(_work);
        var candidate = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemKind.LibraryTransaction, candidate.Kind);
        Assert.Equal(RecoveryItemStatus.ExternalModified, candidate.Status);
        Assert.False(service.Recover(_game, candidate, false).Success);
        Assert.Contains("external", File.ReadAllText(Config));
        File.WriteAllText(Config, File.ReadAllText(Config).Replace("// external\n", ""));
        var pending = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.True(pending.CanAutoRecover, pending.Detail);
        File.AppendAllText(Output, "personal");
        Assert.False(service.Recover(_game, pending, false).Success);
        Assert.NotEqual(before, File.ReadAllBytes(Config));
        Assert.True(File.Exists(Manifest));
        File.WriteAllText(Output, "managed bytes");
        using (var other = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_work), "other"))
            Assert.Equal(RecoveryItemStatus.ActiveInOtherProcess, service.Recover(_game, pending, false).FinalStatus);
        var recovered = service.Recover(_game, pending, false);
        Assert.True(recovered.Success, recovered.Message);
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Output));
        Assert.False(File.Exists(Manifest));
        Assert.Empty(service.InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void Corrupt_plan_and_different_installation_are_rejected()
    {
        InterruptedAfterManifest();
        var service = new OperationRecoveryService(_work);
        var item = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        var path = item.JournalPath;
        var other = new GameInstallation { InstallRoot = _work, GameDataRoot = _work, SteamLibraryRoot = _work, InstallDirectoryName = "other" };
        Assert.False(service.Recover(other, item, false).Success);
        File.WriteAllText(path, "{");
        var invalid = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.IncompleteOrCorrupted, invalid.Status);
        Assert.False(service.RecoverAllSafe(_game, false).RequiresRefresh);
        Assert.True(File.Exists(Output));
    }

    [Fact]
    public void Lock_contention_preserves_the_config_and_user_file()
    {
        var path = Path.Combine(_game.AddonsRoot, "personal.vpk");
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["personal.vpk"] = true });
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false);
        tx.Stage(path, p => File.WriteAllText(p, "incoming"));
        using (var other = WriteLock.TryAcquire(AddonListApplier.ConfigLockTargetPath(_work), "held"))
            Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken));
        File.WriteAllText(path, "personal");
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken));
        Assert.Equal("personal", File.ReadAllText(path));
        Assert.Null(new AddonListReader().Read(Config).Find("personal.vpk"));
    }

    [Fact]
    public void Modified_output_before_commit_preserves_old_backup_and_blocks_cleanup()
    {
        var before = File.ReadAllBytes(Config);
        File.WriteAllText(Output, "previous");
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = false });
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "generated"), LibraryStamp.Read(Output));
        tx.ReplaceManifest(new { SchemaVersion = 2 }, null, new JsonSerializerOptions());
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken,
            checkpoint: step =>
            {
                if (step == LibraryStep.ManifestApplied) File.AppendAllText(Output, "-external");
            }));

        Assert.Equal("generated-external", File.ReadAllText(Output));
        var backup = Assert.Single(Directory.EnumerateFiles(_game.AddonsRoot, "*-old.tmp"));
        Assert.Equal("previous", File.ReadAllText(backup));
        var service = new OperationRecoveryService(_work);
        var item = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.ExternalModified, item.Status);
        Assert.False(service.Recover(_game, item, false).Success);
        // After the operator has saved and reverted the external edit, normal recovery is safe.
        File.WriteAllText(Output, "generated");
        item = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.True(service.Recover(_game, item, false).Success);
        Assert.Equal("previous", File.ReadAllText(Output));
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Manifest));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void Bundle_rebuild_and_remove_restore_exact_configuration_when_unedited(string encoding)
    {
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(Config, "\"AddonList\"\r\n{\r\n\t\"a.vpk\" \"1\" // a\r\n\t\"b.vpk\" \"1\"\r\n}\r\n", Encoding.GetEncoding(encoding));
        var original = File.ReadAllBytes(Config);
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: token).Success);
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: token).Success);
        Assert.True(_service.RemoveBundles(_game, false).Success);
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Removing_bundle_preserves_an_unrelated_edit_and_disables_user_owned_lines()
    {
        var token = TestContext.Current.CancellationToken;
        var name = Path.GetFileName(Output);
        var text = File.ReadAllText(Config);
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: token).Success);
        File.AppendAllText(Config, "// unrelated change\n");
        Assert.True(_service.RemoveBundles(_game, false).Success);
        Assert.Equal(text + "// unrelated change\n", File.ReadAllText(Config));

        var manual = text.Replace("}", $"\"{name}\" \"0\" // pre-existing\r\n}}");
        File.WriteAllText(Config, manual);
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: token).Success);
        Assert.True(_service.RemoveBundles(_game, false).Success);
        Assert.Equal(manual, File.ReadAllText(Config));

        File.WriteAllText(Config, text);
        Assert.True(_service.BuildBundles(_game, false, cancellationToken: token).Success);
        File.WriteAllText(Config, File.ReadAllText(Config).Replace("\"\r\n}", "\" // personal note\r\n}"));
        Assert.True(_service.RemoveBundles(_game, false).Success);
        Assert.Contains("personal note", File.ReadAllText(Config));
        Assert.False(new AddonListReader().Read(Config).Find(name)!.Enabled);
    }

    [Fact]
    public void Successful_proxy_sync_and_removal_restore_original_bytes()
    {
        var svc = new LocalStagingService(_work);
        WriteVpk(Path.Combine(_game.WorkshopAddonsRoot, "333.vpk"), "test", "payload");
        File.WriteAllText(Config, "\"AddonList\"\n{\n\"workshop\\333.vpk\" \"1\" // preserve this\n}\n");
        var original = File.ReadAllBytes(Config);
        Assert.True(svc.EnableAndSync(_game, false).Success);
        Assert.True(svc.EnableAndSync(_game, false).Success);
        var removed = svc.DisableAndRestore(_game, false);
        Assert.True(removed.Success, removed.Error);
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Preparation_dispose_and_recovery_preserve_externally_changed_temporary_files()
    {
        var initial = File.ReadAllBytes(Config);
        string staged = "";
        using (var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false))
        {
            tx.Stage(Path.Combine(_game.WorkshopAddonsRoot, "99001.vpk"), path =>
            {
                staged = path;
                File.WriteAllText(path, "planned");
            });
            File.WriteAllText(staged, "outside edit");
        }
        Assert.True(File.Exists(staged));
        Assert.Equal("outside edit", File.ReadAllText(staged));
        var service = new OperationRecoveryService(_work);
        var manual = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.False(manual.CanAutoRecover);
        Assert.False(service.Recover(_game, manual, false).Success);
        Assert.Equal("outside edit", File.ReadAllText(staged));
        File.Move(staged, staged + ".user-copy");
        var fresh = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, fresh.Status);
        Assert.True(service.Recover(_game, fresh, false).Success);
        Assert.Empty(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(initial, File.ReadAllBytes(Config));
        Assert.Equal("outside edit", File.ReadAllText(staged + ".user-copy"));
    }

    [Fact]
    public void Current_preparation_is_not_available_for_cleanup_by_another_process()
    {
        var service = new OperationRecoveryService(_work);
        using (var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false))
        {
            tx.Stage(Path.Combine(_game.AddonsRoot, "staging.vpk"), path => File.WriteAllText(path, "working"));
            var active = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
            Assert.Equal(RecoveryItemStatus.ActiveInOtherProcess, active.Status);
            Assert.Equal(0, service.RecoverAllSafe(_game, false).Attempted);
            Assert.Single(Directory.EnumerateFiles(_game.AddonsRoot, "*.tmp"));
        }
        Assert.Empty(service.InspectReadOnly(_game).ActionableItems);
        Assert.Empty(Directory.EnumerateFiles(_game.AddonsRoot, "*.tmp"));
    }

    [Fact]
    public void External_second_destination_does_not_strand_the_first_file_or_lock_the_next_write()
    {
        var first = Path.Combine(_game.AddonsRoot, "first.vpk");
        var second = Path.Combine(_game.AddonsRoot, "second.vpk");
        var original = File.ReadAllBytes(Config);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config), new Dictionary<string, bool> { ["a.vpk"] = false });
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false);
        tx.Stage(first, temp => File.WriteAllText(temp, "one"));
        tx.Stage(second, temp => File.WriteAllText(temp, "two"));
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
        {
            if (step == LibraryStep.Prepared) File.WriteAllText(second, "external");
        }));
        Assert.True(tx.WasRolledBack);
        Assert.False(File.Exists(first));
        Assert.Equal("external", File.ReadAllText(second));
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Empty(Directory.GetFiles(_game.AddonsRoot, "*.tmp"));
        Assert.False(new OperationRecoveryService(_work).InspectReadOnly(_game).HasActionableItems);
        var retry = new AddonListApplier(_work).Apply(_game, edit, false, TestContext.Current.CancellationToken);
        Assert.True(retry.Success, retry.Error);
    }

    [Fact]
    public void Parent_transaction_cannot_undo_a_child_with_an_unverified_displaced_file()
    {
        var original = File.ReadAllText(Config);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config), new Dictionary<string, bool> { ["a.vpk"] = false });
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false);
        var first = Path.Combine(_game.AddonsRoot, "new.vpk");
        tx.Stage(first, temp => File.WriteAllText(temp, "fixture"));
        string? displaced = null;
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
        {
            if (step != LibraryStep.ConfigApplied) return;
            var childPath = Path.Combine(_work, "journal", "library-" + tx.Id + ".json");
            var child = AddonListApplier.ReadJournal(childPath)!;
            displaced = child.ReplaceBackupPath!;
            File.WriteAllText(displaced, "other version");
            File.WriteAllText(childPath, JsonSerializer.Serialize(child with { Stage = ApplyStage.Failed }));
            throw new IOException("interrupted");
        }));
        Assert.False(tx.WasRolledBack);
        Assert.NotEqual(original, File.ReadAllText(Config));
        Assert.Equal(edit.Bytes, File.ReadAllBytes(Config));
        Assert.Equal("other version", File.ReadAllText(displaced!));
        Assert.True(File.Exists(first));
        var report = new OperationRecoveryService(_work).InspectReadOnly(_game);
        Assert.False(Assert.Single(report.ActionableItems).CanAutoRecover);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("manifest")]
    [InlineData("config")]
    public void A_change_before_placement_only_rolls_back_owned_files_and_allows_retry(string destination)
    {
        var previous = File.ReadAllText(Config);
        File.WriteAllText(Output, "first");
        var second = Path.Combine(_game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "02.vpk");
        File.WriteAllText(second, "second");
        Directory.CreateDirectory(Path.GetDirectoryName(Manifest)!);
        File.WriteAllText(Manifest, "prior");
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "new first"), LibraryStamp.Read(Output));
        if (destination == "delete") tx.Remove(second, LibraryStamp.Read(second)!);
        else tx.Stage(second, p => File.WriteAllText(p, "new second"), LibraryStamp.Read(second));
        tx.ReplaceManifest(new { SchemaVersion = 2 }, LibraryStamp.Read(Manifest), new JsonSerializerOptions());
        var changes = new Dictionary<string, bool> { ["a.vpk"] = false };
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config), changes);
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
        {
            if (step == LibraryStep.Prepared && destination is "update" or "delete") File.WriteAllText(second, "external");
            if (step == LibraryStep.FilesPlaced && destination == "config") File.AppendAllText(Config, "// outside\n");
            if (step == LibraryStep.ConfigApplied && destination == "manifest") File.WriteAllText(Manifest, "external");
        }));
        Assert.True(tx.WasRolledBack);
        Assert.Equal("first", File.ReadAllText(Output));
        Assert.Equal(destination is "update" or "delete" ? "external" : "second", File.ReadAllText(second));
        Assert.Equal(destination == "manifest" ? "external" : "prior", File.ReadAllText(Manifest));
        Assert.Equal(destination == "config" ? previous + "// outside\n" : previous, File.ReadAllText(Config));
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
        var retry = new AddonListEditor().Compute(new AddonListReader().Read(Config), changes);
        var next = new AddonListApplier(_work).Apply(_game, retry, false, TestContext.Current.CancellationToken);
        Assert.True(next.Success, next.Error);
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void Failed_producer_cannot_remove_an_unidentified_temp_file_or_block_the_next_operation()
    {
        var dest = Path.Combine(_game.AddonsRoot, "temp.vpk");
        string partial = "";
        using (var failed = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false))
        {
            Assert.Throws<IOException>(() => failed.Stage(dest, path =>
            {
                partial = path;
                File.WriteAllText(path, "foreign");
                throw new IOException("interrupted producer");
            }));
        }
        var service = new OperationRecoveryService(_work);
        var item = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.False(item.CanAutoRecover);
        Assert.Equal("foreign", File.ReadAllText(partial));
        File.Move(partial, partial + ".kept");
        Assert.Equal(1, service.RecoverAllSafe(_game, false).Succeeded);
        Assert.Empty(service.InspectReadOnly(_game).ActionableItems);
        Assert.Null(LibraryFileTransaction.ConfigWriteBlocker(_work, _game.InstallRoot));
    }

    [Fact]
    public void An_unchanged_switch_plan_never_owns_a_later_configuration_edit()
    {
        var before = File.ReadAllText(Config);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = true });
        Assert.False(edit.Changed);
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "bundle"));
        tx.ReplaceManifest(new { SchemaVersion = 2 }, null, new JsonSerializerOptions());
        Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken,
            beforeManifest: () => File.AppendAllText(Config, "// external\n")));
        Assert.True(tx.WasRolledBack);
        Assert.False(File.Exists(Output));
        Assert.False(File.Exists(Manifest));
        Assert.Equal(before + "// external\n", File.ReadAllText(Config));
        Assert.Null(LibraryFileTransaction.ConfigWriteBlocker(_work, _game.InstallRoot));
    }

    [Fact]
    public void Interrupted_payload_cleanup_is_bound_to_the_partial_bytes_and_rechecks_on_retry()
    {
        var dest = Path.Combine(_game.AddonsRoot, "incomplete.vpk");
        string preparation;
        string staged;
        string[] events;
        using (var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Import, false))
        {
            tx.StagePayload(dest, output => output.Write("initial"u8));
            preparation = Assert.Single(Directory.GetFiles(_work, "*.prepare", SearchOption.AllDirectories));
            staged = Assert.Single(Directory.GetFiles(_game.AddonsRoot, "*.tmp"));
            File.AppendAllText(staged, "partial");
        }
        // Restore the last complete event before the interrupted copy's final digest.
        events = File.ReadAllLines(preparation);
        Assert.Equal(4, events.Length);
        File.WriteAllLines(preparation, events[..^1]);
        var service = new OperationRecoveryService(_work);
        var first = Assert.Single(service.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, first.Status);
        File.AppendAllText(staged, "more");
        Assert.False(service.Recover(_game, first, false).Success);
        Assert.True(File.Exists(staged));
        Assert.Equal(1, service.RecoverAllSafe(_game, false).Succeeded);
        Assert.False(File.Exists(staged));
        Assert.False(File.Exists(preparation));
        Assert.False(File.Exists(dest));
        Assert.Empty(service.InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void A_full_plan_supersedes_its_preparation_even_after_an_interrupted_handoff()
    {
        using var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "fixture"));
        var preparation = Assert.Single(Directory.GetFiles(_work, "*.prepare", SearchOption.AllDirectories));
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = false });
        var result = tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
        {
            if (step != LibraryStep.Prepared) return;
            var header = new { Id = tx.Id, Root = GameInstallation.NormalizeInstallRoot(_game.InstallRoot),
                Kind = LibraryOperation.Bundle, Started = DateTimeOffset.UtcNow };
            File.WriteAllText(preparation, JsonSerializer.Serialize(header) + "\n");
        });
        Assert.True(result.Success);
        Assert.False(File.Exists(preparation));
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void External_deletion_of_the_next_remove_target_does_not_strand_the_first_replacement()
    {
        File.WriteAllText(Output, "first");
        var second = Path.Combine(_game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "02.vpk");
        File.WriteAllText(second, "second");
        var original = File.ReadAllBytes(Config);
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = false });
        var interrupted = false;
        var game = _game.WithSessionCheck(() =>
        {
            if (!interrupted && File.ReadAllText(Output) == "new first")
            {
                File.Delete(second);
                interrupted = true;
            }
            return true;
        });
        using var tx = new LibraryFileTransaction(game, _work, LibraryOperation.Bundle, false);
        tx.Stage(Output, p => File.WriteAllText(p, "new first"), LibraryStamp.Read(Output));
        tx.Remove(second, LibraryStamp.Read(second)!);
        var error = Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken));
        Assert.True(interrupted, error.Message);
        var pending = new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems;
        var retry = new AddonListApplier(_work).Apply(_game, edit, false, TestContext.Current.CancellationToken);
        Assert.True(tx.WasRolledBack, $"{error.Message} first={File.ReadAllText(Output)}, pending={pending.Count}, retry={retry.Success}");
        Assert.Equal("first", File.ReadAllText(Output));
        Assert.False(File.Exists(second));
        Assert.Empty(pending);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(original, File.ReadAllBytes(retry.SnapshotPath!));
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
    }

    [Fact]
    public void Restart_recovers_an_older_prepared_plan_with_an_externally_removed_second_target()
    {
        var second = Path.Combine(_game.AddonsRoot, SafehousePluginService.VpkBundlePrefix + "02.vpk");
        File.WriteAllText(Output, "first");
        File.WriteAllText(second, "second");
        var edit = new AddonListEditor().Compute(new AddonListReader().Read(Config),
            new Dictionary<string, bool> { ["a.vpk"] = false });

        using (var tx = new LibraryFileTransaction(_game, _work, LibraryOperation.Bundle, false))
        {
            tx.Stage(Output, p => File.WriteAllText(p, "replacement"), LibraryStamp.Read(Output));
            tx.Remove(second, LibraryStamp.Read(second)!);
            // Recreate the on-disk state left by E, without letting the current writer unwind it.
            Assert.Throws<IOException>(() => tx.Commit(edit, TestContext.Current.CancellationToken, checkpoint: step =>
            {
                if (step != LibraryStep.Prepared) return;
                var staged = Assert.Single(Directory.GetFiles(_game.AddonsRoot, "*-new.tmp"));
                File.Replace(staged, Output, staged.Replace("-new.tmp", "-old.tmp", StringComparison.Ordinal));
                File.Delete(second);
                throw new IOException("interrupted while placing files");
            }));
        }
        var restarted = new OperationRecoveryService(_work);
        var item = Assert.Single(restarted.InspectReadOnly(_game).ActionableItems);
        Assert.Equal(RecoveryItemStatus.Recoverable, item.Status);
        var recovered = restarted.Recover(_game, item, false);
        Assert.True(recovered.Success, recovered.Message);
        Assert.Equal("first", File.ReadAllText(Output));
        Assert.False(File.Exists(second));
        Assert.Empty(new OperationRecoveryService(_work).InspectReadOnly(_game).ActionableItems);
        Assert.True(new AddonListApplier(_work).Apply(_game, edit, false, TestContext.Current.CancellationToken).Success);
    }
}
