using System.Text;
using L4D2Mods.Infrastructure.Steam;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 用本机 Steam 真实日志里出现过的句式做样本（见 docs/review-round3.md）。
/// 句式随 Steam 版本变化，解析失败一律降级为 other，绝不抛。
/// </summary>
public sealed class WorkshopLogReaderTests
{
    private const int AppId = 550;

    [Theory]
    [InlineData("[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 1795532043)", "changed", 91)]
    [InlineData("[2026-11-24 23:38:54] [AppID 550] Subscribed items did not change. Number of items: 91 (cache update time: 1795534734)", "unchanged", 91)]
    [InlineData("[2026-11-24 17:39:21] [AppID 550] Requesting updated subscription list", "request", null)]
    [InlineData("[2026-11-24 17:38:51] [AppID 550] Loaded workshop items in \"C:\\Program Files (x86)\\Steam\\steamapps\\workshop\" (0 installed, 0 needed)", "loaded", null)]
    [InlineData("[2026-11-24 23:38:54] [AppID 550] Skipping subscription list update. Last updated less than a day ago ( 1795532040 < 1795534734 ).", "skipped", null)]
    public void Parses_real_l4d2_lines(string line, string expectedKind, int? expectedCount)
    {
        var parsed = WorkshopLogReader.ParseLine(line, 1, AppId);

        Assert.NotNull(parsed);
        Assert.Equal(AppId, parsed!.AppId);
        Assert.Equal(expectedKind, parsed.Kind);
        Assert.Equal(expectedCount, parsed.ItemCount);
    }

    [Fact]
    public void Extracts_change_timestamp_and_update_time()
    {
        const string line = "[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 1795532043)";

        var parsed = WorkshopLogReader.ParseLine(line, 7, AppId);

        Assert.NotNull(parsed);
        Assert.Equal(2026, parsed!.Timestamp.Year);
        Assert.Equal(22, parsed.Timestamp.Hour);
        Assert.Equal(54, parsed.Timestamp.Minute);
        Assert.Equal(1795532043, parsed.UpdateTime);
        Assert.Equal(7, parsed.LineNumber);
        Assert.Equal(line, parsed.RawLine);
    }

    [Fact]
    public void Extracts_loaded_workshop_path_and_counts()
    {
        const string line = "[2026-11-24 17:38:51] [AppID 550] Loaded workshop items in \"C:\\Program Files (x86)\\Steam\\steamapps\\workshop\" (3 installed, 2 needed)";

        var parsed = WorkshopLogReader.ParseLine(line, 1, AppId);

        Assert.NotNull(parsed);
        Assert.Equal("loaded", parsed!.Kind);
        Assert.Equal(@"C:\Program Files (x86)\Steam\steamapps\workshop", parsed.WorkshopPath);
        Assert.Equal(3, parsed.InstalledCount);
        Assert.Equal(2, parsed.NeededCount);
    }

    [Theory]
    [InlineData("[2026-11-24 23:38:54] [AppID 730] Item change feed returned Ignored (revision 0, cursor 1795534719)")]
    [InlineData("completely unrelated garbage")]
    [InlineData("")]
    [InlineData("[not a timestamp] [AppID 550] Subscribed items changed. Number of items: 1 (update time: 1)")]
    public void Ignores_other_apps_and_malformed_lines(string line)
    {
        Assert.Null(WorkshopLogReader.ParseLine(line, 1, AppId));
    }

    [Fact]
    public void Scan_builds_change_timeline_and_last_counts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workshop_log_{Guid.NewGuid():N}.txt");
        var content = string.Join("\n", new[]
        {
            "[2026-11-06 02:21:24] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 100)",
            "[2026-11-06 03:00:00] [AppID 550] Subscribed items did not change. Number of items: 91 (cache update time: 200)",
            "[2026-11-18 08:45:13] [AppID 550] Subscribed items changed. Number of items: 90 (update time: 300)",
            "[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 400)",
            "[2026-11-24 22:54:52] [AppID 550] Subscribed items did not change. Number of items: 91 (cache update time: 500)",
            "[2026-11-24 23:00:00] [AppID 730] Subscribed items changed. Number of items: 81 (update time: 600)",
        });

