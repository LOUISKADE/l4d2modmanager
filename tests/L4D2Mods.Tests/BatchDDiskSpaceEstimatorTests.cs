using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Packing;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Packing;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Prefetch;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>
/// Batch D1 多卷磁盘空间估算与导入/导出/预下载门禁测试：
/// 覆盖同卷 Target+Staging+Backup 累加、跨卷独立校验、驱动器不可查询优雅降级，
/// 以及 ModPackExporter / ModPackInstaller / WorkshopPrefetcher 空间不足零写入拦截与既有保护不回退。
/// </summary>
public sealed class BatchDDiskSpaceEstimatorTests : IDisposable
{
    private readonly string _root;
    private readonly GameInstallation _installation;
    private readonly string _workDir;

    public BatchDDiskSpaceEstimatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"l4d2mods-batchd-d1-{Guid.NewGuid():N}");
        var gameData = Path.Combine(_root, "left4dead2");
        Directory.CreateDirectory(Path.Combine(gameData, "addons", "workshop"));
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_workDir);

        _installation = new GameInstallation
        {
            SteamLibraryRoot = _root,
            InstallRoot = _root,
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

    private sealed class FakeDiskSpaceProbe : IDiskSpaceProbe
    {
        private readonly Dictionary<string, DiskSpaceQueryResult> _byRoot = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, DiskSpaceQueryResult>? _custom;

        public FakeDiskSpaceProbe(Dictionary<string, long> freeBytesByRoot)
        {
            foreach (var (root, bytes) in freeBytesByRoot)
            {
                var canon = DiskSpaceEstimator.GetCanonicalVolumeRoot(root);
                _byRoot[canon] = new DiskSpaceQueryResult
                {
                    Available = true,
                    VolumeRoot = canon,
                    AvailableFreeBytes = bytes,
                };
            }
        }

        public FakeDiskSpaceProbe(Func<string, DiskSpaceQueryResult> custom) => _custom = custom;

        public DiskSpaceQueryResult QueryAvailableSpace(string path)
        {
            if (_custom is not null)
            {
                return _custom(path);
            }

            var root = DiskSpaceEstimator.GetCanonicalVolumeRoot(path);
            if (_byRoot.TryGetValue(root, out var hit))
            {
                return hit;
            }

            return new DiskSpaceQueryResult
            {
                Available = false,
                VolumeRoot = root,
                Error = "模拟不可查询卷",
            };
        }
    }

    private static byte[] MakeValidVpkBytes(string entryPath = "materials/ui/space.vmt", int extraPadding = 0)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"l4d2mods-vpk-{Guid.NewGuid():N}.vpk");
        try
        {
            var payload = new byte[Math.Max(32, extraPadding)];
            Array.Fill(payload, (byte)'X');
            VpkPatchWriter.WriteVpk1(temp, new Dictionary<string, byte[]>
            {
                [entryPath] = payload,
            });
            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    [Fact]
    public void DiskSpaceEstimator_accumulates_same_volume_and_validates_cross_volumes_independently()
    {
        const long MB = 1024L * 1024;
        var probe = new FakeDiskSpaceProbe(new Dictionary<string, long>
        {
            [@"C:\"] = 100 * MB,
            [@"D:\"] = 500 * MB,
            [@"E:\"] = 5 * MB,
        });
        var estimator = new DiskSpaceEstimator(probe, safetyMarginBytes: 16 * MB);

        // 1) 同卷（C:\）：单项均小于 100 MB，但 Target(60) + Staging(25) + Backup(10) + Margin(16) = 111 MB > 100 MB
        var sameVol = estimator.Evaluate(new[]
        {
            new DiskSpaceDemand { Path = @"C:\Games\L4D2\left4dead2\addons\a.vpk", Role = DiskSpaceRole.Target, Bytes = 60 * MB },
            new DiskSpaceDemand { Path = @"C:\Games\L4D2\left4dead2\addonlist.txt", Role = DiskSpaceRole.Staging, Bytes = 25 * MB },
            new DiskSpaceDemand { Path = @"C:\Users\u\AppData\Local\L4D2ModManager\work", Role = DiskSpaceRole.Backup, Bytes = 10 * MB },
        });

        Assert.False(sameVol.HasSufficientSpace);
        var cCheck = Assert.Single(sameVol.Volumes);
        Assert.Equal(@"C:\", cCheck.VolumeRoot);
        Assert.Equal(60 * MB, cCheck.TargetBytes);
        Assert.Equal(25 * MB, cCheck.StagingBytes);
        Assert.Equal(10 * MB, cCheck.BackupBytes);
        Assert.Equal(16 * MB, cCheck.SafetyMarginBytes);
        Assert.Equal(111 * MB, cCheck.TotalRequiredBytes);
        Assert.Equal(11 * MB, cCheck.DeficitBytes);
        Assert.Contains(@"C:\", sameVol.InsufficientSpaceMessage);

        // 2) 跨卷：D:\ 目标+暂存 310+16=326 MB <= 500 MB（足够）；E:\ 备份 1+16=17 MB > 5 MB（不足）
        var crossVol = estimator.Evaluate(new[]
        {
            new DiskSpaceDemand { Path = @"D:\Steam\L4D2\left4dead2\addons\b.vpk", Role = DiskSpaceRole.Target, Bytes = 300 * MB },
            new DiskSpaceDemand { Path = @"D:\Steam\L4D2\left4dead2\addonlist.txt", Role = DiskSpaceRole.Staging, Bytes = 10 * MB },
            new DiskSpaceDemand { Path = @"E:\Work\snapshots", Role = DiskSpaceRole.Backup, Bytes = 1 * MB },
        });

        Assert.False(crossVol.HasSufficientSpace);
        Assert.Equal(2, crossVol.Volumes.Count);
        var dCheck = Assert.Single(crossVol.Volumes, v => v.VolumeRoot == @"D:\");
        var eCheck = Assert.Single(crossVol.Volumes, v => v.VolumeRoot == @"E:\");
        Assert.True(dCheck.HasSufficientSpace);
        Assert.False(eCheck.HasSufficientSpace);
        Assert.Contains(@"E:\", crossVol.InsufficientSpaceMessage);
        Assert.DoesNotContain(@"卷 D:\", crossVol.InsufficientSpaceMessage);

        // 3) 不可查询卷（如 UNC）优雅放行，不抛异常、不误拦
        var unqueryable = estimator.Evaluate(new[]
        {
            new DiskSpaceDemand { Path = @"Z:\Unmapped\pack.l4d2pack", Role = DiskSpaceRole.Target, Bytes = 10 * MB },
        });
        Assert.True(unqueryable.HasSufficientSpace);
        var zCheck = Assert.Single(unqueryable.Volumes);
        Assert.False(zCheck.SpaceQueried);
        Assert.NotNull(zCheck.DiagnosticNote);
    }

    [Fact]
    public void ModPackExporter_blocks_with_zero_writes_when_disk_space_is_insufficient()
    {
        var vpkBytes = MakeValidVpkBytes("materials/ui/export_space.vmt", extraPadding: 64 * 1024);
        var modPath = Path.Combine(_installation.AddonsRoot, "space_test.vpk");
        File.WriteAllBytes(modPath, vpkBytes);
        File.WriteAllText(_installation.AddonListPath, "\"AddonList\"\r\n{\r\n\t\"space_test.vpk\"\t\t\"1\"\r\n}\r\n", new UTF8Encoding(false));

        var outDir = Path.Combine(_root, "out");
        var packPath = Path.Combine(outDir, "blocked.l4d2pack");
        var manifestPath = Path.Combine(outDir, "blocked.l4d2mods.json");

        var tightProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 1024, // 远小于所需空间
        });
        var tightExporter = new ModPackExporter(tightProbe, safetyMarginBytes: 4096);

        // 1) 静态只读估算应明确报告空间不足
        var previewEstimate = tightExporter.EstimateExportSpace(_installation, packPath, withFiles: true);
        Assert.False(previewEstimate.HasSufficientSpace);
        Assert.True(previewEstimate.TotalTargetBytes >= vpkBytes.Length);
        Assert.True(previewEstimate.TotalStagingBytes > 0);

        // 2) 带文件导出：空间不足时必须零写入（输出目录与临时文件均不创建）
        var blockedZip = tightExporter.Export(_installation, packPath, "空间不足测试", withFiles: true);
        Assert.False(blockedZip.Success);
        Assert.NotNull(blockedZip.DiskSpaceEstimate);
        Assert.False(blockedZip.DiskSpaceEstimate!.HasSufficientSpace);
        Assert.Contains("空间不足", blockedZip.Error);
        Assert.False(File.Exists(packPath));
        Assert.False(Directory.Exists(outDir));

        // 3) 纯清单导出：空间不足时同样零写入
        var blockedJson = tightExporter.Export(_installation, manifestPath, "空间不足纯清单", withFiles: false);
        Assert.False(blockedJson.Success);
        Assert.False(File.Exists(manifestPath));

        // 4) 空间充足时正常成功并返回估算详情
        var ampleProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 1024L * 1024 * 1024,
        });
        var okZip = new ModPackExporter(ampleProbe, safetyMarginBytes: 4096).Export(_installation, packPath, "正常导出", withFiles: true);
        Assert.True(okZip.Success, okZip.Error);
        Assert.True(okZip.DiskSpaceEstimate!.HasSufficientSpace);
        Assert.True(File.Exists(packPath));
    }

    [Fact]
    public void ModPackInstaller_reports_space_in_preview_and_blocks_commit_with_zero_writes_when_short()
    {
        var payload = MakeValidVpkBytes("materials/ui/install_space.vmt", extraPadding: 128 * 1024);
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var packPath = Path.Combine(_root, "space-pack.l4d2pack");
        var manifest = new ModPackManifest
        {
            Name = "安装空间测试",
            Items = new[]
            {
                new ModPackItem
                {
                    Key = "workshop:812345",
                    WorkshopId = "812345",
                    Source = "workshop",
                    Title = "Space Test Mod",
                    Enabled = true,
                    Members = new[]
                    {
                        new ModPackMember
                        {
                            Name = "812345.vpk",
                            Role = "vpk",
                            Bytes = payload.Length,
                            Sha256 = sha,
                            Payload = $"payload/{sha}.vpk",
                        },
                    },
                },
            },
        };

        using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
            {
                sw.Write(ModPackExporter.SerializeManifest(manifest));
            }
            using var s = zip.CreateEntry($"payload/{sha}.vpk", CompressionLevel.NoCompression).Open();
            s.Write(payload, 0, payload.Length);
        }

        var addonBefore = File.ReadAllBytes(_installation.AddonListPath);
        var tightProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 32 * 1024, // 小于 128 KB 载荷 + 暂存 + 备份
        });
        var installer = new ModPackInstaller(_workDir, tightProbe, safetyMarginBytes: 4096);

        // 1) 预览（commit=false）仍返回预览明细，但明确携带 DiskSpaceEstimate(HasSufficientSpace=false) 与日志警告
        var preview = installer.Install(
            packPath,
            _installation,
            commit: false,
            requireGameStopped: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(preview.Success);
        Assert.Equal("preview", preview.Stage);
        Assert.NotNull(preview.DiskSpaceEstimate);
        Assert.False(preview.DiskSpaceEstimate!.HasSufficientSpace);
        Assert.True(preview.DiskSpaceEstimate.TotalTargetBytes >= payload.Length);
        Assert.True(preview.DiskSpaceEstimate.TotalStagingBytes > 0);
        Assert.True(preview.DiskSpaceEstimate.TotalBackupBytes > 0);
        Assert.Contains(preview.Log, l => l.Contains("空间不足"));

        // 2) 落地（commit=true）：preflight 阶段直接拦截，零文件落地、零 addonlist 改动、零快照写入
        var blockedCommit = installer.Install(
            packPath,
            _installation,
            commit: true,
            requireGameStopped: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(blockedCommit.Success);
        Assert.Equal("preflight", blockedCommit.Stage);
        Assert.Equal(0, blockedCommit.FilesCopied);
        Assert.Contains("空间不足", blockedCommit.Error);
        Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "812345.vpk")));
        Assert.Equal(addonBefore, File.ReadAllBytes(_installation.AddonListPath));
        Assert.Empty(Directory.GetFiles(_workDir, "*", SearchOption.AllDirectories));
    }

    private sealed class CountingByteHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        public int RequestCount { get; private set; }

        public CountingByteHandler(byte[] payload) => _payload = payload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload),
            };
            resp.Content.Headers.ContentLength = _payload.Length;
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task WorkshopPrefetcher_blocks_before_http_and_after_content_length_and_marks_version_unverified()
    {
        var ct = TestContext.Current.CancellationToken;
        var vpkBytes = MakeValidVpkBytes("materials/ui/prefetch_space.vmt", extraPadding: 64 * 1024);
        var addonBefore = File.ReadAllBytes(_installation.AddonListPath);

        var tightProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 16 * 1024, // 小于 64 KB
        });

        // 1) 第一道门禁：meta.FileSize 已知超限，发 HTTP 请求前即拦截（RequestCount == 0）
        var handler1 = new CountingByteHandler(vpkBytes);
        using (var http1 = new HttpClient(handler1))
        {
            var prefetcher1 = new WorkshopPrefetcher(_workDir, http1, allowNonOfficialUrls: true, tightProbe, safetyMarginBytes: 4096);
            var res1 = await prefetcher1.DownloadAndInstallAsync(
                _installation,
                new WorkshopItemMetadata { WorkshopId = "88001", Title = "PreFlightBlocked", FileUrl = "http://localhost/88001.vpk", FileSize = vpkBytes.Length },
                requireGameStopped: false,
                cancellationToken: ct,
                desiredEnabledState: true);

            Assert.False(res1.Success);
            Assert.Equal(0, handler1.RequestCount);
            Assert.NotNull(res1.DiskSpaceEstimate);
            Assert.False(res1.DiskSpaceEstimate!.HasSufficientSpace);
            Assert.Contains("空间不足", res1.Error);
            Assert.Equal(addonBefore, File.ReadAllBytes(_installation.AddonListPath));
        }

        // 2) 第二道门禁：meta.FileSize==0 但响应头 Content-Length 超出可用空间，写盘前拦截且不留 .dl.tmp
        var mediumProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 40 * 1024, // 足以放下 addonlist 暂存/备份，但放不下 64 KB Content-Length
        });
        var handler2 = new CountingByteHandler(vpkBytes);
        using (var http2 = new HttpClient(handler2))
        {
            var prefetcher2 = new WorkshopPrefetcher(_workDir, http2, allowNonOfficialUrls: true, mediumProbe, safetyMarginBytes: 4096);
            var res2 = await prefetcher2.DownloadAndInstallAsync(
                _installation,
                new WorkshopItemMetadata { WorkshopId = "88002", Title = "HeaderBlocked", FileUrl = "http://localhost/88002.vpk", FileSize = 0 },
                requireGameStopped: false,
                cancellationToken: ct,
                desiredEnabledState: true);

            Assert.False(res2.Success);
            Assert.Equal(1, handler2.RequestCount);
            Assert.NotNull(res2.DiskSpaceEstimate);
            Assert.False(res2.DiskSpaceEstimate!.HasSufficientSpace);
            Assert.Empty(Directory.GetFiles(_installation.WorkshopAddonsRoot, "*.dl.tmp"));
            Assert.False(File.Exists(Path.Combine(_installation.WorkshopAddonsRoot, "88002.vpk")));
            Assert.Equal(addonBefore, File.ReadAllBytes(_installation.AddonListPath));
        }

        // 3) 空间充足但清单缺 SHA-256：成功安装并诚实标记 VersionUnverified=true
        var ampleProbe = new FakeDiskSpaceProbe(path => new DiskSpaceQueryResult
        {
            Available = true,
            VolumeRoot = DiskSpaceEstimator.GetCanonicalVolumeRoot(path),
            AvailableFreeBytes = 512L * 1024 * 1024,
        });
        var handler3 = new CountingByteHandler(vpkBytes);
        using (var http3 = new HttpClient(handler3))
        {
            var prefetcher3 = new WorkshopPrefetcher(_workDir, http3, allowNonOfficialUrls: true, ampleProbe, safetyMarginBytes: 4096);
            var res3 = await prefetcher3.DownloadAndInstallAsync(
                _installation,
                new WorkshopItemMetadata { WorkshopId = "88003", Title = "UnverifiedOk", FileUrl = "http://localhost/88003.vpk", FileSize = vpkBytes.Length },
                requireGameStopped: false,
                cancellationToken: ct,
                desiredEnabledState: true,
                expectedSha256: null);

            Assert.True(res3.Success, res3.Error);
            Assert.True(res3.VersionUnverified);
            Assert.True(res3.DiskSpaceEstimate!.HasSufficientSpace);
        }
    }
}
