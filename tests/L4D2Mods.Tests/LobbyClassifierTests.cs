using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Lobby;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// F09 联机分类。核心断言两件事：分类有依据可查；**不产出 host**。
/// </summary>
public sealed class LobbyClassifierTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public LobbyClassifierTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-scope-{Guid.NewGuid():N}");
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

    private string AddonsRoot => _installation.AddonsRoot;

    private static void WriteVpk(string path, params string[] entryPaths)
    {
        using var package = new Package();
        foreach (var entryPath in entryPaths)
        {
            package.AddFile(entryPath, Encoding.UTF8.GetBytes("x"), multiChunk: false);
        }

        package.Write(path, repack: false);
    }

    private void WriteAddonList(params (string Key, string Value)[] entries)
    {
        var sb = new StringBuilder("\"AddonList\"\n{\n");
        foreach (var (key, value) in entries)
        {
            sb.Append($"\t\"{key}\"\t\t\"{value}\"\n");
        }

        sb.Append("}\n");
        File.WriteAllText(_installation.AddonListPath, sb.ToString(), new UTF8Encoding(false));
    }

    [Fact]
    public void Cosmetic_only_package_is_personal()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "skin.vpk"),
            "materials/models/v_models/skin.vtf",
            "models/v_models/skin.mdl",
            "sound/weapons/skin.wav");
        WriteAddonList(("skin.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(report.Items);
        Assert.Equal(LobbyScope.Personal, item.Scope);
        Assert.Equal("heuristic", item.EvidenceLevel);
        Assert.Contains("外观资源", item.Reason);
        Assert.Contains(item.Evidences, e => e.Kind == "materials" && e.EntryCount == 1);
        Assert.Contains(item.Evidences, e => e.Kind == "models" && e.EntryCount == 1);
        Assert.Contains(item.Evidences, e => e.Kind == "sound" && e.EntryCount == 1);
    }

    [Fact]
    public void Package_with_missions_is_all()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "campaign.vpk"),
            "missions/deadcenter.txt",
            "materials/mapstuff.vtf");
        WriteAddonList(("campaign.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(report.Items);
        Assert.Equal(LobbyScope.All, item.Scope);
        Assert.Contains("missions", item.Reason);
        Assert.Contains("全员一致", item.Reason);
        Assert.Equal(1, report.AllCount);
    }

    [Fact]
    public void Package_with_scripts_is_review_and_never_host()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "ai.vpk"),
            "scripts/vscripts/director_ai.nut",
            "materials/hud/icon.vtf");
        WriteAddonList(("ai.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(report.Items);
        Assert.Equal(LobbyScope.Review, item.Scope);
        Assert.NotEqual(LobbyScope.Host, item.Scope);
        Assert.Contains("scripts", item.Reason);
        Assert.Contains("不猜 host", item.Reason);
        Assert.Equal(0, report.HostCount);
    }

    [Fact]
    public void Mixed_package_is_review()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "mixed.vpk"),
            "materials/a.vtf",
            "particles/b.pcf",
            "scripts/c.txt");
        WriteAddonList(("mixed.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(LobbyScope.Review, Assert.Single(report.Items).Scope);
    }

    [Fact]
    public void Disabled_or_unlisted_packages_are_skipped()
    {
        WriteVpk(Path.Combine(AddonsRoot, "on.vpk"), "materials/a.vtf");
        WriteVpk(Path.Combine(AddonsRoot, "off.vpk"), "materials/b.vtf");
        WriteVpk(Path.Combine(AddonsRoot, "unlisted.vpk"), "materials/c.vtf");
        WriteAddonList(("on.vpk", "1"), ("off.vpk", "0"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, report.EnabledMods);
        Assert.Single(report.Items);
    }

    [Fact]
    public void Host_count_is_always_zero_in_this_version()
    {
        WriteVpk(Path.Combine(AddonsRoot, "a.vpk"), "scripts/vscripts/x.nut");
        WriteVpk(Path.Combine(AddonsRoot, "b.vpk"), "materials/y.vtf");
        WriteVpk(Path.Combine(AddonsRoot, "c.vpk"), "missions/z.txt");
        WriteAddonList(("a.vpk", "1"), ("b.vpk", "1"), ("c.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, report.HostCount);
        Assert.DoesNotContain(report.Items, i => i.Scope == LobbyScope.Host);
        Assert.Contains(report.Diagnostics, d => d.Contains("本版不产出 host"));
    }

    [Fact]
    public void Broken_package_goes_to_review_with_unknown_evidence()
    {
        File.WriteAllBytes(Path.Combine(AddonsRoot, "broken.vpk"), Encoding.UTF8.GetBytes("not a vpk"));
        WriteAddonList(("broken.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(report.Items);
        Assert.Equal(LobbyScope.Review, item.Scope);
        Assert.Equal("unknown", item.EvidenceLevel);
        Assert.Contains("读取目录失败", item.Reason);
    }

    [Fact]
    public void Navigation_mesh_only_map_files_do_not_force_everyone_to_install()
    {
        WriteVpk(
            Path.Combine(AddonsRoot, "navfix.vpk"),
            "maps/c1m1_hotel.nav",
            "materials/navfix.vtf");
        WriteAddonList(("navfix.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(report.Items);
        Assert.NotEqual(LobbyScope.All, item.Scope);
        Assert.Equal(0, report.AllCount);
    }

    [Fact]
    public void Bsp_map_files_still_force_everyone_to_install()
    {
        WriteVpk(Path.Combine(AddonsRoot, "realmap.vpk"), "maps/c1m1_hotel.bsp");
        WriteAddonList(("realmap.vpk", "1"));

        var report = new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(LobbyScope.All, Assert.Single(report.Items).Scope);
    }

    [Fact]
    public void Each_scope_carries_join_and_host_actions()
    {
        WriteVpk(Path.Combine(AddonsRoot, "map.vpk"), "missions/a.txt");
        WriteAddonList(("map.vpk", "1"));

        var item = Assert.Single(new LobbyClassifier().Classify(_installation, cancellationToken: TestContext.Current.CancellationToken).Items);

        Assert.False(string.IsNullOrWhiteSpace(item.JoinAction));
        Assert.False(string.IsNullOrWhiteSpace(item.HostAction));
        Assert.Contains("补齐", item.JoinAction);
    }
}
