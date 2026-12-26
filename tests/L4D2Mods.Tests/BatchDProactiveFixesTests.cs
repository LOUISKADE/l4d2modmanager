using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// Batch D3 主动排雷回归测试（6 项真实源码缺陷，先红测复现再修复）：
/// 1) ModPackExporter 拆卷工坊包 WorkshopId 导出错误导致自检拒收；
/// 2) PrefetchInspector 前缀通配符误匹配兄弟工坊 ID；
/// 3) ModPackInstaller 目标冲突/半拆卷项误写 addonlist.txt 且残留分卷；
/// 4) WorkshopPrefetcher 缺少流式字节上限与预览图 OOM 上限；
/// 5) SteamWorkshopUnsubscriber 拆卷工坊退订漏停用 _dir.vpk 与漏删分卷；
/// 6) ProfileStore 全部备份损坏时 Upsert/Delete 静默覆盖原件。
/// </summary>
public sealed class BatchDProactiveFixesTests : IDisposable
{
    private const long SteamId64Base = 76561197960265728L;
    private static readonly AccountScope TestAccount = new()
    {
        SteamId64 = (SteamId64Base + 654321L).ToString(),
        Confidence = AccountConfidence.High,
        Evidence = "test",
    };

    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _workDir;

    public BatchDProactiveFixesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batchd-d3-{Guid.NewGuid():N}");
        var steamRoot = Path.Combine(_root, "Steam");
        var installRoot = Path.Combine(steamRoot, "steamapps", "common", "Left 4 Dead 2");
        var gameData = Path.Combine(installRoot, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_workDir);

