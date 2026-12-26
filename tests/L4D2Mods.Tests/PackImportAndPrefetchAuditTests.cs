using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class PackImportAndPrefetchAuditTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;

    public PackImportAndPrefetchAuditTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-audit6-{Guid.NewGuid():N}");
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
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"workshop\\111.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed class ByteHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        }
    }

    private sealed class RedirectToEvilHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri("https://evil.example/payload.vpk");
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task Prefetcher_rejects_non_numeric_workshop_id_and_cross_domain_redirect()
    {
        using var http = new HttpClient(new RedirectToEvilHandler());
        var prefetcher = new WorkshopPrefetcher(_root, http, allowNonOfficialUrls: false);

        var badId = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = @"..\escape", FileUrl = "https://cdn.steamusercontent.com/x", FileSize = 10 },
            requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(badId.Success);
        Assert.Contains("无效", badId.Error);

        var redirected = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "7004", FileUrl = "https://cdn.steamusercontent.com/x", FileSize = 10 },
            requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(redirected.Success);
        Assert.Contains("非官方域名", redirected.Error);
        Assert.Empty(Directory.GetFiles(_installation.WorkshopAddonsRoot, "7004.vpk"));
    }

    [Fact]
    public void Oversized_manifest_over_16mb_is_rejected_cleanly_before_planning_or_writing()
    {
        var bigManifest = Path.Combine(_root, "oversized.l4d2mods.json");
        using (var fs = File.Create(bigManifest))
        {
            fs.SetLength(ModPackInspector.MaxManifestBytes + 4096);
        }

        var addonBefore = File.ReadAllBytes(_installation.AddonListPath);

        var insp = new ModPackInspector().Inspect(bigManifest);
        Assert.False(insp.Ok);
        Assert.Contains(insp.Issues, i => i.Code == "manifest-too-large");

        var plan = new ModPackImporter().BuildPlan(bigManifest, _installation);
        Assert.Null(plan.Manifest);
        Assert.Contains(plan.Issues, i => i.Code == "manifest-too-large");

        var install = new ModPackInstaller(_root).Install(bigManifest, _installation, commit: true, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(install.Success);
        Assert.Equal("inspect", install.Stage);
        Assert.Equal(addonBefore, File.ReadAllBytes(_installation.AddonListPath));
    }

    [Fact]
    public async Task Prefetch_respects_manifest_disabled_state_sha256_match_mismatch_unverified_and_existing_file()
    {
        var sampleVpkPath = Path.Combine(_root, "sample.vpk");
        VpkPatchWriter.WriteVpk1(sampleVpkPath, new Dictionary<string, byte[]>
        {
            ["materials/ui/test.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { }"),
        });
        var vpkBytes = File.ReadAllBytes(sampleVpkPath);
        var goodSha = Convert.ToHexString(SHA256.HashData(vpkBytes)).ToLowerInvariant();

        using var http = new HttpClient(new ByteHandler(vpkBytes));
        var prefetcher = new WorkshopPrefetcher(_root, http, allowNonOfficialUrls: true);

        // 1. Manifest says disabled + matching SHA256 -> downloads & writes Enabled=false!
        var r1 = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "7001", Title = "DisabledMod", FileUrl = "http://localhost/7001.vpk", FileSize = vpkBytes.Length },
            requireGameStopped: false,
            desiredEnabledState: false,
            expectedSha256: goodSha,
            expectedBytes: vpkBytes.Length,
            overwriteExisting: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(r1.Success, r1.Error);
        Assert.True(r1.Downloaded);
        Assert.True(r1.ConfigApplied);
        Assert.False(r1.VersionUnverified);
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\7001.vpk")!.Enabled);

        // 2. SHA256 mismatch -> VersionMismatch=true, no VPK written, addonlist untouched
        var addonBeforeMismatch = File.ReadAllBytes(_installation.AddonListPath);
        var r2 = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "7002", Title = "MismatchMod", FileUrl = "http://localhost/7002.vpk", FileSize = vpkBytes.Length },
            requireGameStopped: false,
            desiredEnabledState: true,
            expectedSha256: new string('0', 64),
            expectedBytes: vpkBytes.Length,
            overwriteExisting: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(r2.Success);
        Assert.True(r2.VersionMismatch);
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "7002.vpk")));
        Assert.Equal(addonBeforeMismatch, File.ReadAllBytes(_installation.AddonListPath));

        // 3. Missing SHA256 -> succeeds with VersionUnverified=true
        var r3 = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "7003", Title = "UnverifiedMod", FileUrl = "http://localhost/7003.vpk", FileSize = vpkBytes.Length },
            requireGameStopped: false,
            desiredEnabledState: true,
            expectedSha256: null,
            expectedBytes: null,
            overwriteExisting: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(r3.Success, r3.Error);
        Assert.True(r3.VersionUnverified);

        // 4. Existing local VPK with overwriteExisting=false -> refuses to overwrite
        var existingPath = Path.Combine(_installation.WorkshopAddonsRoot, "7003.vpk");
        var existingBefore = File.ReadAllBytes(existingPath);
        var r4 = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "7003", Title = "ExistingMod", FileUrl = "http://localhost/7003.vpk", FileSize = vpkBytes.Length },
            requireGameStopped: false,
            desiredEnabledState: false,
            expectedSha256: goodSha,
            expectedBytes: vpkBytes.Length,
            overwriteExisting: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(r4.Success);
        Assert.Equal(existingBefore, File.ReadAllBytes(existingPath));
    }

    [Fact]
    public void All_reused_pack_with_config_diff_applies_zero_file_copies_and_updates_addonlist()
    {
        var vpkPath = Path.Combine(_installation.WorkshopAddonsRoot, "111.vpk");
        VpkPatchWriter.WriteVpk1(vpkPath, new Dictionary<string, byte[]> { ["materials/ui/x.vmt"] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" {}") });
        var origTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(vpkPath, origTime);
        var origSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(vpkPath))).ToLowerInvariant();

        var manifestPath = Path.Combine(_root, "reuse_disable.l4d2mods.json");
        var manifest = new ModPackManifest
        {
            Name = "全复用改启停",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:111",
                    WorkshopId = "111",
                    Source = "workshop",
                    Title = "Existing Mod",
                    Enabled = false, // 本机是 1，方案要求 0
                    Members = new[]
                    {
                        new ModPackMember { Name = "111.vpk", Role = "vpk", Sha256 = origSha, Bytes = new FileInfo(vpkPath).Length },
                    },
                },
            },
        };
        File.WriteAllText(manifestPath, ModPackExporter.SerializeManifest(manifest), new UTF8Encoding(false));

        var insp = new ModPackInspector().Inspect(manifestPath);
        Assert.True(insp.Ok);
        var plan = new ModPackImporter().BuildPlan(manifestPath, _installation, insp.Manifest!);
        Assert.Equal(0, plan.ImportCount);
        Assert.Equal(1, plan.ReuseCount);
        Assert.Equal(1, plan.PlannedConfigChanges);
        Assert.True(plan.HasEffectiveChanges);

        var applied = new ModPackInstaller(_root).Install(manifestPath, _installation, commit: true, requireGameStopped: false, expectedPackSha256: insp.PackFileSha256, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(applied.Success, applied.Error);
        Assert.Equal(0, applied.FilesCopied);
        Assert.Equal(1, applied.ConfigChanges);
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find(@"workshop\111.vpk")!.Enabled);
        Assert.Equal(origSha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(vpkPath))).ToLowerInvariant());
        Assert.Equal(origTime, File.GetLastWriteTimeUtc(vpkPath));

        // Re-plan: now identical!
        var plan2 = new ModPackImporter().BuildPlan(manifestPath, _installation, insp.Manifest!);
        Assert.Equal(0, plan2.PlannedConfigChanges);
        Assert.False(plan2.HasEffectiveChanges);
    }
}
