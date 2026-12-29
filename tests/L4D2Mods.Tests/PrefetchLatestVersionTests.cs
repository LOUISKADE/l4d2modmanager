using System.Net;
using System.Net.Http;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class PrefetchLatestVersionTests
{
    private sealed class OfflineResponse(byte[] data, long length) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(data);
            content.Headers.ContentLength = length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class FixedDisk(long available) : IDiskSpaceProbe
    {
        public DiskSpaceQueryResult QueryAvailableSpace(string path) => new()
        {
            Available = true, AvailableFreeBytes = available, VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
        };
    }

    [Theory]
    [InlineData("strict")]
    [InlineData("latest-larger")]
    [InlineData("latest-smaller")]
    [InlineData("latest-hash-only")]
    [InlineData("disk")]
    [InlineData("header-limit")]
    [InlineData("stream-limit")]
    public async Task AG001_only_explicit_latest_ignores_manifest_size_but_keeps_download_limits(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("l4d2-prefetch-version-");
        try
        {
            var game = new GameInstallation
            {
                InstallRoot = root.FullName, SteamLibraryRoot = root.FullName,
                GameDataRoot = root.CreateSubdirectory("left4dead2").FullName,
                InstallDirectoryName = "Left 4 Dead 2", ManifestValid = true, IsUsable = true,
            };
            var fixture = Path.Combine(root.FullName, "fixture.vpk");
            VpkPatchWriter.WriteVpk1(fixture, new Dictionary<string, byte[]> { ["materials/test.vmt"] = "new version"u8.ToArray() });
            var data = File.ReadAllBytes(fixture);
            var oldSize = scenario switch
            {
                "latest-smaller" => data.Length + 1,
                "latest-hash-only" => data.Length,
                _ => data.Length - 1,
            };
            var limit = scenario is "stream-limit" or "header-limit" ? data.Length - 1 : data.Length + 1;
            using var http = new HttpClient(new OfflineResponse(data, scenario == "stream-limit" ? oldSize : data.Length));
            var client = new WorkshopPrefetcher(root.FullName, http, true,
                new FixedDisk(scenario == "disk" ? oldSize : data.Length + 1), safetyMarginBytes: 0, maxDownloadBytes: limit);
            var result = await client.DownloadAndInstallAsync(game, new WorkshopItemMetadata
                {
                    WorkshopId = "7111", FileSize = 0, FileUrl = "https://fixture.invalid/item",
                },
                enableInAddonList: false, requireGameStopped: false, cancellationToken: TestContext.Current.CancellationToken,
                expectedBytes: oldSize, expectedSha256: new string('a', 64), allowVersionMismatch: scenario != "strict");
            var target = Path.Combine(game.WorkshopAddonsRoot, "7111.vpk");
            Assert.Empty(Directory.EnumerateFiles(game.WorkshopAddonsRoot, "*.tmp"));
            Assert.False(File.Exists(game.AddonListPath));
            if (scenario is "latest-larger" or "latest-smaller" or "latest-hash-only")
            {
                Assert.True(result.Success, result.Error);
                Assert.True(result.VersionUnverified);
                Assert.Equal(data, File.ReadAllBytes(target));
                Assert.Equal(data.LongLength, result.BytesWritten);
                return;
            }

            Assert.False(result.Success);
            Assert.False(File.Exists(target));
            Assert.Equal(scenario == "strict", result.VersionMismatch);
            if (scenario == "strict") Assert.Contains("Content-Length", result.Error);
            if (scenario == "disk") Assert.False(result.DiskSpaceEstimate!.HasSufficientSpace);
            if (scenario == "header-limit") Assert.Contains("远端响应大小", result.Error);
            if (scenario == "stream-limit") Assert.Contains("下载流超过单文件安全上限", result.Error);
        }
        finally { root.Delete(recursive: true); }
    }
}
