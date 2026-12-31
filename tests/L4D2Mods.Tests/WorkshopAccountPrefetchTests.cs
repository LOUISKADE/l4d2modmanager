using System.Net;
using System.Net.Http;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class WorkshopAccountPrefetchTests
{
    private sealed class OfflineHandler(Func<string, byte[]> getBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(getBytes(request.RequestUri!.AbsolutePath)),
            });
    }

    private sealed class InlineProgress(Action<PrefetchProgress> action) : IProgress<PrefetchProgress>
    {
        public void Report(PrefetchProgress value) => action(value);
    }

    [Theory]
    [InlineData("response")]
    [InlineData("before-install")]
    [InlineData("proxy")]
    [InlineData("update")]
    [InlineData("preview")]
    [InlineData("game-start")]
    public async Task Session_or_game_change_during_download_does_not_promote_files(string boundary)
    {
        var root = Directory.CreateTempSubdirectory("l4d2-workshop-session-");
        try
        {
            var game = new GameInstallation
            {
                InstallRoot = root.FullName, SteamLibraryRoot = root.FullName,
                GameDataRoot = root.CreateSubdirectory("left4dead2").FullName,
                InstallDirectoryName = "Left 4 Dead 2", ManifestValid = true, IsUsable = true,
            };
            Directory.CreateDirectory(game.WorkshopAddonsRoot);
            var proxy = boundary == "proxy";
            var target = proxy
                ? Path.Combine(game.AddonsRoot, "_share_7005.vpk")
                : Path.Combine(game.WorkshopAddonsRoot, "7005.vpk");
            var preview = Path.ChangeExtension(target, ".jpg");
            File.WriteAllText(game.AddonListPath, "\"AddonList\"\n{\n\"a.vpk\" \"1\"\n}\n");
            var before = File.ReadAllBytes(game.AddonListPath);
            if (boundary is "update" or "game-start") File.WriteAllText(target, "old package");
            File.WriteAllText(preview, "old preview");
            var fixture = Path.Combine(root.FullName, "valid.vpk");
            VpkPatchWriter.WriteVpk1(fixture, new Dictionary<string, byte[]> { ["materials/test.vmt"] = "data"u8.ToArray() });
            var bytes = File.ReadAllBytes(fixture);
            var current = true;
            var gameStopped = true;
            using var http = new HttpClient(new OfflineHandler(path =>
            {
                if (boundary == "game-start") gameStopped = false;
                if (boundary == "response" || (boundary == "preview" && path == "/image")) current = false;
                return path == "/image" ? "new preview"u8.ToArray() : bytes;
            }));
            var progress = new InlineProgress(p =>
            {
                if (boundary is "before-install" or "proxy" or "update" && p.Stage.Contains("VPK", StringComparison.Ordinal))
                    current = false;
            });
            var client = new WorkshopPrefetcher(root.FullName, http, true) { GameStopped = () => gameStopped };
            var result = await client.DownloadAndInstallAsync(game,
                new WorkshopItemMetadata
                {
                    WorkshopId = "7005", FileUrl = "https://fixture.invalid/vpk",
                    FileSize = bytes.Length, PreviewUrl = "https://fixture.invalid/image",
                },
                requireGameStopped: boundary == "game-start", progress: progress, cancellationToken: TestContext.Current.CancellationToken,
                installAsLocalProxy: proxy, enableInAddonList: boundary is not ("preview" or "update" or "game-start"),
                isAccountCurrent: () => current);

            Assert.Equal(boundary == "game-start", current);
            if (boundary == "preview")
            {
                Assert.Equal(bytes, File.ReadAllBytes(target));
                Assert.Null(result.TargetPreviewPath);
            }
            else
            {
                Assert.False(result.Success);
                Assert.Contains(boundary == "game-start" ? "游戏" : "账号", result.Error);
                if (boundary is "update" or "game-start") Assert.Equal("old package", File.ReadAllText(target));
                else Assert.False(File.Exists(target));
            }
            Assert.Equal(before, File.ReadAllBytes(game.AddonListPath));
            Assert.Equal("old preview", File.ReadAllText(preview));
            Assert.Empty(Directory.EnumerateFiles(game.GameDataRoot, "*.tmp", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }
}
