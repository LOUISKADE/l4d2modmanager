using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Discovery;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// D 实验执行器的端到端测试：造一个假的 Steam 目录结构 + 假日志，
/// 在观察期内同时制造「日志里的订阅变化」与「文件落盘」，看判定是否正确。
/// </summary>
public sealed class DiscoveryTrialTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _logPath;

    public DiscoveryTrialTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-dtrial-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        Directory.CreateDirectory(Path.Combine(_root, "logs"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        _logPath = WorkshopLogReader.ResolveDefaultLogPath(_root);
        File.WriteAllText(
            _logPath,
            "[2026-11-24 10:00:00] [AppID 550] Subscribed items did not change. Number of items: 90 (cache update time: 1)\n",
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

    private void AppendChange(int count)
    {
        var line = $"[2026-11-24 10:00:{count % 60:00}] [AppID 550] Subscribed items changed. Number of items: {count} (update time: {count})\n";
        File.AppendAllText(_logPath, line, new UTF8Encoding(false));
    }

    [Fact]
    public async Task Confirmed_when_log_changes_and_file_appears()
    {
        var jsonl = Path.Combine(_root, "timeline.jsonl");
        var trial = new DiscoveryTrial();

        var run = trial.RunAsync(
            _installation,
            _root,
            jsonl,
            duration: TimeSpan.FromSeconds(7),
            pollInterval: TimeSpan.FromSeconds(2), externalToken: TestContext.Current.CancellationToken);

        await Task.Delay(1500, cancellationToken: TestContext.Current.CancellationToken);
        AppendChange(91);
        VpkPatchWriter.WriteVpk1(Path.Combine(_installation.WorkshopAddonsRoot, "400000001.vpk"),
            new Dictionary<string, byte[]> { ["materials/test.vmt"] = "test"u8.ToArray() });

        var result = await run;

        Assert.Equal(DiscoveryVerdict.Confirmed, result.Verdict);
        Assert.Equal(1, result.SubscriptionChangeCount);
        Assert.Equal(90, result.StartItemCount);
        Assert.Equal(91, result.EndItemCount);
        Assert.Contains(result.NewFiles, f => f.Contains("400000001.vpk"));
        Assert.Contains("可读工坊 VPK", result.VerdictNote);
        Assert.True(File.Exists(jsonl));
    }

    [Fact]
    public async Task Baseline_partial_row_is_read_once_when_completed_in_last_poll_interval()
    {
        var start = new FileInfo(_logPath).Length;
        File.AppendAllText(_logPath, "[2026-11-24 10:00:01] [AppID 550] Subscribed items changed. Number of ", new UTF8Encoding(false));
        var run = new DiscoveryTrial().RunAsync(_installation, _root, Path.Combine(_root, "timeline.jsonl"),
            duration: TimeSpan.FromMilliseconds(400), pollInterval: TimeSpan.FromSeconds(2),
            externalToken: TestContext.Current.CancellationToken);
        File.AppendAllText(_logPath, "items: 91 (update time: 91)\r\n", new UTF8Encoding(false));
        var result = await run;
        Assert.Equal(90, result.StartItemCount);
        Assert.Equal(91, result.EndItemCount);
        Assert.Equal(1, result.SubscriptionChangeCount);
        Assert.Equal(start, result.LogOffsetStart);
        Assert.Equal(new FileInfo(_logPath).Length, result.LogOffsetEnd);
        Assert.Equal(TimeSpan.Zero, result.StartedUtc.Offset);
        Assert.Equal(TimeSpan.Zero, result.EndedUtc.Offset);
    }

    [Theory]
    [InlineData(89, "notes.txt")]
    [InlineData(91, "notes.txt")]
    [InlineData(91, "workshop/400000003.vpk")]
    public async Task Unrelated_or_invalid_new_files_cannot_confirm_a_download(int count, string relative)
    {
        var token = TestContext.Current.CancellationToken;
        var run = new DiscoveryTrial().RunAsync(_installation, _root, Path.Combine(_root, "trial.jsonl"),
            duration: TimeSpan.FromSeconds(4), pollInterval: TimeSpan.FromMilliseconds(250), externalToken: token);
        await Task.Delay(400, token);
        AppendChange(count);
        File.WriteAllText(Path.Combine(_installation.AddonsRoot, relative), "not a package");
        var result = await run;
        Assert.Equal(DiscoveryVerdict.ListOnly, result.Verdict);
        Assert.Contains(relative, result.NewFiles);
    }

    [Fact]
    public async Task ListOnly_when_log_changes_but_no_file()
    {
        var jsonl = Path.Combine(_root, "timeline.jsonl");
        var trial = new DiscoveryTrial();

        var run = trial.RunAsync(
            _installation,
            _root,
            jsonl,
            duration: TimeSpan.FromSeconds(6),
            pollInterval: TimeSpan.FromSeconds(2), externalToken: TestContext.Current.CancellationToken);

        await Task.Delay(1500, cancellationToken: TestContext.Current.CancellationToken);
        AppendChange(91);

        var result = await run;

        Assert.Equal(DiscoveryVerdict.ListOnly, result.Verdict);
        Assert.Equal(1, result.SubscriptionChangeCount);
        Assert.Empty(result.NewFiles);
        Assert.Contains("无法判断", result.VerdictNote);
    }

    [Fact]
    public async Task FileOnly_when_file_appears_without_log_change()
    {
        var jsonl = Path.Combine(_root, "timeline.jsonl");
        var trial = new DiscoveryTrial();

        var run = trial.RunAsync(
            _installation,
            _root,
            jsonl,
            duration: TimeSpan.FromSeconds(6),
            pollInterval: TimeSpan.FromSeconds(2), externalToken: TestContext.Current.CancellationToken);

        await Task.Delay(1500, cancellationToken: TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(_installation.WorkshopAddonsRoot, "400000002.vpk"), new byte[128], cancellationToken: TestContext.Current.CancellationToken);

        var result = await run;

        Assert.Equal(DiscoveryVerdict.FileOnly, result.Verdict);
        Assert.Equal(0, result.SubscriptionChangeCount);
        Assert.NotEmpty(result.NewFiles);
        Assert.Contains("不要据此判定 D 成立", result.VerdictNote);
    }

    [Fact]
    public async Task NotObserved_when_nothing_happens()
    {
        var jsonl = Path.Combine(_root, "timeline.jsonl");
        var trial = new DiscoveryTrial();

        var result = await trial.RunAsync(
            _installation,
            _root,
            jsonl,
            duration: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromSeconds(2), externalToken: TestContext.Current.CancellationToken);

        Assert.Equal(DiscoveryVerdict.NotObserved, result.Verdict);
        Assert.Equal(0, result.SubscriptionChangeCount);
        Assert.Empty(result.NewFiles);
        Assert.Equal(90, result.StartItemCount);
    }

    [Fact]
    public async Task Inconclusive_when_log_is_missing()
    {
        File.Delete(_logPath);
        var jsonl = Path.Combine(_root, "timeline.jsonl");
        var trial = new DiscoveryTrial();

        var result = await trial.RunAsync(
            _installation,
            _root,
            jsonl,
            duration: TimeSpan.FromSeconds(4),
            pollInterval: TimeSpan.FromSeconds(2), externalToken: TestContext.Current.CancellationToken);

        Assert.Equal(DiscoveryVerdict.Inconclusive, result.Verdict);
        Assert.Contains(result.Diagnostics, d => d.Contains("L1 观测缺席"));
    }

    [Fact]
    public void Serialize_produces_readable_json_with_verdict()
    {
        var result = new DiscoveryTrialResult
        {
            StartedUtc = DateTimeOffset.Now,
            EndedUtc = DateTimeOffset.Now,
            DurationSeconds = 1,
            AppId = 550,
            Verdict = DiscoveryVerdict.NotObserved,
            VerdictNote = "测试",
        };

        var json = DiscoveryTrial.Serialize(result);

        Assert.Contains("d-not-observed", json);
        Assert.Contains("Verdict", json);
    }
}