        _installation = new GameInstallation
        {
            SteamLibraryRoot = steamRoot,
            InstallRoot = installRoot,
            GameDataRoot = gameData,
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };

        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n}\r\n", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private static byte[] MakeValidVpkBytes(string entryPath = "materials/ui/test.vmt")
    {
        var temp = Path.Combine(Path.GetTempPath(), $"l4d2mods-vpk-{Guid.NewGuid():N}.vpk");
        try
        {
            VpkPatchWriter.WriteVpk1(temp, new Dictionary<string, byte[]>
            {
                [entryPath] = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { }"),
            });
            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    [Fact]
    public void D3_1_ModPackExporter_split_volume_workshop_mod_exports_numeric_workshop_id_and_passes_inspector()
    {
        var vpkBytes = MakeValidVpkBytes("models/test/split.mdl");
        var dirPath = Path.Combine(_installation.WorkshopAddonsRoot, "123456_dir.vpk");
        var volPath = Path.Combine(_installation.WorkshopAddonsRoot, "123456_000.vpk");
        var strayPath = Path.Combine(_installation.WorkshopAddonsRoot, "stray_non_numeric.vpk");
        File.WriteAllBytes(dirPath, vpkBytes);
        File.WriteAllBytes(volPath, Encoding.UTF8.GetBytes("VOL000-DATA"));
        File.WriteAllBytes(strayPath, vpkBytes);

        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\123456_dir.vpk\"\t\t\"1\"\r\n\t\"workshop\\stray_non_numeric.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var packPath = Path.Combine(_root, "split-workshop.l4d2pack");
        var manifestPath = Path.Combine(_root, "split-workshop.l4d2mods.json");
        var exporter = new ModPackExporter();

        var withFiles = exporter.Export(_installation, packPath, "拆卷工坊包", withFiles: true);
        Assert.True(withFiles.Success, withFiles.Error);

        var inspectedPack = new ModPackInspector().Inspect(packPath);
        Assert.True(inspectedPack.Ok, string.Join("；", inspectedPack.Issues.Select(i => $"{i.Code}:{i.Message}")));
        Assert.NotNull(inspectedPack.Manifest);

        var splitItem = Assert.Single(inspectedPack.Manifest!.Items, i => i.Key == "workshop:123456");
        Assert.Equal("123456", splitItem.WorkshopId);
        Assert.Equal(2, splitItem.Members.Count);

        var strayItem = Assert.Single(inspectedPack.Manifest.Items, i => i.Members.Any(m => m.Name == "stray_non_numeric.vpk"));
        Assert.Null(strayItem.WorkshopId);

        var manifestOnly = exporter.Export(_installation, manifestPath, "拆卷纯清单", withFiles: false);
        Assert.True(manifestOnly.Success, manifestOnly.Error);
        var inspectedManifest = new ModPackInspector().Inspect(manifestPath);
        Assert.True(inspectedManifest.Ok, string.Join("；", inspectedManifest.Issues.Select(i => $"{i.Code}:{i.Message}")));
    }

    [Fact]
    public void D3_2_PrefetchInspector_does_not_prefix_match_sibling_workshop_ids()
    {
        var vpkBytes = MakeValidVpkBytes("materials/ui/sibling.vmt");
        var siblingPath = Path.Combine(_installation.WorkshopAddonsRoot, "123456.vpk");
        File.WriteAllBytes(siblingPath, vpkBytes);

        var inspector = new PrefetchInspector();

        // 1) 目录中只有 123456.vpk，查询 "123" 绝不能误命中 123456.vpk 并误报 corrupt / SplitVolumeNoIndex
        var missingState = inspector.Inspect(_installation, "123");
        Assert.Equal("missing", missingState.Status);
        Assert.Empty(missingState.Members);

        // 2) 加入 123.vpk 后查询 "123"，只能包含 123.vpk，不得把 123456.vpk 算入 Members 或 Bytes
        var exactBytes = MakeValidVpkBytes("materials/ui/exact123.vmt");
        var exactPath = Path.Combine(_installation.WorkshopAddonsRoot, "123.vpk");
        File.WriteAllBytes(exactPath, exactBytes);

        var exactState = inspector.Inspect(_installation, "123");
        Assert.Equal("present", exactState.Status);
        Assert.Equal(new[] { "123.vpk" }, exactState.Members);
        Assert.Equal(exactBytes.Length, exactState.Bytes);

        // 3) 拆卷工坊包 777_dir.vpk + 777_000.vpk 与兄弟 777888.vpk 共存时只精确归属 777 的成员
        var splitDir = Path.Combine(_installation.WorkshopAddonsRoot, "777_dir.vpk");
        var splitVol = Path.Combine(_installation.WorkshopAddonsRoot, "777_000.vpk");
        var otherSibling = Path.Combine(_installation.WorkshopAddonsRoot, "777888.vpk");
        File.WriteAllBytes(splitDir, vpkBytes);
        File.WriteAllBytes(splitVol, new byte[256]);
        File.WriteAllBytes(otherSibling, vpkBytes);

        var splitState = inspector.Inspect(_installation, "777");
        Assert.Equal("present", splitState.Status);
        Assert.Equal("SplitVolume", splitState.PackageShape);
        Assert.Equal(new[] { "777_000.vpk", "777_dir.vpk" }, splitState.Members);
        Assert.Equal(vpkBytes.Length + 256, splitState.Bytes);
    }

    [Fact]
    public void D3_3_ModPackInstaller_excludes_conflicting_item_from_addonlist_cleans_partial_split_volumes_and_counts_unresolved()
    {
        // 构造一个包含 2 个条目的联机包：
        // - Item A（Enabled=false）：单文件 local:first，落地 addons\shared_000.vpk（内容 X）
        // - Item B（Enabled=true）：拆卷 local:conflict_split，含 split_dir.vpk（内容 D）+ shared_000.vpk（内容 Y != X）
        // BuildPlan 时两者均不存在，因此都会进入 ImportFile；
        // 落地时 Item A 先写入 shared_000.vpk(X)，随后 Item B 写入 split_dir.vpk 后在 shared_000.vpk 遇到不同内容冲突：
        // 正确行为：不得覆盖 shared_000.vpk(X)，必须清理 Item B 已部分复制的 split_dir.vpk，不得把 split_dir.vpk 启用写入 addonlist.txt，且计入 UnresolvedCount >= 1！
        var payloadX = Encoding.UTF8.GetBytes("PAYLOAD-X-OWNER");
        var payloadY = Encoding.UTF8.GetBytes("PAYLOAD-Y-CONFLICT");
        var payloadDir = Encoding.UTF8.GetBytes("PAYLOAD-SPLIT-DIR");

        static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var shaX = Sha(payloadX);
        var shaY = Sha(payloadY);
        var shaDir = Sha(payloadDir);

        var manifest = new ModPackManifest
        {
            Name = "拆卷冲突保护测试",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "local:first",
                    Source = "local",
                    Title = "先落盘条目",
                    Enabled = false,
                    Members = new[]
                    {
                        new ModPackMember { Name = "shared_000.vpk", Role = "vpk", Bytes = payloadX.Length, Sha256 = shaX, Payload = $"payload/{shaX}.vpk" },
                    },
                },
                new ModPackItem
                {
                    Key = "local:conflict_split",
                    Source = "local",
                    Title = "半拆卷冲突条目",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember { Name = "split_dir.vpk", Role = "directory", Bytes = payloadDir.Length, Sha256 = shaDir, Payload = $"payload/{shaDir}.vpk" },
                        new ModPackMember { Name = "shared_000.vpk", Role = "archive", Bytes = payloadY.Length, Sha256 = shaY, Payload = $"payload/{shaY}.vpk" },
                    },
                },
            },
        };

        var packPath = Path.Combine(_root, "split-conflict.l4d2pack");
        using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
            {
                sw.Write(ModPackExporter.SerializeManifest(manifest));
            }

            foreach (var (sha, bytes) in new[] { (shaX, payloadX), (shaY, payloadY), (shaDir, payloadDir) })
            {
                using var s = zip.CreateEntry($"payload/{sha}.vpk", CompressionLevel.NoCompression).Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }

        var result = new ModPackInstaller(_workDir).Install(
            packPath,
            _installation,
            commit: true,
            requireGameStopped: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        // shared_000.vpk 保留为先落盘的 payloadX
        Assert.Equal(payloadX, File.ReadAllBytes(Path.Combine(_installation.AddonsRoot, "shared_000.vpk")));
        Assert.Empty(Directory.GetFiles(_installation.AddonsRoot, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(1, result.FilesCopied);
        // 半拆卷的 split_dir.vpk 必须已清理，绝不能残留孤立目录文件
        Assert.False(File.Exists(Path.Combine(_installation.AddonsRoot, "split_dir.vpk")));
        // addonlist.txt 绝不能启用冲突未完成的 split_dir.vpk
        var doc = new AddonListReader().Read(_installation.AddonListPath);
        Assert.Null(doc.Find("split_dir.vpk"));
        Assert.False(doc.Find("shared_000.vpk")!.Enabled);
        Assert.True(result.UnresolvedCount >= 1);
    }

    private sealed class CountingChunkedStream : Stream
    {
        private readonly long _totalBytesToOffer;
        public long BytesRead { get; private set; }

        public CountingChunkedStream(long totalBytesToOffer) => _totalBytesToOffer = totalBytesToOffer;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _totalBytesToOffer - BytesRead;
            if (remaining <= 0) return 0;
            var toRead = (int)Math.Min(count, remaining);
            Array.Fill(buffer, (byte)'A', offset, toRead);
            BytesRead += toRead;
            return toRead;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = _totalBytesToOffer - BytesRead;
            if (remaining <= 0) return ValueTask.FromResult(0);
            var toRead = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..toRead].Fill((byte)'A');
            BytesRead += toRead;
            return ValueTask.FromResult(toRead);
        }
    }

    private sealed class StreamingLimitTestHandler : HttpMessageHandler
    {
        private readonly Func<Uri, HttpResponseMessage> _responder;
        public StreamingLimitTestHandler(Func<Uri, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request.RequestUri!));
    }

    [Fact]
    public async Task D3_4_WorkshopPrefetcher_aborts_unbounded_stream_immediately_and_caps_oversized_preview()
    {
        var ct = TestContext.Current.CancellationToken;
        var vpkStream = new CountingChunkedStream(totalBytesToOffer: 4L * 1024 * 1024); // 4 MiB 无 Content-Length 流
        var previewStream = new CountingChunkedStream(totalBytesToOffer: 20L * 1024 * 1024); // 20 MiB 恶意大预览图
        var validVpk = MakeValidVpkBytes("materials/ui/previewcap.vmt");

        using var http = new HttpClient(new StreamingLimitTestHandler(uri =>
        {
            if (uri.AbsolutePath.Contains("huge.vpk", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(vpkStream), // 故意不设置 ContentLength
                };
            }

            if (uri.AbsolutePath.Contains("huge.jpg", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(previewStream),
                };
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validVpk) };
            ok.Content.Headers.ContentLength = validVpk.Length;
            return ok;
        }));

        var prefetcher = new WorkshopPrefetcher(_workDir, http, allowNonOfficialUrls: true);

        // 1) 无 Content-Length 且 meta.FileSize==0，但清单期望 2048 字节：流读到超出上限时必须立刻中止，绝不能把 4 MiB 全拉下来！
        var resHuge = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata { WorkshopId = "90001", Title = "OversizedStream", FileUrl = "http://localhost/huge.vpk", FileSize = 0 },
            requireGameStopped: false,
            cancellationToken: ct,
            desiredEnabledState: true,
            expectedBytes: 2048);

        Assert.False(resHuge.Success);
        Assert.True(resHuge.VersionMismatch);
        Assert.True(vpkStream.BytesRead < 512 * 1024, $"流式下载未在超限时立刻中止，实际读取了 {vpkStream.BytesRead} 字节。");
        Assert.Empty(Directory.GetFiles(_installation.WorkshopAddonsRoot, "*.dl.tmp"));
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "90001.vpk")));

        // 2) 合法 VPK 但预览图响应 20 MiB 无 Content-Length：预览图必须在 16 MiB 上限处被拒且不 OOM、不留 .tmp，VPK 本身仍正常安装
        var resPreview = await prefetcher.DownloadAndInstallAsync(
            _installation,
            new WorkshopItemMetadata
            {
                WorkshopId = "90002",
                Title = "HugePreview",
                FileUrl = "http://localhost/good.vpk",
                PreviewUrl = "http://localhost/huge.jpg",
                FileSize = validVpk.Length,
            },
            requireGameStopped: false,
            cancellationToken: ct,
            desiredEnabledState: true);

        Assert.True(resPreview.Success, resPreview.Error);
        Assert.True(resPreview.VersionUnverified);
        Assert.Null(resPreview.TargetPreviewPath);
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "90002.jpg")));
        Assert.Empty(Directory.GetFiles(_installation.WorkshopAddonsRoot, "*.tmp"));
        Assert.True(previewStream.BytesRead < 18L * 1024 * 1024, $"预览图未在上限处拦截，实际读取了 {previewStream.BytesRead} 字节。");
    }

    private sealed class FakeUnsubClient : ISteamUgcClient
    {
        public Action? OnUnsubSuccess { get; init; }
        public bool TryInit(uint appId, out string? error) { error = null; return true; }
        public ulong? GetCurrentUserSteamId64() => (ulong)(SteamId64Base + 654321L);
        public Task<UnsubscribeCallOutcome> UnsubscribeAndAwaitAsync(ulong workshopId, TimeSpan timeout, CancellationToken ct)
        {
            OnUnsubSuccess?.Invoke();
            return Task.FromResult(new UnsubscribeCallOutcome { Succeeded = true });
        }
        public uint GetItemState(ulong workshopId) => 0;
        public void PumpCallbacks() { }
        public void Shutdown() { }
    }

    [Fact]
    public async Task D3_5_SteamWorkshopUnsubscriber_disables_and_deletes_split_volume_mod_without_touching_sibling_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var ugcDir = Path.Combine(_installation.SteamLibraryRoot, "userdata", "654321", "ugc");
        Directory.CreateDirectory(ugcDir);
        var vdfPath = Path.Combine(ugcDir, "550_subscriptions.vdf");
        File.WriteAllText(vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t\t\"0\"\n\t\t{\n\t\t\t\"publishedfileid\"\t\"555001\"\n\t\t}\n\t}\n}\n");

        var dirVpk = Path.Combine(_installation.WorkshopAddonsRoot, "555001_dir.vpk");
        var vol0 = Path.Combine(_installation.WorkshopAddonsRoot, "555001_000.vpk");
        var vol1 = Path.Combine(_installation.WorkshopAddonsRoot, "555001_001.vpk");
        var dirJpg = Path.Combine(_installation.WorkshopAddonsRoot, "555001_dir.jpg");
        var siblingVpk = Path.Combine(_installation.WorkshopAddonsRoot, "5550019.vpk");

        File.WriteAllBytes(dirVpk, Encoding.UTF8.GetBytes("DIR"));
        File.WriteAllBytes(vol0, Encoding.UTF8.GetBytes("VOL0"));
        File.WriteAllBytes(vol1, Encoding.UTF8.GetBytes("VOL1"));
        File.WriteAllBytes(dirJpg, Encoding.UTF8.GetBytes("JPG"));
        File.WriteAllBytes(siblingVpk, Encoding.UTF8.GetBytes("SIBLING"));

        File.WriteAllText(
            _installation.AddonListPath,
            "\"AddonList\"\r\n{\r\n\t\"workshop\\555001_dir.vpk\"\t\t\"1\"\r\n\t\"workshop\\5550019.vpk\"\t\t\"1\"\r\n}\r\n",
            new UTF8Encoding(false));

        var unsub = new SteamWorkshopUnsubscriber(
            ugcClient: new FakeUnsubClient { OnUnsubSuccess = () => File.WriteAllText(vdfPath, "\"UGC\"\n{\n\t\"subscriptions\"\n\t{\n\t}\n}\n") },
            workRoot: _workDir,
            itemStateTimeout: TimeSpan.FromMilliseconds(300),
            vdfSettleTimeout: TimeSpan.FromSeconds(2),
            postVdfDelay: TimeSpan.Zero);

        var res = await unsub.UnsubscribeAndCleanAsync(_installation, "555001", _installation.SteamLibraryRoot, TestAccount, requireGameStopped: false, ct);
        Assert.True(res.Success, res.Error);
        Assert.True(res.AddonListDisabled);
        Assert.True(res.LocalFilesDeleted);

        // 拆卷主文件、全部分卷与预览图均已删除
        Assert.False(File.Exists(dirVpk));
        Assert.False(File.Exists(vol0));
        Assert.False(File.Exists(vol1));
        Assert.False(File.Exists(dirJpg));

        // addonlist.txt 中 workshop\555001_dir.vpk 必须已停用
        var doc = new AddonListReader().Read(_installation.AddonListPath);
        Assert.False(doc.Find(@"workshop\555001_dir.vpk")!.Enabled);

        // 兄弟工坊 ID 5550019 必须丝毫未受影响
        Assert.True(File.Exists(siblingVpk));
        Assert.True(doc.Find(@"workshop\5550019.vpk")!.Enabled);
    }

    [Fact]
    public void D3_6_ProfileStore_refuses_to_overwrite_when_all_copies_corrupted_and_recovers_from_valid_backup()
    {
        var profilesPath = Path.Combine(_workDir, "profiles.json");
        var bakPath = profilesPath + ".bak";
        var corruptPrimary = "{ BROKEN PRIMARY JSON !!!";
        var corruptBak = "{ BROKEN BACKUP JSON !!!";
        File.WriteAllText(profilesPath, corruptPrimary, new UTF8Encoding(false));
        File.WriteAllText(bakPath, corruptBak, new UTF8Encoding(false));

        var store = new ProfileStore(profilesPath);
        Assert.True(store.LoadAllWithStatus().IsAllCorrupted);

        // 全部损坏时 Upsert 与 Delete 均必须拒绝覆盖原件并保留原文件与备份字节
        Assert.Throws<IOException>(() => store.Upsert(new ModProfile { Id = "p1", Name = "新方案" }));
        Assert.Throws<IOException>(() => store.Delete("p1"));
        Assert.Equal(corruptPrimary, File.ReadAllText(profilesPath, Encoding.UTF8));
        Assert.Equal(corruptBak, File.ReadAllText(bakPath, Encoding.UTF8));

        // 若 .bak 完好而主文件损坏：Upsert 应自动从 .bak 恢复旧方案并追加新方案，不丢历史方案
        var validProfilesPath = Path.Combine(_workDir, "profiles-recover.json");
        var validStore = new ProfileStore(validProfilesPath);
        validStore.Upsert(new ModProfile { Id = "old-1", Name = "历史方案" });
        validStore.Upsert(new ModProfile { Id = "old-2", Name = "历史方案2" });
        // 此时 .bak 至少含 old-1；人为破坏主文件
        File.WriteAllText(validProfilesPath, "<<<CORRUPT>>>", new UTF8Encoding(false));
        validStore.Upsert(new ModProfile { Id = "new-3", Name = "新加方案" });

        var reloaded = validStore.LoadAll();
        Assert.Contains(reloaded, p => p.Id == "old-1");
        Assert.Contains(reloaded, p => p.Id == "new-3");
    }
}
