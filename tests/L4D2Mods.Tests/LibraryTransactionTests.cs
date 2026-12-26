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
}