        File.WriteAllText(path, content, new UTF8Encoding(false));
        try
        {
            var scan = new WorkshopLogReader().Scan(path, AppId, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(scan.Exists);
            Assert.Equal(5, scan.Events.Count);
            Assert.Equal(91, scan.LastKnownItemCount);
            Assert.Equal(3, scan.Events.Count(e => e.Kind == "changed"));
            Assert.NotNull(scan.LastChangeUtc);
            Assert.Equal(91, scan.LastChangeItemCount);
            Assert.Equal(TimeSpan.Zero, scan.LastChangeUtc!.Value.Offset);
            Assert.Equal(22, scan.LastChangeUtc.Value.ToLocalTime().Hour);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Scan_tail_only_reads_last_lines()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workshop_log_{Guid.NewGuid():N}.txt");
        var lines = Enumerable.Range(0, 500)
            .Select(i => $"[2026-11-2{i % 10} 00:00:0{i % 10}] [AppID 550] Subscribed items did not change. Number of items: {i} (cache update time: {i})")
            .ToList();

        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        try
        {
            var scan = new WorkshopLogReader().Scan(path, AppId, maxLines: 10, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(10, scan.Events.Count);
            // 末行是 i=499
            Assert.Equal(499, scan.LastKnownItemCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public void Tail_and_full_scan_keep_every_event_across_64KiB_while_the_writer_is_open(string nl, bool terminate)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workshop_log_{Guid.NewGuid():N}.txt");
        var lines = Enumerable.Range(1, 1200).Select(n =>
            $"[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: {n} (update time: {n}) 中文").ToArray();
        File.WriteAllText(path, string.Join(nl, lines) + (terminate ? nl : ""), new UTF8Encoding(true));
        try
        {
            using var writer = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var reader = new WorkshopLogReader();
            foreach (var count in new[] { 0, 1000, 1200, 1 })
            {
                var scan = reader.Scan(path, AppId, count, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Null(scan.Problem);
                Assert.Equal(count == 0 ? lines : lines[^count..], scan.Events.Select(e => e.RawLine).ToArray());
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Incremental_reader_commits_only_whole_UTF8_lines_even_across_rotation_and_split_CRLF()
    {
        var path = Path.GetTempFileName();
        var ct = TestContext.Current.CancellationToken;
        var reader = new WorkshopLogReader();
        try
        {
            const string complete = "[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 1)";
            File.WriteAllText(path, complete + "\r\n", new UTF8Encoding(true));
            var boundary = new FileInfo(path).Length;
            var next = Encoding.UTF8.GetBytes(complete.Replace("91", "92") + new string('x', 65536) + "中文");
            using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer.Write(next.AsSpan(0, next.Length - 1));
            writer.Flush();

            var first = reader.ReadFromOffset(path, 0, AppId, ct);
            Assert.Equal(91, Assert.Single(first.Events).ItemCount);
            Assert.Equal(boundary, first.NewOffset);
            writer.WriteByte(next[^1]);
            writer.WriteByte((byte)'\r');
            writer.Flush();
            var pending = reader.ReadFromOffset(path, first.NewOffset, AppId, ct);
            Assert.Empty(pending.Events);
            Assert.Equal(boundary, pending.NewOffset);

            writer.WriteByte((byte)'\n');
            writer.Flush();
            var second = reader.ReadFromOffset(path, pending.NewOffset, AppId, ct);
            var item = Assert.Single(second.Events);
            Assert.Equal(92, item.ItemCount);
            Assert.EndsWith("中文", item.RawLine);
            Assert.Equal(writer.Length, second.NewOffset);
            Assert.Empty(reader.ReadFromOffset(path, second.NewOffset, AppId, ct).Events);
            writer.Dispose();
            File.WriteAllText(path, complete + "\n", new UTF8Encoding(false));
            var rotated = reader.ReadFromOffset(path, second.NewOffset, AppId, ct);
            Assert.Equal(91, Assert.Single(rotated.Events).ItemCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Missing_log_is_reported_not_thrown()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workshop_log_missing_{Guid.NewGuid():N}.txt");

        var scan = new WorkshopLogReader().Scan(path, AppId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(scan.Exists);
        Assert.Empty(scan.Events);
        Assert.Null(scan.LastKnownItemCount);
    }

    [Fact]
    public void Since_filter_drops_older_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workshop_log_{Guid.NewGuid():N}.txt");
        File.WriteAllLines(path, new[]
        {
            "[2026-11-01 00:00:00] [AppID 550] Subscribed items changed. Number of items: 10 (update time: 1)",
            "[2026-11-20 00:00:00] [AppID 550] Subscribed items changed. Number of items: 20 (update time: 2)",
        }, new UTF8Encoding(false));

        try
        {
            var since = new DateTimeOffset(2026, 11, 10, 0, 0, 0, TimeSpan.FromHours(8));
            var scan = new WorkshopLogReader().Scan(path, AppId, since: since, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Single(scan.Events);
            Assert.Equal(20, scan.Events[0].ItemCount);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
