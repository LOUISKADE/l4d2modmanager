using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Packing;
using ValvePak;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// T07 后半：导入规划。只算不写 —— 所有断言都检查计划，不检查文件被复制。
/// </summary>
public sealed class ModPackImporterTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public ModPackImporterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-imp-{Guid.NewGuid():N}");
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
    private string WorkshopRoot => _installation.WorkshopAddonsRoot;

    private static void WriteVpk(string path, string title)
    {
        using var package = new Package();
        package.AddFile(
            "addoninfo.txt",
            Encoding.UTF8.GetBytes($"\"AddonInfo\"{{\"addonTitle\"\"{title}\"}}"),
            multiChunk: false);
        package.Write(path, repack: false);
    }

    private static string Sha(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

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

    /// <summary>造一个带单条目的 ZIP 包，载荷是一个临时文件。</summary>
    private string MakePack(string itemKey, string title, string memberName, byte[] payloadBytes, bool withPayload)
    {
        var packPath = Path.Combine(_root, $"pack-{Guid.NewGuid():N}.l4d2pack");
        var sha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        var member = new ModPackMember
        {
            Name = memberName,
            Role = "vpk",
            Sha256 = sha,
            Bytes = payloadBytes.Length,
            Payload = withPayload ? $"payload/{sha}.vpk" : null,
        };

        var manifest = new ModPackManifest
        {
            Name = "测试包",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = itemKey,
                    WorkshopId = itemKey.StartsWith("workshop:", StringComparison.Ordinal) ? itemKey["workshop:".Length..] : null,
                    Source = itemKey.StartsWith("workshop:", StringComparison.Ordinal) ? "workshop" : "local",
                    Title = title,
                    Enabled = true,
                    Members = new[] { member },
                },
            },
        };

        using var zip = ZipFile.Open(packPath, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
        using (var stream = entry.Open())
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(ModPackExporter.SerializeManifest(manifest));
        }

        if (withPayload)
        {
            var payloadEntry = zip.CreateEntry(member.Payload!, CompressionLevel.NoCompression);
            using var target = payloadEntry.Open();
            target.Write(payloadBytes, 0, payloadBytes.Length);
        }

        return packPath;
    }

    [Fact]
    public void Empty_target_plans_to_import_every_item_with_payload()
    {
        var bytes = Encoding.UTF8.GetBytes("payload-content");
        var pack = MakePack("workshop:900000001", "远端包", "900000001.vpk", bytes, withPayload: true);
        WriteAddonList();

        var plan = new ModPackImporter().BuildPlan(pack, _installation);

        var item = Assert.Single(plan.Items);
        Assert.Equal(ImportAction.ImportFile, item.Action);
        Assert.Equal(1, plan.ImportCount);
        Assert.Equal(bytes.Length, plan.BytesToWrite);
        Assert.Null(item.LocalPath);
        Assert.Contains("包里带了文件", item.Reason);
    }

    [Fact]
    public void Existing_identical_file_is_reused()
    {
        var bytes = Encoding.UTF8.GetBytes("same-bytes");
        var localPath = Path.Combine(WorkshopRoot, "900000002.vpk");
        File.WriteAllBytes(localPath, bytes);

        var pack = MakePack("workshop:900000002", "本地也有", "900000002.vpk", bytes, withPayload: true);
        WriteAddonList(("workshop\\900000002.vpk", "1"));

        var plan = new ModPackImporter().BuildPlan(pack, _installation);

        var item = Assert.Single(plan.Items);
        Assert.Equal(ImportAction.Reuse, item.Action);
        Assert.Equal(localPath, item.LocalPath);
        Assert.Equal(Sha(localPath), item.LocalSha256);
        Assert.Contains("SHA-256 一致", item.Reason);
    }

    [Fact]
    public void Existing_different_file_is_reported_as_version_differs()
    {
        File.WriteAllBytes(Path.Combine(WorkshopRoot, "900000003.vpk"), Encoding.UTF8.GetBytes("local-version"));
        var pack = MakePack("workshop:900000003", "版本不同", "900000003.vpk", Encoding.UTF8.GetBytes("remote-version"), withPayload: true);
        WriteAddonList(("workshop\\900000003.vpk", "1"));

        var plan = new ModPackImporter().BuildPlan(pack, _installation);

        var item = Assert.Single(plan.Items);
        Assert.Equal(ImportAction.VersionDiffers, item.Action);
        Assert.Contains("版本差异", item.Reason);
        Assert.Contains("不默默覆盖", item.Reason);
    }

    [Fact]
    public void Manifest_only_pack_without_local_copy_needs_download()
    {
        var bytes = Encoding.UTF8.GetBytes("only-in-workshop");
        var pack = MakePack("workshop:900000004", "只引用", "900000004.vpk", bytes, withPayload: false);
        WriteAddonList();

        var plan = new ModPackImporter().BuildPlan(pack, _installation);

        var item = Assert.Single(plan.Items);
        Assert.Equal(ImportAction.NeedDownload, item.Action);
        Assert.Equal(1, plan.NeedDownloadCount);
        Assert.Contains("自己在工坊订阅", item.Reason);
    }

    [Fact]
    public void Manifest_only_pack_with_local_file_reuses_by_name_and_says_so()
    {
        var bytes = Encoding.UTF8.GetBytes("local-only");
        File.WriteAllBytes(Path.Combine(WorkshopRoot, "900000005.vpk"), bytes);

        // 纯清单：成员没有 payload，但有 sha256（导出时留空则无法比对）
        var pack = MakePack("workshop:900000005", "只引用", "900000005.vpk", bytes, withPayload: false);
        WriteAddonList(("workshop\\900000005.vpk", "0"));

        var plan = new ModPackImporter().BuildPlan(pack, _installation);

        var item = Assert.Single(plan.Items);
        // 包里有 sha256，所以会真算本地摘要并判定为一致
        Assert.Equal(ImportAction.Reuse, item.Action);
        Assert.NotNull(item.LocalSha256);
    }

    [Fact]
    public void Max_bytes_blocks_import_planning()
    {
        var bytes = new byte[2048];
        var pack = MakePack("workshop:900000006", "太大", "900000006.vpk", bytes, withPayload: true);
        WriteAddonList();

        var plan = new ModPackImporter().BuildPlan(pack, _installation, maxBytes: 1024);

        var item = Assert.Single(plan.Items);
        Assert.Contains("超过总量上限", item.Reason);
        Assert.Equal(0, plan.BytesToWrite);
    }

    [Fact]
    public void Missing_pack_reports_cleanly()
    {
        var plan = new ModPackImporter().BuildPlan(Path.Combine(_root, "nope.l4d2pack"), _installation);

        Assert.Empty(plan.Items);
        Assert.Contains(plan.Diagnostics, d => d.Contains("包不存在"));
    }

    [Fact]
    public void Wrong_app_id_is_rejected_before_planning()
    {
        var manifest = new ModPackManifest { Name = "别的游戏", AppId = 730, Items = Array.Empty<ModPackItem>() };
        var path = Path.Combine(_root, "wrong.l4d2mods.json");
        File.WriteAllText(path, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var plan = new ModPackImporter().BuildPlan(path, _installation);

        Assert.Empty(plan.Items);
        Assert.Contains(plan.Issues, i => i.Code == "app-id");
    }
}
