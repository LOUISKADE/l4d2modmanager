using System.IO;
using L4D2Mods.Desktop.Services;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

public sealed class Rc7UpdateSwapTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-swap-");
    private readonly Guid _session = Guid.NewGuid();
    private readonly UpdateSwap _swap;
    private readonly string _before, _after;

    public Rc7UpdateSwapTests()
    {
        _swap = new UpdateSwap(_root.FullName, _session);
        Directory.CreateDirectory(_swap.DirectoryPath);
        File.WriteAllText(_swap.Target, "original program");
        File.WriteAllText(_swap.Candidate, "next version");
        _before = UpdateSwap.Digest(_swap.Target);
        _after = UpdateSwap.Digest(_swap.Candidate);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("timeout")]
    [InlineData("launch-error")]
    public void Swap_only_commits_after_health_confirmation(string mode)
    {
        var keep = new[] { "Uninstall.exe", "unins000.exe", "README.txt", "portable_data/profiles.json",
            "portable_data/snapshots/foo", "portable_data/library-journal/unrelated.json", "addons/mod.vpk" };
        foreach (var key in keep)
        {
            var path = Path.Combine(_root.FullName, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "unchanged " + key);
        }
        bool Start()
        {
            Assert.Equal(_before, UpdateSwap.Digest(_swap.Backup));
            Assert.Equal(_after, UpdateSwap.Digest(_swap.Target));
            if (mode == "launch-error") throw new InvalidOperationException("launch failed");
            return mode == "healthy";
        }
        bool Apply() => _swap.Apply(_before, _after, () => true, Start);
        if (mode == "launch-error") Assert.Throws<InvalidOperationException>(() => Apply());
        else Assert.Equal(mode == "healthy", Apply());
        Assert.Equal(mode == "healthy" ? _after : _before, UpdateSwap.Digest(_swap.Target));
        Assert.False(File.Exists(_swap.Backup));
        Assert.Equal(mode == "healthy" ? UpdateRecovery.None : UpdateRecovery.Restart,
            _swap.GetRecovery(_before, () => true));
        foreach (var key in keep) Assert.Equal("unchanged " + key, File.ReadAllText(Path.Combine(_root.FullName, key)));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("candidate")]
    [InlineData("backup")]
    [InlineData("running")]
    [InlineData("occupied")]
    public void Admission_rechecked_before_replace(string condition)
    {
        if (condition == "target") File.WriteAllText(_swap.Target, "user edit");
        if (condition == "candidate") File.AppendAllText(_swap.Candidate, "damage");
        if (condition == "backup") File.WriteAllText(_swap.Backup, "external");
        var actual = UpdateSwap.Digest(_swap.Target);
        using (var held = condition == "occupied" ? File.OpenRead(_swap.Target) : null)
            Assert.ThrowsAny<IOException>(() => _swap.Apply(_before, _after, () => condition != "running", () => true));
        Assert.Equal(actual, UpdateSwap.Digest(_swap.Target));
        if (condition == "backup") Assert.Equal("external", File.ReadAllText(_swap.Backup));
        Assert.Equal(UpdateRecovery.NotApplied, _swap.GetRecovery(_before, () => true));
        Assert.False(_swap.CanResumeOriginal(_before, () => false));
        Assert.Equal(condition is "running" or "occupied" or "candidate",
            _swap.CanResumeOriginal(_before, () => true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Short_file_lock_during_replace_or_rollback_does_not_strand_the_update(bool onApply)
    {
        FileStream? handle = null;
        using var release = new Timer(_ => handle?.Dispose());
        void HoldTarget()
        {
            handle = File.OpenRead(_swap.Target);
            release.Change(100, Timeout.Infinite);
        }

        if (onApply) HoldTarget();
        try
        {
            Assert.Equal(onApply, _swap.Apply(_before, _after, () => true, () =>
            {
                if (!onApply) HoldTarget();
                return onApply;
            }));
            Assert.Equal(onApply ? _after : _before, UpdateSwap.Digest(_swap.Target));
            Assert.False(File.Exists(_swap.Backup));
        }
        finally { handle?.Dispose(); }
    }

    [Fact]
    public void Installed_distribution_takes_precedence_over_a_portable_data_folder()
    {
        _root.CreateSubdirectory("portable_data");
        Assert.Equal(AppUpdateInstaller.DistributionKind.Portable, AppUpdateInstaller.DetectDistribution(_root.FullName));
        File.WriteAllText(Path.Combine(_root.FullName, "unins000.exe"), "marker");
        Assert.Equal(AppUpdateInstaller.DistributionKind.Installed, AppUpdateInstaller.DetectDistribution(_root.FullName));
    }

    [Fact]
    public void A_new_blocker_after_replacement_prevents_launch_and_preserves_both_files()
    {
        Assert.Throws<UpdateStillRunningException>(() => _swap.Apply(_before, _after,
            () => !File.Exists(_swap.Backup), () => throw new InvalidOperationException("unexpected launch")));
        Assert.Equal(UpdateRecovery.Inspect, _swap.GetRecovery(_before, () => true));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Backup));
        Assert.Equal(_after, UpdateSwap.Digest(_swap.Target));
    }

    [Fact]
    public void Restored_files_do_not_authorize_restart_if_a_game_or_peer_is_now_active()
    {
        Assert.False(_swap.Apply(_before, _after, () => true, () => false));
        Assert.Equal(UpdateRecovery.Restored, _swap.GetRecovery(_before, () => false));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Target));
    }

    [Fact]
    public void A_change_during_the_final_process_check_revokes_restart()
    {
        Assert.False(_swap.Apply(_before, _after, () => true, () => false));
        Assert.Equal(UpdateRecovery.Inspect, _swap.GetRecovery(_before, () =>
        {
            File.WriteAllText(_swap.Target, "external");
            return true;
        }));
        Assert.Equal("external", File.ReadAllText(_swap.Target));
    }

    [Fact]
    public void The_original_hash_alone_cannot_attest_to_rollback()
    {
        Assert.Throws<IOException>(() => _swap.Apply(_before, _after, () => true, () =>
        {
            File.Copy(_swap.Backup, _swap.Target, overwrite: true);
            return false;
        }));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Target));
        Assert.Equal(UpdateRecovery.Inspect, _swap.GetRecovery(_before, () => true));
        Assert.True(File.Exists(_swap.Backup));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_never_overwrites_a_changed_target_or_backup(bool target)
    {
        var changed = target ? _swap.Target : _swap.Backup;
        Assert.Throws<IOException>(() => _swap.Apply(_before, _after, () => true, () =>
        {
            File.WriteAllText(changed, "other");
            return false;
        }));
        Assert.Equal("other", File.ReadAllText(changed));
        Assert.True(File.Exists(_swap.Backup));
    }

    [Theory]
    [InlineData("relative-data", "relative-data")]
    [InlineData("\"我的 数据\"", "我的 数据")]
    public void Startup_handoff_preserves_a_relative_data_override(string configured, string expected)
    {
        var previous = Environment.GetEnvironmentVariable("L4D2MODS_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", configured);
            var start = AppUpdateInstaller.ConfigureLaunch(_swap.Helper);
            Assert.Equal(Path.GetFullPath(expected), start.Environment["L4D2MODS_DATA_DIR"]);
            Assert.Equal(_swap.DirectoryPath, start.WorkingDirectory);
        }
        finally { Environment.SetEnvironmentVariable("L4D2MODS_DATA_DIR", previous); }
    }

    [Fact]
    public void AG001_process_lookup_failure_cannot_authorize_a_swap()
    {
        Assert.True(AppUpdateInstaller.OtherInstance<MemoryStream>(_swap.Target,
            () => throw new System.ComponentModel.Win32Exception(5), _ => false, _ => false, _ => null));
    }

    [Theory]
    [InlineData("denied", true)]
    [InlineData("missing", true)]
    [InlineData("relative", true)]
    [InlineData("unknown", true)]
    [InlineData("exited", false)]
    [InlineData("matching", true)]
    [InlineData("other", false)]
    public void AG001_process_probe_blocks_unknown_instances_and_releases_the_entire_group(string mode, bool blocked)
    {
        var handles = new[] { new MemoryStream(), new MemoryStream(), new MemoryStream() };
        string? Probe(MemoryStream process)
        {
            Assert.NotSame(handles[0], process);
            if (process == handles[2]) return _swap.Helper;
            return mode switch
            {
                "denied" => throw new System.ComponentModel.Win32Exception(5),
                "missing" => null,
                "relative" => Path.GetFileName(_swap.Target),
                "unknown" or "exited" => throw new InvalidOperationException(),
                "matching" => _swap.Target.ToUpperInvariant(),
                _ => Path.Combine(_root.FullName, "other", Path.GetFileName(_swap.Target)),
            };
        }
        var result = AppUpdateInstaller.OtherInstance(_swap.Target, () => handles,
            p => p == handles[0], p => p == handles[1] && mode == "exited", Probe);
        Assert.Equal(blocked, result);
        Assert.All(handles, p => Assert.False(p.CanRead));
    }

    [Fact]
    public void Changes_during_the_process_check_are_not_replaced()
    {
        Assert.Throws<IOException>(() => _swap.Apply(_before, _after, () =>
        {
            File.WriteAllText(_swap.Target, "a later revision");
            return true;
        }, () => true));
        Assert.Equal("a later revision", File.ReadAllText(_swap.Target));
        Assert.False(File.Exists(_swap.Backup));
    }

    [Fact]
    public void AG001_confirmed_exit_after_timeout_still_allows_rollback()
    {
        var closed = false;
        Assert.False(_swap.Apply(_before, _after, () => true, () => AppUpdateInstaller.WaitForConfirmation(
            _ => closed, () => false, () => closed = true, TimeSpan.Zero)));
        Assert.True(closed);
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Target));
        Assert.False(File.Exists(_swap.Backup));
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("close")]
    [InlineData("recheck")]
    public void AG001_uncertain_child_state_preserves_the_recovery_copy(string step)
    {
        bool Wait(int ms) => step == "wait" || (step == "recheck" && ms == 15_000)
            ? throw new System.ComponentModel.Win32Exception(5) : false;
        void Close()
        {
            if (step == "close") throw new System.ComponentModel.Win32Exception(5);
        }
        Assert.Throws<UpdateStillRunningException>(() => _swap.Apply(_before, _after, () => true,
            () => AppUpdateInstaller.WaitForConfirmation(Wait, () => false, Close, TimeSpan.Zero)));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Backup));
        Assert.Equal(_after, UpdateSwap.Digest(_swap.Target));
    }

    [Fact]
    public void A_live_process_that_does_not_exit_preserves_the_recovery_copy()
    {
        Assert.Throws<UpdateStillRunningException>(() => _swap.Apply(_before, _after,
            () => true, () => throw new UpdateStillRunningException()));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Backup));
        Assert.Equal(_after, UpdateSwap.Digest(_swap.Target));
    }

    [Fact]
    public void A_late_replacement_is_not_approved_by_the_previous_process_health_signal()
    {
        Assert.Throws<IOException>(() => _swap.Apply(_before, _after, () => true, () =>
        {
            File.WriteAllText(_swap.Target, "external");
            return true;
        }));
        Assert.Equal("external", File.ReadAllText(_swap.Target));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Backup));
    }

    [Fact]
    public void A_launch_failure_and_a_rollback_conflict_are_both_preserved()
    {
        var error = Assert.Throws<IOException>(() => _swap.Apply(_before, _after, () => true, () =>
        {
            File.WriteAllText(_swap.Backup, "external");
            throw new InvalidOperationException("startup");
        }));
        var causes = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
        Assert.IsType<InvalidOperationException>(causes[0]);
        Assert.IsType<IOException>(causes[1]);
        Assert.Equal("external", File.ReadAllText(_swap.Backup));
        Assert.Equal(_after, UpdateSwap.Digest(_swap.Target));
    }

    [Fact]
    public void A_new_session_object_can_flag_an_interrupted_swap_but_cannot_launch_the_backup()
    {
        Assert.Throws<UpdateStillRunningException>(() =>
            _swap.Apply(_before, _after, () => true, () => throw new UpdateStillRunningException()));
        Assert.Equal(_swap.DirectoryPath, UpdateSwap.FindUnconfirmed(_root.FullName));
        var reopened = new UpdateSwap(_root.FullName, _session);
        Assert.Equal(UpdateRecovery.Inspect, reopened.GetRecovery(_before, () => throw new InvalidOperationException()));
        Assert.False(reopened.CanResumeOriginal(_before, () => true));
        Assert.Equal(_before, UpdateSwap.Digest(reopened.Backup));
        Assert.Equal(_after, UpdateSwap.Digest(reopened.Target));
    }

    [Fact]
    public void Startup_ignores_unrelated_backups_and_finished_updates()
    {
        var unrelated = Directory.CreateDirectory(Path.Combine(_root.FullName, ".safehouse-update-personal"));
        var file = Path.Combine(unrelated.FullName, "previous.exe");
        File.WriteAllText(file, "unrelated");
        Assert.Null(UpdateSwap.FindUnconfirmed(_root.FullName));
        Assert.False(_swap.Apply(_before, _after, () => true, () => false));
        Assert.Null(UpdateSwap.FindUnconfirmed(_root.FullName));
        Assert.Equal("unrelated", File.ReadAllText(file));
    }

    [Fact]
    public void Invalid_handoff_never_starts_an_installation()
    {
        Assert.NotEqual(0, AppUpdateInstaller.RunHelper([AppUpdateInstaller.ApplyCommand, "bad"]));
        Assert.Equal(_before, UpdateSwap.Digest(_swap.Target));
    }

    public void Dispose() => _root.Delete(true);
}
