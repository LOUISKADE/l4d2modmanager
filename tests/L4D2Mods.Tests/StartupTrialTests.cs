using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Startup;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// R 实验执行器：启动前拍基线，启动后对照，看游戏有没有重写/重下已有 VPK。
/// 判定不能用 Steam 的 Workshop update（L4D2 没有这条流程），只能靠文件层。
/// </summary>
public sealed class StartupTrialTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public StartupTrialTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-rtrial-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        Directory.CreateDirectory(Path.Combine(_root, "logs"));

        File.WriteAllText(Path.Combine(_root, "logs", "workshop_log.txt"), string.Empty, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "logs", "content_log.txt"), string.Empty, new UTF8Encoding(false));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            BuildId = "23990068",
            ManifestValid = true,
            IsUsable = true,
        };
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

    private string WorkshopRoot => _installation.WorkshopAddonsRoot;

    private string Seed(string name, int size)
    {
        var path = Path.Combine(WorkshopRoot, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private void WriteAddonList(string content) =>
        File.WriteAllText(_installation.AddonListPath, content, new UTF8Encoding(false));

    [Fact]
    public void Baseline_requires_the_same_installation_and_an_empty_set_cannot_prove_reuse()
    {
        var trial = new StartupTrial();
        var token = TestContext.Current.CancellationToken;
        var empty = trial.Capture(_installation, _root, cancellationToken: token);
        Assert.Equal(ReuseVerdict.Inconclusive, trial.Compare(_installation, _root, empty, cancellationToken: token).Verdict);
        Assert.Throws<InvalidDataException>(() => trial.Compare(_installation, _root,
            empty with { InstallRoot = Path.Combine(_root, "other") }, cancellationToken: token));
    }

    [Fact]
    public void Unchanged_files_do_not_prove_reuse()
    {
        Seed("1.vpk", 100);
        Seed("2.vpk", 200);
        WriteAddonList("\"AddonList\"\n{\n\t\"workshop\\1.vpk\"\t\t\"1\"\n}\n");

        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);
        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReuseVerdict.Unchanged, result.Verdict);
        Assert.Empty(result.AddedFiles);
        Assert.Empty(result.SizeChangedFiles);
        Assert.Empty(result.TimeOnlyChangedFiles);
        Assert.Equal(2, result.FilesBefore);
        Assert.Equal(2, result.FilesAfter);
        Assert.Equal(baseline.AddonListSha256, result.AddonListAfter);
        Assert.Contains("无法确认", result.VerdictNote);
    }

    [Fact]
    public void Size_change_verdict_is_content_changed()
    {
        var path = Seed("grow.vpk", 100);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        File.WriteAllBytes(path, new byte[500]);

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReuseVerdict.ContentChanged, result.Verdict);
        Assert.Contains("workshop/grow.vpk", result.SizeChangedFiles);
    }

    [Fact]
    public void New_file_verdict_is_content_changed()
    {
        Seed("a.vpk", 100);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        Seed("b.vpk", 300);

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReuseVerdict.ContentChanged, result.Verdict);
        Assert.Contains("workshop/b.vpk", result.AddedFiles);
    }

    [Fact]
    public void Removed_vpk_is_reported_as_a_change_until_the_next_baseline()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Seed("gone.vpk", 128);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: token);
        Assert.Equal(TimeSpan.Zero, baseline.CapturedUtc.Offset);
        File.Delete(path);

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: token);
        Assert.Equal(ReuseVerdict.ContentChanged, result.Verdict);
        Assert.Equal("workshop/gone.vpk", Assert.Single(result.RemovedFiles));
        Assert.Contains("移除 1", result.VerdictNote);
        Assert.DoesNotContain("R 成立", result.VerdictNote);
        var refreshed = trial.Capture(_installation, _root, cancellationToken: token);
        Assert.Equal(ReuseVerdict.Inconclusive, trial.Compare(_installation, _root, refreshed, cancellationToken: token).Verdict);
    }

    [Fact]
    public void Time_only_change_verdict_is_rewritten()
    {
        var path = Seed("touch.vpk", 128);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        // 大小不变，只改修改时间
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReuseVerdict.Rewritten, result.Verdict);
        Assert.Contains("workshop/touch.vpk", result.TimeOnlyChangedFiles);
        Assert.Empty(result.SizeChangedFiles);
    }

    [Fact]
    public void Workshop_log_change_is_captured_in_comparison()
    {
        Seed("x.vpk", 64);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        // 追加一条订阅变化
        File.AppendAllText(
            Path.Combine(_root, "logs", "workshop_log.txt"),
            "[2026-11-25 03:00:00] [AppID 550] Subscribed items changed. Number of items: 92 (update time: 1)\n",
            new UTF8Encoding(false));

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(result.NewWorkshopLogEvents);
        Assert.Equal("changed", result.NewWorkshopLogEvents[0].Kind);
        Assert.Equal(92, result.NewWorkshopLogEvents[0].ItemCount);
    }

    [Fact]
    public void Content_log_download_line_for_app_triggers_steam_download_verdict()
    {
        Seed("d.vpk", 64);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        File.AppendAllText(
            Path.Combine(_root, "logs", "content_log.txt"),
            "[2026-11-25 03:00:00] AppID 550 update started : download 1/2, store 0/0, reuse 0/0, delta 0/0, stage 0/1\n",
            new UTF8Encoding(false));

        var result = trial.Compare(_installation, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReuseVerdict.SteamDownload, result.Verdict);
        Assert.Single(result.SteamDownloadLines);
        Assert.Contains("可能", result.VerdictNote);
    }

    [Fact]
    public void Baseline_roundtrips_through_json()
    {
        Seed("j.vpk", 32);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        var json = StartupTrial.Serialize(baseline);
        var restored = StartupTrial.Deserialize<StartupBaseline>(json);

        Assert.NotNull(restored);
        Assert.Equal(baseline.Files.Count, restored!.Files.Count);
        Assert.Equal(baseline.InstallRoot, restored.InstallRoot);
        Assert.Equal(baseline.WorkshopLogOffset, restored.WorkshopLogOffset);
    }

    [Fact]
    public void Build_id_change_is_reported_in_diagnostics()
    {
        Seed("b.vpk", 32);
        var trial = new StartupTrial();
        var baseline = trial.Capture(_installation, _root, cancellationToken: TestContext.Current.CancellationToken);

        var changed = new GameInstallation
        {
            SteamLibraryRoot = _installation.SteamLibraryRoot,
            InstallRoot = _installation.InstallRoot,
            GameDataRoot = _installation.GameDataRoot,
            InstallDirectoryName = _installation.InstallDirectoryName,
            BuildId = "25000000",
            ManifestValid = true,
            IsUsable = true,
        };

        var result = trial.Compare(changed, _root, baseline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(result.Diagnostics, d => d.Contains("build 变了"));
    }
}
