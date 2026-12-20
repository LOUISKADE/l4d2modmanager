using System.Text;
using L4D2Mods.Infrastructure.Verification;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// 状态汇总的核心契约：**没有证据就是 not-tested**，不因为代码写了就标可用。
/// </summary>
public sealed class StatusReporterTests : IDisposable
{
    private readonly string _dir;

    public StatusReporterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"l4d2mods-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private void WriteEvidence(string fileName, string json) =>
        File.WriteAllText(Path.Combine(_dir, fileName), json, new UTF8Encoding(false));

    [Fact]
    public void Empty_directory_reports_everything_not_tested()
    {
        var report = new StatusReporter().Build(_dir);

        Assert.Equal(3, report.Capabilities.Count);

        // D 和 R 没有证据 → not-tested；P 永远是 local-only（根本没有下载通道）
        Assert.Equal(CapabilityState.NotTested, report.Capabilities.Single(c => c.Code == "D").State);
        Assert.Equal(CapabilityState.NotTested, report.Capabilities.Single(c => c.Code == "R").State);
        Assert.Equal(CapabilityState.LocalOnly, report.Capabilities.Single(c => c.Code == "P").State);
        Assert.All(report.Capabilities, c => Assert.False(c.Promotable));
    }

    [Fact]
    public void Missing_directory_is_handled_with_warning()
    {
        var report = new StatusReporter().Build(Path.Combine(_dir, "nope"));

        Assert.Contains(report.Warnings, w => w.Contains("证据目录不存在"));
        Assert.Equal(CapabilityState.NotTested, report.Capabilities.Single(c => c.Code == "D").State);
        Assert.Equal(CapabilityState.LocalOnly, report.Capabilities.Single(c => c.Code == "P").State);
    }

    [Fact]
    public void Confirmed_dtrial_marks_d_verified_but_warns_about_single_run()
    {
        WriteEvidence("dtrial-20261125-030000.json",
            "{ \"verdict\": \"d-confirmed\", \"verdictNote\": \"订阅列表变化 1 次并有新文件落盘\" }");

        var report = new StatusReporter().Build(_dir);
        var d = report.Capabilities.Single(c => c.Code == "D");

        Assert.Equal(CapabilityState.Verified, d.State);
        Assert.True(d.Promotable);
        Assert.Contains("单次成功不足以声称稳定可用", string.Join(";", report.Warnings));
    }

    [Fact]
    public void Not_observed_dtrial_marks_d_not_observed()
    {
        WriteEvidence("dtrial-20261125-030000.json",
            "{ \"verdict\": \"d-not-observed\", \"verdictNote\": \"观察期内没有变化\" }");

        var d = new StatusReporter().Build(_dir).Capabilities.Single(c => c.Code == "D");

        Assert.Equal(CapabilityState.NotObserved, d.State);
        Assert.False(d.Promotable);
    }

    [Fact]
    public void File_only_verdict_is_inconclusive()
    {
        WriteEvidence("dtrial-20261125-030000.json",
            "{ \"verdict\": \"d-file-only\", \"verdictNote\": \"有文件但日志无变化\" }");

        var d = new StatusReporter().Build(_dir).Capabilities.Single(c => c.Code == "D");

        Assert.Equal(CapabilityState.Inconclusive, d.State);
    }

    [Fact]
    public void Baseline_alone_is_not_reuse_evidence()
    {
        WriteEvidence("rtrial-baseline.json", "{ \"installRoot\": \"C:\\\\x\" }");

        var r = new StatusReporter().Build(_dir).Capabilities.Single(c => c.Code == "R");

        Assert.Equal(CapabilityState.NotTested, r.State);
        Assert.Contains("没有对照结果", r.Evidence);
    }

    [Fact]
    public void Reused_verdict_marks_r_verified()
    {
        WriteEvidence("rtrial-baseline.json", "{ \"installRoot\": \"C:\\\\x\" }");
        WriteEvidence("rtrial-20261125-031000.json", "{ \"verdict\": \"r-reused\" }");

        var report = new StatusReporter().Build(_dir);
        var r = report.Capabilities.Single(c => c.Code == "R");

        Assert.Equal(CapabilityState.Verified, r.State);
        Assert.Contains("单次启动对照仍不足以排除", string.Join(";", report.Warnings));
    }

    [Fact]
    public void Prefetch_is_always_local_only()
    {
        WriteEvidence("logfeed-real-20261125.json", "{ \"totalEvents\": 159 }");

        var p = new StatusReporter().Build(_dir).Capabilities.Single(c => c.Code == "P");

        Assert.Equal(CapabilityState.LocalOnly, p.State);
        Assert.False(p.Promotable);
        Assert.Contains("没有任何下载通道", p.Detail);
    }

    [Fact]
    public void One_report_file_can_cover_multiple_milestones()
    {
        WriteEvidence("T00-T01-report.md", "# 阶段回执");

        var report = new StatusReporter().Build(_dir);

        Assert.True(report.Milestones.Single(m => m.Id == "T00").HasReport);
        Assert.True(report.Milestones.Single(m => m.Id == "T01").HasReport);
        Assert.False(report.Milestones.Single(m => m.Id == "T09").HasReport);
    }

    [Fact]
    public void Latest_dtrial_wins()
    {
        WriteEvidence("dtrial-20261125-030000.json", "{ \"verdict\": \"d-not-observed\" }");
        WriteEvidence("dtrial-20261125-031000.json", "{ \"verdict\": \"d-confirmed\" }");

        var d = new StatusReporter().Build(_dir).Capabilities.Single(c => c.Code == "D");

        Assert.Equal(CapabilityState.Verified, d.State);
        Assert.Equal("dtrial-20261125-031000.json", d.Evidence);
    }
}
