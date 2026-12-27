using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Diagnostics;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class Rc6DiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("safehouse-rc6-diagnostics-");
    private CrashAnalyzer Analyzer => new(_root.FullName);

    public void Dispose() => _root.Delete(recursive: true);

    private CrashDiagnosisReport Analyze(string line, int? exitCode = 0, double workingSet = 100, double virtualMb = 150)
    {
        var game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName, InstallRoot = _root.FullName,
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"),
            InstallDirectoryName = "fixture", ManifestValid = true, IsUsable = true,
        };
        Directory.CreateDirectory(game.WorkshopAddonsRoot);
        var started = DateTimeOffset.UtcNow.AddSeconds(-1);
        File.WriteAllText(Path.Combine(game.GameDataRoot, "console.log"), line);
        return Analyzer.Analyze(game, exitCode, workingSet, virtualMb, started, TimeSpan.FromSeconds(1));
    }

    private (string Summary, JsonDocument Data) Export(CrashDiagnosisReport report, bool full)
    {
        var path = Path.Combine(_root.FullName, full ? "private.zip" : "summary.zip");
        Analyzer.ExportReportZip(report, path, includePrivateDetails: full);
        using var zip = ZipFile.OpenRead(path);
        using var summary = new StreamReader(zip.GetEntry("00-崩溃诊断摘要.txt")!.Open());
        using var data = zip.GetEntry("01-report.json")!.Open();
        return (summary.ReadToEnd(), JsonDocument.Parse(data));
    }

    [Theory]
    [InlineData(0, 100, 2860)]
    [InlineData(0, 2500, 100)]
    [InlineData(null, 100, 2850)]
    public void R09_memory_peak_alone_is_only_a_warning_in_ui_data_and_both_exports(
        int? code, double workingSet, double virtualMb)
    {
        var report = Analyze("", code, workingSet, virtualMb);
        Assert.False(report.IsAbnormalExit);
        Assert.Equal(CrashAnalyzer.MemoryWarningTitle, report.PrimaryCauseTitle);
        Assert.Equal(report.PrimaryCauseTitle, Analyzer.LoadLatest()!.PrimaryCauseTitle);
        foreach (var full in new[] { false, true })
        {
            var (summary, json) = Export(report, full);
            using (json)
            {
                Assert.False(json.RootElement.GetProperty(full ? "IsAbnormalExit" : "Abnormal").GetBoolean());
                Assert.Equal(report.PrimaryCauseTitle,
                    json.RootElement.GetProperty(full ? "PrimaryCauseTitle" : "Category").GetString());
                Assert.DoesNotContain("闪退", summary, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("no engine error detected", false)]
    [InlineData("No Host_Error detected", false)]
    [InlineData("Engine Error: none", false)]
    [InlineData("Engine Error: 0", false)]
    [InlineData("0 Engine Error detected.", false)]
    [InlineData("Host_Error: none.bsp could not be loaded", true)]
    [InlineData("Engine Error: not present", false)]
    [InlineData("00:00:03.0 Host_Error: invalid model", true)]
    [InlineData("Host_Error: Not found: map.bsp", true)]
    [InlineData("Host_Error: none of the maps are installed", true)]
    [InlineData("Engine Error: none. Host_Error: invalid string", true)]
    [InlineData("Engine Error: 0x80004005", true)]
    [InlineData("Engine Error not found", false)]
    [InlineData("no engine error detected\nHost_Error: invalid string", true)]
    [InlineData("no engine error detected. Engine Error: invalid model", true)]
    [InlineData("Host_Error: bad string", true)]
    [InlineData("ED_Alloc: no free edicts", true)]
    public void R09_negation_preserves_actual_engine_failures_and_raw_lines(string line, bool abnormal)
    {
        var report = Analyze(line);
        Assert.Equal(abnormal, report.IsAbnormalExit);
        Assert.Equal(line, string.Join("\n", report.ConsoleLogTail));
        var summary = Analyzer.FormatPlainTextSummary(report);
        Assert.Contains(abnormal ? "退出状态　异常" : "退出状态　正常", summary, StringComparison.Ordinal);
        if (abnormal) Assert.DoesNotContain("正常退出", report.PrimaryCauseTitle, StringComparison.Ordinal);
        else Assert.DoesNotContain("异常退出", report.PrimaryCauseTitle, StringComparison.Ordinal);
    }

    [Fact]
    public void R09_negation_cannot_clear_nonzero_exit_and_summary_rounding_does_not_create_an_alarm()
    {
        var failed = Analyze("No Engine Error detected", -1, 100, 2860);
        Assert.True(failed.IsAbnormalExit);
        Assert.Contains("内存耗尽", failed.PrimaryCauseTitle, StringComparison.Ordinal);
        var below = Analyze("", 0, 100, 2849.8);
        Assert.False(below.IsAbnormalExit);
        Assert.DoesNotContain(CrashAnalyzer.MemoryWarningTitle, Analyzer.FormatPlainTextSummary(below), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R09_old_false_diagnosis_is_repaired_for_reload_and_export_without_rewriting_history(bool negated)
    {
        var original = Analyze("", 0, 100, negated ? 100 : 2860) with
        {
            PrimaryCauseTitle = negated ? "游戏引擎报错，异常退出" : "32 位进程内存耗尽闪退 (OOM)",
            IsAbnormalExit = negated,
            KeyErrorLines = negated ? ["no engine error detected"] : [],
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(original);
        File.WriteAllBytes(Analyzer.LatestReportPath, bytes);
        var restored = Analyzer.LoadLatest()!;
        Assert.False(restored.IsAbnormalExit);
        Assert.NotEqual(original.PrimaryCauseTitle, restored.PrimaryCauseTitle);
        Assert.Equal(original.KeyErrorLines, restored.KeyErrorLines);
        foreach (var full in new[] { true, false })
        {
            var (summary, json) = Export(original, full);
            using (json)
            {
                Assert.False(json.RootElement.GetProperty(full ? "IsAbnormalExit" : "Abnormal").GetBoolean());
                Assert.Contains(restored.PrimaryCauseTitle, summary, StringComparison.Ordinal);
                Assert.DoesNotContain(original.PrimaryCauseTitle, summary, StringComparison.Ordinal);
            }
        }
        Assert.Equal(bytes, File.ReadAllBytes(Analyzer.LatestReportPath));
    }

    [Fact]
    public void R16_decimal_exit_code_is_invariant_in_text_and_full_zip()
    {
        var previous = CultureInfo.CurrentCulture;
        var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        custom.NumberFormat.NegativeSign = "CUSTOM-";
        try
        {
            CultureInfo.CurrentCulture = custom;
            var report = Analyze("", -42);
            Assert.Contains("0xFFFFFFD6 / -42", Analyzer.FormatPlainTextSummary(report, true), StringComparison.Ordinal);
            Assert.Contains("退出代码　FFFFFFD6", Analyzer.FormatPlainTextSummary(report), StringComparison.Ordinal);
            var (summary, json) = Export(report, full: true);
            using (json)
            {
                Assert.Equal(-42, json.RootElement.GetProperty("ExitCode").GetInt32());
                Assert.Contains("0xFFFFFFD6 / -42", summary, StringComparison.Ordinal);
                Assert.DoesNotContain("CUSTOM-", summary, StringComparison.Ordinal);
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
