using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class CrashAttributionTests
{
    private static readonly CrashSuspectMod Campaign = new()
    {
        StableKey = "campaign", DisplayName = "UnrelatedCampaign", Reason = "Map warning",
        MatchedPaths = ["maps/city.bsp", "maps/roof.bsp"],
        ResourceWarnings = [new(ResourceWarningKind.MapMaterials, "maps/city.bsp", "2")],
    };

    [Theory]
    [InlineData("materialsystem.dll", "", "贴图材质")]
    [InlineData("vscript.dll", "", "玩法脚本")]
    [InlineData(null, "Server is enforcing consistency for this file: models/items/test.mdl", "联机一致性")]
    [InlineData(null, "", "游戏异常退出")]
    public void Most_matching_paths_do_not_establish_cause(string? module, string message, string category)
    {
        var diagnosis = CrashAnalyzer.DiagnoseRootCause(-1, 100, 200, module, null,
            ["Particles: Missing 'particles/effect.pcf'", message], [Campaign], null);
        Assert.Contains(category, diagnosis.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(Campaign.DisplayName, diagnosis.Advice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sv_consistency 0", false)]
    [InlineData("\"sv_consistency\" = \"1\"", false)]
    [InlineData("Error reading materials/consistency/panel.vmt", false)]
    [InlineData("Player : Server is enforcing consistency for this file: models/items/demo.mdl", false)]
    [InlineData("Server is enforcing consistency for this file: models/items/test.mdl", true)]
    [InlineData("Disconnected: Server is enforcing consistency for this file:", true)]
    [InlineData("Consistency check failed for models/items/test.mdl", true)]
    public void Consistency_rejection_requires_an_actual_failure(string line, bool rejected)
    {
        var diagnosis = CrashAnalyzer.DiagnoseRootCause(0, 100, 200, null, null, [line], [], null);
        Assert.Equal(rejected, diagnosis.Title.Contains("sv_consistency", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Server is enforcing consistency for this file:\nmodels/items/test.mdl", true)]
    [InlineData("Disconnect: Server is enforcing consistency for this file:\n  \"models\\items\\test.mdl\"  ", true)]
    [InlineData("Player : Server is enforcing consistency for this file:\nmodels/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file:\nPlayer : models/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file:\nMap: roof\nmodels/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file:\n\nmodels/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file: models/other.mdl\nmodels/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file:\nC:/unrelated/models/items/test.mdl", false)]
    [InlineData("Server is enforcing consistency for this file:\nother/../models/items/test.mdl", false)]
    [InlineData("Consistency check failed for a different file:\nmodels/items/test.mdl", false)]
    public void Split_rejection_only_links_the_immediately_following_resource(string log, bool matches)
    {
        var report = ReadRejection(log);
        Assert.Equal(matches, report.SuspectMods.Count > 0);
        if (matches)
        {
            Assert.Equal("models/items/test.mdl", Assert.Single(Assert.Single(report.SuspectMods).MatchedPaths));
            Assert.Equal(log.Split('\n').Select(line => line.Trim()), report.KeyErrorLines);
        }
    }

    [Fact]
    public void Rejection_cannot_collect_a_path_from_another_session_or_log_sample()
    {
        const string header = "Server is enforcing consistency for this file:\n";
        const string item = "models/items/test.mdl";
        var sampled = ReadRejection(header + new string('x', 3 * 1024 * 1024) + "\n" + item);
        Assert.True(sampled.IsConsoleSampled);
        Assert.Empty(sampled.SuspectMods);
        var separated = ReadRejection(header + "\n" + item + "\n" + new string('x', 3 * 1024 * 1024));
        Assert.True(separated.IsConsoleSampled);
        Assert.Empty(separated.SuspectMods);
        var later = ReadRejection(item, header);
        Assert.Empty(later.SuspectMods);
        Assert.Empty(later.KeyErrorLines);
    }

    private static CrashDiagnosisReport ReadRejection(string log, string previous = "")
    {
        var root = Directory.CreateTempSubdirectory("safehouse-rejection-");
        try
        {
            var game = new GameInstallation
            {
                SteamLibraryRoot = root.FullName, InstallRoot = root.FullName,
                GameDataRoot = Path.Combine(root.FullName, "left4dead2"),
                InstallDirectoryName = "fixture", ManifestValid = true, IsUsable = true,
            };
            Directory.CreateDirectory(game.WorkshopAddonsRoot);
            File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"workshop\\999999.vpk\" \"1\"\n}\n");
            VpkPatchWriter.WriteVpk1(Path.Combine(game.WorkshopAddonsRoot, "999999.vpk"),
                new Dictionary<string, byte[]> { ["models/items/test.mdl"] = [1] });
            var path = Path.Combine(game.GameDataRoot, "console.log");
            File.WriteAllText(path, previous);
            var checkpoint = CrashAnalyzer.CaptureConsole(game.GameDataRoot);
            File.AppendAllText(path, log);
            return new CrashAnalyzer(root.FullName).Analyze(game, 0, 100, 200,
                DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(5), consoleCheckpoint: checkpoint);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Printed_setting_is_kept_in_the_log_and_only_actual_rejections_have_a_provider()
    {
        const string setting = "sv_consistency 0";
        const string rejection = "Server is enforcing consistency for this file: models/items/test.mdl";
        var clean = ReadRejection(setting);
        Assert.Empty(clean.KeyErrorLines);
        Assert.Equal(setting, Assert.Single(clean.ConsoleLogTail));
        var stale = clean with
        {
            PrimaryCauseTitle = "联机一致性校验未通过 (sv_consistency)", KeyErrorLines = [setting],
        };
        Assert.DoesNotContain("sv_consistency", CrashAnalyzer.ConsistentDiagnosis(stale).PrimaryCauseTitle);
        var report = ReadRejection(setting + "\n" + rejection);
        Assert.Equal(rejection, Assert.Single(report.KeyErrorLines));
        Assert.Contains("sv_consistency", report.PrimaryCauseTitle, StringComparison.Ordinal);
        Assert.Equal("models/items/test.mdl", Assert.Single(Assert.Single(report.SuspectMods).MatchedPaths));
    }

    [Fact]
    public void Old_report_keeps_actual_evidence_without_singling_out_the_campaign()
    {
        var report = new CrashDiagnosisReport
        {
            ReportId = "test", CapturedUtc = DateTimeOffset.UtcNow, IsAbnormalExit = true, ExitCode = -1,
            PrimaryCauseTitle = "玩法脚本 / 服务端逻辑报错", PrimaryCauseExplanation = "VScript", FaultingModule = "vscript.dll",
            SuggestedAction = $"优先停用嫌疑脚本 MOD「{Campaign.DisplayName}」。",
            KeyErrorLines = ["AN ERROR HAS OCCURED in scripts/vscripts/test.nut"], ConsoleLogTail = [],
            SuspectMods = [Campaign], EnabledModNames = [Campaign.DisplayName],
        };
        var projected = CrashAnalyzer.ConsistentDiagnosis(report);
        Assert.Equal(report.PrimaryCauseTitle, projected.PrimaryCauseTitle);
        Assert.DoesNotContain(Campaign.DisplayName, projected.SuggestedAction, StringComparison.Ordinal);
        Assert.Contains(Campaign.DisplayName, report.SuggestedAction, StringComparison.Ordinal);
        Assert.Same(Campaign, Assert.Single(projected.SuspectMods));
        Assert.Same(report.KeyErrorLines, projected.KeyErrorLines);
    }
}
