using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Operations;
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
    public async Task Prefetch_update_replaces_the_original_without_a_stale_backup_or_config_change()
    {
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "111.vpk");
        File.WriteAllText(target, "previous version");
        var config = File.ReadAllBytes(_installation.AddonListPath);
        var source = Path.Combine(_root, "update.vpk");
        VpkPatchWriter.WriteVpk1(source, new Dictionary<string, byte[]> { ["materials/ui/update.vmt"] = "updated"u8.ToArray() });
        var download = File.ReadAllBytes(source);
        using var http = new HttpClient(new ByteHandler(download));
        var result = await new WorkshopPrefetcher(_root, http, allowNonOfficialUrls: true).DownloadAndInstallAsync(
            _installation, new WorkshopItemMetadata { WorkshopId = "111", FileUrl = "http://localhost/111.vpk", FileSize = download.Length },
            enableInAddonList: false, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(download, File.ReadAllBytes(target));
        Assert.Equal(config, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Empty(Directory.GetFiles(_installation.WorkshopAddonsRoot, "*.bak"));
    }

    private sealed class InlineProgress(Action<PrefetchProgress> report) : IProgress<PrefetchProgress>
    {
        public void Report(PrefetchProgress value) => report(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prefetch_does_not_report_success_or_remove_a_replaced_new_file(bool replaceTemp)
    {
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "7004.vpk");
        var config = File.ReadAllBytes(_installation.AddonListPath);
        var fixture = Path.Combine(_root, "fixture.vpk");
        VpkPatchWriter.WriteVpk1(fixture, new Dictionary<string, byte[]> { ["materials/ui/test.vmt"] = "test"u8.ToArray() });
        var download = File.ReadAllBytes(fixture);
        using var http = new HttpClient(new ByteHandler(download));
        var external = "later writer"u8.ToArray();
        string? changed = null;
        void Replace(string path)
        {
            File.Move(path, path + ".previous");
            File.WriteAllBytes(path, external);
            changed = path;
        }
        var progress = new InlineProgress(p =>
        {
            if (replaceTemp && p.Stage.Contains("VPK", StringComparison.Ordinal))
                Replace(Assert.Single(Directory.GetFiles(_installation.WorkshopAddonsRoot, "*.dl.tmp")));
        });
        var prefetcher = new WorkshopPrefetcher(_root, http, allowNonOfficialUrls: true, diskSpaceProbe: null,
            beforeJournalFlush: stage =>
            {
                if (!replaceTemp && stage == ApplyStage.Verified) Replace(target);
            });
        var result = await prefetcher.DownloadAndInstallAsync(_installation,
            new WorkshopItemMetadata { WorkshopId = "7004", FileUrl = "http://localhost/7004.vpk", FileSize = download.Length },
            requireGameStopped: false, progress: progress, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(changed);
        Assert.False(result.Success);
        Assert.Equal(external, File.ReadAllBytes(changed));
        Assert.DoesNotContain("启停清单恢复失败", result.Error ?? "");
        Assert.Equal(config, File.ReadAllBytes(_installation.AddonListPath));
        if (replaceTemp) Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData("subscription", "replace")]
    [InlineData("shared-proxy", "replace")]
    [InlineData("overwrite-api", "replace")]
    [InlineData("subscription", "identical")]
    [InlineData("overwrite-api", "in-place")]
    [InlineData("overwrite-api", "backup")]
    [InlineData("subscription", "none")]
    [InlineData("overwrite-api", "none")]
    public async Task Prefetch_config_failure_preserves_a_concurrent_vpk_replacement(string route, string change)
    {
        var proxy = route == "shared-proxy";
        var overwrite = route == "overwrite-api";
        var target = proxy
            ? Path.Combine(_installation.AddonsRoot, "_share_7004.vpk")
            : Path.Combine(_installation.WorkshopAddonsRoot, "7004.vpk");
        var original = "original VPK"u8.ToArray();
        if (overwrite) File.WriteAllBytes(target, original);
        var config = File.ReadAllBytes(_installation.AddonListPath);
        var fixture = Path.Combine(_root, "fixture.vpk");
        VpkPatchWriter.WriteVpk1(fixture, new Dictionary<string, byte[]> { ["materials/ui/test.vmt"] = "test"u8.ToArray() });
        var download = File.ReadAllBytes(fixture);
        using var http = new HttpClient(new ByteHandler(download));
        var replacement = change == "identical" ? download : "external VPK"u8.ToArray();
        var injected = false;
        void FailWrite(string stage)
        {
            if (stage != ApplyStage.Prepared) return;
            if (!File.ReadAllBytes(target).SequenceEqual(download)) return;
            if (change == "backup")
            {
                var backup = Assert.Single(Directory.GetFiles(_installation.WorkshopAddonsRoot, "7004.vpk.*.bak"));
                File.Move(backup, backup + ".moved");
                File.WriteAllBytes(backup, replacement);
            }
            else if (change != "none")
            {
                if (change != "in-place") File.Move(target, target + ".moved");
                File.WriteAllBytes(target, replacement);
            }
            injected = true;
            throw new IOException("simulated journal write failure");
        }
        var prefetcher = new WorkshopPrefetcher(_root, http, allowNonOfficialUrls: true,
            diskSpaceProbe: null, beforeJournalFlush: FailWrite);

        var result = await prefetcher.DownloadAndInstallAsync(_installation,
            new WorkshopItemMetadata { WorkshopId = "7004", FileUrl = "http://localhost/7004.vpk", FileSize = download.Length },
            enableInAddonList: !proxy, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken,
            desiredEnabledState: route == "subscription" ? null : !proxy, overwriteExisting: !proxy, installAsLocalProxy: proxy);
        Assert.True(injected, result.Error);
        Assert.False(result.Success);
        Assert.Equal(config, File.ReadAllBytes(_installation.AddonListPath));
        var backups = Directory.GetFiles(_installation.WorkshopAddonsRoot, "7004.vpk.*.bak");
        if (change == "none")
        {
            if (overwrite) Assert.Equal(original, File.ReadAllBytes(target));
            else Assert.False(File.Exists(target));
            Assert.Empty(backups);
            return;
        }
        Assert.Contains("自动恢复未完成", result.Error);
        if (change == "backup")
        {
            var backup = Assert.Single(backups);
            Assert.Equal(replacement, File.ReadAllBytes(backup));
            Assert.Equal(original, File.ReadAllBytes(backup + ".moved"));
            Assert.Equal(download, File.ReadAllBytes(target));
            return;
        }
        Assert.True(File.Exists(target), "A later writer's VPK was deleted during cleanup.");
        Assert.Equal(replacement, File.ReadAllBytes(target));
        if (overwrite)
            Assert.Equal(original, File.ReadAllBytes(Assert.Single(backups)));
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

    private sealed class CancelPreview(byte[] payload, CancellationTokenSource stop) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".jpg", StringComparison.Ordinal))
            {
                stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }

    [Fact]
    public async Task Prefetch_preview_cancel_keeps_the_committed_result_and_the_next_download_can_run()
    {
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "7010.vpk");
        var source = Path.Combine(_root, "source.vpk");
        VpkPatchWriter.WriteVpk1(source, new Dictionary<string, byte[]> { ["test/a.txt"] = [1, 2, 3] });
        var bytes = File.ReadAllBytes(source);
        using var token = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var http = new HttpClient(new CancelPreview(bytes, token));
        var service = new WorkshopPrefetcher(_root, http, true);
        var meta = new WorkshopItemMetadata
        {
            WorkshopId = "7010", FileUrl = "http://localhost/7010.vpk", PreviewUrl = "http://localhost/p.jpg", FileSize = bytes.Length,
        };
        var result = await service.DownloadAndInstallAsync(_installation, meta, requireGameStopped: false,
            cancellationToken: token.Token);
        Assert.True(token.IsCancellationRequested);
        Assert.True(result.Success, result.Error);
        Assert.True(result.ConfigApplied);
        Assert.NotNull(result.Warning);
        Assert.Equal(bytes, File.ReadAllBytes(target));
        var config = new AddonListReader().Read(_installation.AddonListPath);
        Assert.True(config.Find("workshop/7010.vpk")!.Enabled);
        var again = await service.DownloadAndInstallAsync(_installation, meta with { PreviewUrl = null },
            requireGameStopped: false, desiredEnabledState: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(again.Success, again.Error);
        Assert.False(new AddonListReader().Read(_installation.AddonListPath).Find("workshop/7010.vpk")!.Enabled);
        Assert.Empty(new OperationRecoveryService(_root).InspectReadOnly(_installation).ActionableItems);
    }

    [Fact]
    public async Task Prefetch_backup_busy_after_commit_is_only_cleanup_and_does_not_rollback()
    {
        var target = Path.Combine(_installation.WorkshopAddonsRoot, "7011.vpk");
        File.WriteAllText(target, "prior");
        var source = Path.Combine(_root, "payload.vpk");
        VpkPatchWriter.WriteVpk1(source, new Dictionary<string, byte[]> { ["test/a.txt"] = [3, 4] });
        var bytes = File.ReadAllBytes(source);
        using var http = new HttpClient(new ByteHandler(bytes));
        FileStream? held = null;
        try
        {
            var service = new WorkshopPrefetcher(_root, http, true, diskSpaceProbe: null, beforeJournalFlush: stage =>
            {
                if (stage != ApplyStage.Verified) return;
                var path = Assert.Single(Directory.GetFiles(_installation.WorkshopAddonsRoot, "7011.vpk.*.bak"));
                held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
            var meta = new WorkshopItemMetadata { WorkshopId = "7011", FileUrl = "http://localhost/7011.vpk", FileSize = bytes.Length };
            var result = await service.DownloadAndInstallAsync(_installation, meta, desiredEnabledState: true,
                requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            Assert.NotNull(held);
            Assert.NotNull(result.Warning);
        }
        finally { held?.Dispose(); }
        var recovery = new OperationRecoveryService(_root);
        var item = Assert.Single(recovery.InspectReadOnly(_installation).ActionableItems);
        Assert.Equal(RecoveryItemStatus.CleanupOnly, item.Status);
        var completed = recovery.Recover(_installation, item, false);
        Assert.True(completed.Success, completed.Message);
        Assert.False(completed.ChangedTargetFiles);
        Assert.Equal(bytes, File.ReadAllBytes(target));
        Assert.True(new AddonListReader().Read(_installation.AddonListPath).Find("workshop/7011.vpk")!.Enabled);
        Assert.Empty(recovery.InspectReadOnly(_installation).ActionableItems);
    }
}
