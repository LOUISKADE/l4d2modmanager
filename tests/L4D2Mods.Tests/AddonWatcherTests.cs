using System.Text;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Watching;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// AddonWatcher 的集成测试：真实文件系统 + 真实 FileSystemWatcher，全程用短时长控制。
/// 不追求覆盖稳定判定（那需要多轮核对，时间不稳定），只验证事件被捕获并落盘。
/// </summary>
public sealed class AddonWatcherTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _jsonl;

    public AddonWatcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-watcher-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        _jsonl = Path.Combine(_root, "watch.jsonl");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Captures_created_file_and_addonlist_change_within_run()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var watcher = new AddonWatcher(_installation, _jsonl, TimeSpan.FromSeconds(2));

        var runTask = watcher.RunAsync(cts.Token);

        // 给 watcher 时间挂上监听
        await Task.Delay(1200, cancellationToken: TestContext.Current.CancellationToken);

        var vpk = Path.Combine(_installation.WorkshopAddonsRoot, "900000001.vpk");
        await File.WriteAllBytesAsync(vpk, new byte[1024], cancellationToken: TestContext.Current.CancellationToken);

        await Task.Delay(600, cancellationToken: TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(
            _installation.AddonListPath,
            "\"AddonList\"\n{\n\t\"workshop\\900000001.vpk\"\t\t\"1\"\n}\n",
            new UTF8Encoding(false), cancellationToken: TestContext.Current.CancellationToken);

        await Task.Delay(600, cancellationToken: TestContext.Current.CancellationToken);

        var summary = await runTask;

        Assert.True(File.Exists(_jsonl));
        var events = ReadEvents(_jsonl);

        Assert.Contains(events, e => e.Kind == "watch-start");
        Assert.Contains(events, e => e.Kind == "watch-stop");

        var created = events.Where(e => e.Kind == "created" && e.RelativePath == "workshop/900000001.vpk").ToList();
        Assert.NotEmpty(created);
        Assert.All(created, e => Assert.Equal(1024, e.Bytes));

        var addonListChange = events.Where(e => e.Kind == "addonlist-changed").ToList();
        Assert.NotEmpty(addonListChange);
        Assert.Contains(addonListChange, e => e.AddedKeys is not null && e.AddedKeys.Contains("workshop/900000001.vpk"));

        Assert.True(summary.Sequence > 0);
        Assert.Equal(_jsonl, summary.OutputPath);
    }

    [Fact]
    public async Task Does_not_report_directories_as_file_events()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var watcher = new AddonWatcher(_installation, _jsonl, TimeSpan.FromSeconds(2));
        var runTask = watcher.RunAsync(cts.Token);

        await Task.Delay(1200, cancellationToken: TestContext.Current.CancellationToken);

        // 新建子目录，再往里面写文件
        var subDir = Path.Combine(_installation.AddonsRoot, "newfolder");
        Directory.CreateDirectory(subDir);
        await Task.Delay(400, cancellationToken: TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(subDir, "inner.vpk"), new byte[16], cancellationToken: TestContext.Current.CancellationToken);

        await Task.Delay(400, cancellationToken: TestContext.Current.CancellationToken);
        await runTask;

        var events = ReadEvents(_jsonl);

        Assert.DoesNotContain(events, e => e.RelativePath == "newfolder");
        Assert.Contains(events, e => e.RelativePath == "newfolder/inner.vpk");
    }

    [Fact]
    public async Task Baseline_files_are_not_reported_as_created()
    {
        var existing = Path.Combine(_installation.WorkshopAddonsRoot, "111000111.vpk");
        await File.WriteAllBytesAsync(existing, new byte[2048], cancellationToken: TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var watcher = new AddonWatcher(_installation, _jsonl, TimeSpan.FromSeconds(2));
        var summary = await watcher.RunAsync(cts.Token);

        var events = ReadEvents(_jsonl);
        Assert.DoesNotContain(events, e => e.Kind == "created");
        Assert.Equal(0, summary.CreatedCount);
        Assert.Equal(1, summary.FinalFileCount);
    }

    [Fact]
    public async Task Deleted_file_is_reported()
    {
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "222000222.vpk");
        await File.WriteAllBytesAsync(target, new byte[512], cancellationToken: TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var watcher = new AddonWatcher(_installation, _jsonl, TimeSpan.FromSeconds(2));
        var runTask = watcher.RunAsync(cts.Token);

        await Task.Delay(1500, cancellationToken: TestContext.Current.CancellationToken);
        File.Delete(target);
        await Task.Delay(800, cancellationToken: TestContext.Current.CancellationToken);
        await runTask;

        var events = ReadEvents(_jsonl);
        Assert.Contains(events, e => e.Kind == "deleted" && e.RelativePath == "workshop/222000222.vpk");
    }

    private static List<WatchEvent> ReadEvents(string path)
    {
        var result = new List<WatchEvent>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parsed = JsonSerializer.Deserialize<WatchEvent>(line);
            if (parsed is not null)
            {
                result.Add(parsed);
            }
        }

        return result;
    }
}
